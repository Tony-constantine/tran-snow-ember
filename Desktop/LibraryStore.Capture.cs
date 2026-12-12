using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace TranSnowEmber;

public sealed record TopicLinkEntry(string Title, string Url, string Group = "");
public sealed record TopicImportResult(int Added, int Attached, int Existing);

public sealed partial class LibraryStore
{
    public StudyRecord? FindCapture(CaptureSource source)
    {
        var key = SourceKey(source);
        if (key is null)
            return null;
        if (source.Scope == CaptureScope.LinkOnly)
            return MatchSource(key).OrderBy(row => LinkPreference(row.Capture?.Scope))
                .ThenByDescending(row => row.Created).ThenBy(row => row.Id, StringComparer.Ordinal).FirstOrDefault();

        var digest = ContentDigest(source);
        return Records.FirstOrDefault(row => row.CaptureSourceKey == key && row.Capture is { } capture && capture.Scope == source.Scope
            && (row.CaptureContentSha256 == digest ||
                (source.Scope == CaptureScope.AccessibleText && ContentDigest(capture) == digest)));
    }

    public StudyRecord? FindCaptureSource(CaptureSource source)
    {
        var key = SourceKey(source);
        return key is null ? null : MatchSource(key)
            .OrderByDescending(row => row.Created).ThenBy(row => row.Id, StringComparer.Ordinal).FirstOrDefault();
    }

    private IEnumerable<StudyRecord> MatchSource(string key) => Records.Where(row => RecordSourceKey(row) == key);

    public CaptureSaveResult SaveCapture(CaptureSource source, bool summarize = false, IEnumerable<string>? tags = null)
    {
        ValidateCapture(source);
        var tagList = tags?.ToArray() ?? [];
        var key = SourceKey(source);
        var digest = ContentDigest(source);
        return WithDatabase(connection =>
        {
            using var transaction = connection.BeginTransaction(deferred: false);
            var existingId = FindExistingCapture(connection, transaction, source.Scope, key, digest);
            var upgrade = existingId is null && key is not null && source.Scope != CaptureScope.LinkOnly;
            if (upgrade)
                existingId = ExactCaptureId(connection, transaction, key, CaptureScope.LinkOnly, Digest(""));

            if (existingId is not null)
            {
                if (upgrade)
                    WriteCapture(connection, transaction, existingId, source, key, digest);
                var tagsChanged = AttachTags(connection, transaction, existingId, tagList);
                if (upgrade || tagsChanged)
                    TouchRecord(connection, transaction, existingId);
                var queued = summarize && EnqueueSummary(connection, transaction, existingId, retryFailed: false);
                var existing = EmberSqlite.ReadRecords(connection, transaction, existingId).Single();
                transaction.Commit();
                if (upgrade || tagsChanged || queued)
                    PublishRecord(existing);
                return new CaptureSaveResult(existing, false);
            }

            var id = InsertCapture(connection, transaction, source, key, digest, tagList);
            if (summarize)
                EnqueueSummary(connection, transaction, id, retryFailed: false);
            var captured = EmberSqlite.ReadRecords(connection, transaction, id).Single();
            transaction.Commit();
            PublishRecord(captured);
            return new CaptureSaveResult(captured, true);
        });
    }

    public StudyRecord EnrichCapturedText(string recordId, CaptureSource source, bool summarize = false)
    {
        ValidateCapture(source);
        var key = UrlSourceKey(source.Url);
        if (source.Scope == CaptureScope.LinkOnly || key is null)
            throw new ArgumentException("补充原文需要网页链接和实际读取到的文本。", nameof(source));
        var digest = ContentDigest(source);
        return WithDatabase(connection =>
        {
            using var transaction = connection.BeginTransaction(deferred: false);
            var current = RequireRecord(connection, transaction, recordId);
            if (RecordSourceKey(current) != key)
                throw new ArgumentException("读取到的原文地址与这条记录不一致。", nameof(source));

            var duplicate = FindExistingCapture(connection, transaction, source.Scope, key, digest);
            if (duplicate is not null && duplicate != recordId)
                throw new InvalidOperationException("这份原文已保存在另一条记录中。原记录未作改动。");
            var fill = current.Capture is null or { Scope: CaptureScope.LinkOnly };
            if (!fill && duplicate != recordId)
                throw new InvalidOperationException("这条记录已经保存了原文，请单独收录新的内容。");
            if (fill)
            {
                WriteCapture(connection, transaction, recordId, source, key, digest);
                TouchRecord(connection, transaction, recordId);
            }
            var queued = summarize && EnqueueSummary(connection, transaction, recordId, retryFailed: false);
            var result = fill || queued ? RequireRecord(connection, transaction, recordId) : current;
            transaction.Commit();
            if (fill || queued)
                PublishRecord(result);
            return result;
        });
    }

    public StudyRecord AssignCaptureTopic(string recordId, string topic)
    {
        var tag = ValidateTopic(topic);
        return WithDatabase(connection =>
        {
            using var transaction = connection.BeginTransaction(deferred: false);
            var current = RequireRecord(connection, transaction, recordId);
            var changed = AttachTags(connection, transaction, recordId, [tag]);
            if (changed)
                TouchRecord(connection, transaction, recordId);
            var result = changed ? RequireRecord(connection, transaction, recordId) : current;
            transaction.Commit();
            if (changed)
                PublishRecord(result);
            return result;
        });
    }

    public TopicImportResult ImportTopicLinks(string topic, IReadOnlyList<TopicLinkEntry> entries)
    {
        var tag = ValidateTopic(topic);
        var batch = new Dictionary<string, (CaptureSource Source, string Group)>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var address = entry.Url.Trim();
            var key = UrlSourceKey(address);
            if (key is null || new Uri(address).UserInfo.Length != 0)
                throw new ArgumentException("知识点清单中含有无效的 HTTP 或 HTTPS 链接。", nameof(entries));
            var uri = new Uri(address);
            var host = uri.IdnHost;
            var ai = IsAiHost(host);
            var title = string.IsNullOrWhiteSpace(entry.Title) ? ai ? "AI 对话" : host : entry.Title.Trim();
            var group = entry.Group.Trim();
            if (group.Length > 80 || group.Any(char.IsControl))
                group = "";
            batch.TryAdd(key, (new(title, address, host, ai ? "ai" : "web", CaptureScope.LinkOnly, ""), group));
        }
        if (batch.Count == 0)
            return new(0, 0, 0);

        return WithDatabase(connection =>
        {
            using var transaction = connection.BeginTransaction(deferred: false);
            var candidates = LinkCandidates(connection, transaction, new HashSet<string>(batch.Keys, StringComparer.Ordinal));
            var added = 0;
            var attached = 0;
            var existing = 0;
            var digest = Digest("");
            foreach (var (key, (source, group)) in batch)
            {
                if (!candidates.TryGetValue(key, out var id))
                {
                    InsertCapture(connection, transaction, source, key, digest, group.Length == 0 ? [tag] : [tag, group]);
                    added++;
                }
                else if (AttachTags(connection, transaction, id, [tag]))
                {
                    TouchRecord(connection, transaction, id);
                    attached++;
                }
                else
                    existing++;
            }
            var changed = added != 0 || attached != 0;
            var snapshot = changed ? EmberSqlite.ReadRecords(connection, transaction) : null;
            transaction.Commit();
            if (snapshot is not null)
                PublishSnapshot(snapshot);
            return new TopicImportResult(added, attached, existing);
        });
    }

    private static int LinkPreference(CaptureScope? scope) => scope switch
    {
        CaptureScope.AccessibleText => 0,
        null => 1,
        CaptureScope.Selection => 2,
        _ => 3
    };

    private static string? FindExistingCapture(SqliteConnection connection, SqliteTransaction transaction,
        CaptureScope scope, string? key, string digest)
    {
        if (key is null)
            return null;
        if (scope == CaptureScope.LinkOnly)
            return LinkCandidates(connection, transaction, new HashSet<string>(StringComparer.Ordinal) { key }).GetValueOrDefault(key);

        var exact = ExactCaptureId(connection, transaction, key, scope, digest);
        if (exact is not null || scope != CaptureScope.AccessibleText)
            return exact;

        // Archived captures may still carry the digest of the excerpt before browser chrome was removed.
        using var command = EmberSqlite.Command(connection, transaction, """
            SELECT record_id, original_text, original_url, title FROM record_capture
            WHERE source_key = $key AND scope = 'accessible' ORDER BY record_id
            """, ("$key", key));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var cleaned = CaptureContentCleaner.CleanExcerpt(reader.GetString(1), reader.GetString(2), reader.GetString(3));
            if (ExcerptDigest(cleaned) == digest)
                return reader.GetString(0);
        }
        return null;
    }

    private static Dictionary<string, string> LinkCandidates(SqliteConnection connection, SqliteTransaction transaction,
        HashSet<string> keys)
    {
        using var command = EmberSqlite.Command(connection, transaction, """
            SELECT r.id, r.url, c.source_key, c.scope
            FROM study_record r LEFT JOIN record_capture c ON c.record_id = r.id
            WHERE c.source_key IS NOT NULL OR (c.record_id IS NULL AND r.url <> '')
            ORDER BY r.created_utc_ms DESC, r.id
            """);
        using var reader = command.ExecuteReader();
        var candidates = new Dictionary<string, (string Id, int Preference)>(StringComparer.Ordinal);
        while (reader.Read())
        {
            var old = reader.IsDBNull(3);
            var key = old ? UrlSourceKey(reader.GetString(1)) : reader.GetString(2);
            if (key is null || !keys.Contains(key))
                continue;
            var scope = old ? (CaptureScope?)null : reader.GetString(3) switch
            {
                "accessible" => CaptureScope.AccessibleText,
                "selection" => CaptureScope.Selection,
                _ => CaptureScope.LinkOnly
            };
            var preference = LinkPreference(scope);
            if (!candidates.TryGetValue(key, out var existing) || preference < existing.Preference)
                candidates[key] = (reader.GetString(0), preference);
        }
        return candidates.ToDictionary(pair => pair.Key, pair => pair.Value.Id, StringComparer.Ordinal);
    }

    private static string? ExactCaptureId(SqliteConnection connection, SqliteTransaction transaction,
        string? key, CaptureScope scope, string digest) => key is null ? null : EmberSqlite.Scalar(connection, transaction, """
            SELECT record_id FROM record_capture WHERE source_key = $key AND scope = $scope AND content_sha256 = $digest
            """, ("$key", key), ("$scope", EmberSqlite.ScopeKey(scope)), ("$digest", digest)) as string;

    private static StudyRecord RequireRecord(SqliteConnection connection, SqliteTransaction transaction, string id) =>
        EmberSqlite.ReadRecords(connection, transaction, id).SingleOrDefault()
            ?? throw new InvalidOperationException("这条记录已删除，请刷新资料库。");

    private static string InsertCapture(SqliteConnection connection, SqliteTransaction transaction, CaptureSource source,
        string? key, string digest, IEnumerable<string> tags)
    {
        var record = new StudyRecord { Title = source.Title.Trim(), Kind = source.Kind, Url = source.Url, Source = source.Source,
            Tags = [.. tags] };
        EmberSqlite.WriteRecord(connection, transaction, record);
        if (source.DocumentIdentity.StartsWith("local:", StringComparison.Ordinal) && LocalDocuments.Supported(source.DocumentIdentity[6..]))
            StoreFiles(connection,transaction,record.Id,[source.DocumentIdentity[6..]]);
        WriteCapture(connection, transaction, record.Id, source, key, digest);
        return record.Id;
    }

    private static void WriteCapture(SqliteConnection connection, SqliteTransaction transaction, string id, CaptureSource source,
        string? key, string digest)
    {
        EmberSqlite.Execute(connection, transaction, """
            INSERT INTO record_capture (record_id, title, original_url, source, kind, scope, original_text,
                document_identity, source_key, content_sha256)
            VALUES ($id, $title, $url, $source, $kind, $scope, $text, $document, $key, $digest)
            ON CONFLICT(record_id) DO UPDATE SET title = excluded.title, original_url = excluded.original_url,
                source = excluded.source, kind = excluded.kind, scope = excluded.scope, original_text = excluded.original_text,
                document_identity = excluded.document_identity, source_key = excluded.source_key, content_sha256 = excluded.content_sha256
            """, ("$id", id), ("$title", source.Title.Trim()), ("$url", source.Url), ("$source", source.Source),
            ("$kind", source.Kind), ("$scope", EmberSqlite.ScopeKey(source.Scope)), ("$text", source.OriginalText),
            ("$document", source.DocumentIdentity), ("$key", key), ("$digest", digest));
    }

    private static bool AttachTags(SqliteConnection connection, SqliteTransaction transaction, string id, IEnumerable<string> tags)
    {
        var added = 0;
        foreach (var tag in EmberSqlite.NormalizeTags(tags))
        {
            var key = EmberSqlite.TagKey(tag);
            EmberSqlite.Execute(connection, transaction, """
                INSERT INTO tag (display_name, normalized_name) VALUES ($tag, $key)
                ON CONFLICT(normalized_name) DO NOTHING
                """, ("$tag", tag), ("$key", key));
            added += EmberSqlite.Execute(connection, transaction, """
                INSERT INTO study_record_tag (record_id, tag_id, ordinal)
                SELECT $id, id, (SELECT COALESCE(MAX(ordinal) + 1, 0) FROM study_record_tag WHERE record_id = $id)
                FROM tag WHERE normalized_name = $key
                ON CONFLICT(record_id, tag_id) DO NOTHING
                """, ("$id", id), ("$key", key));
        }
        return added != 0;
    }

    private static void TouchRecord(SqliteConnection connection, SqliteTransaction transaction, string id) =>
        EmberSqlite.Execute(connection, transaction, """
            UPDATE study_record SET revision = revision + 1, updated_utc_ms = $updated WHERE id = $id
            """, ("$id", id), ("$updated", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

    private static string ValidateTopic(string topic)
    {
        var tag = topic.Trim();
        if (tag.Length is 0 or > 100 || tag.Any(char.IsControl))
            throw new ArgumentException("请输入 1–100 个字符的知识点名称。", nameof(topic));
        return tag;
    }

    private static void ValidateCapture(CaptureSource source)
    {
        if (string.IsNullOrWhiteSpace(source.Title))
            throw new ArgumentException("请填写收录标题。", nameof(source));
        if (!EmberSqlite.IsKind(source.Kind))
            throw new ArgumentException("请选择有效的资料类型。", nameof(source));
        if (source.Url.Length != 0 && EmberSqlite.PageKey(source.Url) is null)
            throw new ArgumentException("来源链接须为以 HTTP 或 HTTPS 开头的完整地址。", nameof(source));
        if (source.Scope != CaptureScope.LinkOnly && string.IsNullOrWhiteSpace(source.OriginalText))
            throw new ArgumentException("没有可保存的原文。", nameof(source));
        if (source.Scope == CaptureScope.LinkOnly && source.OriginalText.Length != 0)
            throw new ArgumentException("仅链接收录不能同时保存原文。", nameof(source));
    }

    private static bool IsAiHost(string host) => host is "chatgpt.com" or "chat.openai.com" or "claude.ai" or
        "gemini.google.com" or "copilot.microsoft.com" or "perplexity.ai" or "www.perplexity.ai" or
        "chat.deepseek.com" or "www.kimi.com" or "kimi.com";

    private static string? RecordSourceKey(StudyRecord record) => record.Capture is null
        ? UrlSourceKey(record.Url) : record.CaptureSourceKey;

    private static string? UrlSourceKey(string url) => EmberSqlite.PageKey(url) is string key ? "url:" + key : null;

    private static string? SourceKey(CaptureSource source) => UrlSourceKey(source.Url)
        ?? (string.IsNullOrWhiteSpace(source.DocumentIdentity) ? null : "app:" + Digest(source.DocumentIdentity.Trim()));

    private static string ContentDigest(CaptureSource source) => source.Scope == CaptureScope.LinkOnly
        ? Digest("") : ExcerptDigest(source.OriginalText);

    private static string ExcerptDigest(string text) => Digest(text.ReplaceLineEndings("\n").Trim());

    private static string Digest(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
}
