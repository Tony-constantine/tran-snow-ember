using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace TranSnowEmber;

public sealed record LegacyImportIssue(int RowNumber, string? LegacyId, string Code,
    string? RelatedLegacyId, bool IsError);

public sealed record LegacyImportResult(int Added, int Existing, int Conflicts,
    IReadOnlyList<LegacyImportIssue> Issues);

public sealed class LegacyImportPreview
{
    internal LegacyImportPreview(LegacyBatch batch, Dictionary<string, LegacyIdentity> identities)
    {
        Batch = batch;
        Identities = identities;
        Issues = [..batch.Issues, ..FindLinkIssues()];
        NewCount = batch.Rows.Count(row => !identities.ContainsKey(row.LegacyId));
        ExistingCount = batch.Rows.Count(row =>
            identities.TryGetValue(row.LegacyId, out var identity) && identity.Hash == row.Hash);
        ConflictCount = RecordCount - NewCount - ExistingCount;
    }

    internal LegacyBatch Batch { get; }
    internal Dictionary<string, LegacyIdentity> Identities { get; }
    public string Path => Batch.Path;
    public string SourceSha256 => Batch.Sha256;
    public int RecordCount => Batch.Rows.Count;
    public int PaperCount => Batch.Rows.Count(row => row.Record.Kind == "paper");
    public int ReviewFirstCount => Batch.Rows.Count(row => row.Record.ReviewFirst);
    public int NewCount { get; }
    public int ExistingCount { get; }
    public int ConflictCount { get; }
    public int ErrorCount => Issues.Count(issue => issue.IsError);
    public IReadOnlyList<LegacyImportIssue> Issues { get; }

    private IEnumerable<LegacyImportIssue> FindLinkIssues()
    {
        var incoming = Batch.Rows.ToDictionary(row => row.LegacyId, row => row.Record.Kind, StringComparer.Ordinal);
        foreach (var row in Batch.Rows.Where(row => !Identities.ContainsKey(row.LegacyId)))
        {
            foreach (var paperId in row.Record.PaperIds)
            {
                if (paperId == row.LegacyId)
                {
                    yield return new(row.RowNumber, row.LegacyId, "self-paper", paperId, false);
                    continue;
                }

                var kind = Identities.TryGetValue(paperId, out var existing) ? existing.Kind
                    : incoming.GetValueOrDefault(paperId);
                if (kind != "paper")
                    yield return new(row.RowNumber, row.LegacyId,
                        kind is null ? "missing-paper" : "invalid-paper-kind", paperId, false);
            }
        }
    }
}

internal sealed record LegacyIdentity(string? Id, string Hash, string? Kind);
internal sealed record LegacyRow(int RowNumber, string LegacyId, StudyRecord Record, string Hash);
internal sealed record LegacyBatch(string Path, string Format, string Sha256,
    List<LegacyRow> Rows, List<LegacyImportIssue> Issues);

public sealed partial class LibraryStore
{
    private const string DesktopImport = "legacy-desktop-v1";
    private const string SampleImport = "embedded-samples-v1";
    private const int LegacyByteLimit = 64 * 1024 * 1024;
    private const int LegacyRowLimit = 100_000;

    public static LegacyImportPreview PreviewInitialLegacy(string path) => new(ReadLegacy(path), []);

    public LegacyImportPreview PreviewLegacyImport(string path)
    {
        var batch = ReadLegacy(path);
        return WithDatabase(connection => new LegacyImportPreview(batch,
            ReadIdentities(connection, null, batch.Format)));
    }

    public LegacyImportResult CommitLegacyImport(LegacyImportPreview preview, bool validRowsOnly = false)
    {
        ValidatePreview(preview, validRowsOnly);
        return WithDatabase(connection =>
        {
            using var transaction = connection.BeginTransaction(deferred: false);
            var result = WriteImport(connection, transaction, preview);
            var records = EmberSqlite.ReadRecords(connection, transaction);
            transaction.Commit();
            PublishSnapshot(records);
            return result;
        });
    }

    private static void ValidatePreview(LegacyImportPreview preview, bool validRowsOnly)
    {
        if (preview.ErrorCount != 0 && !validRowsOnly)
            throw new InvalidOperationException("导入文件存在无效行，请先处理问题或选择仅导入有效行。");
        if (Hash(ReadLegacyBytes(preview.Path)) != preview.SourceSha256)
            throw new InvalidOperationException("导入文件已变化，请重新预览。");
    }

    private static LegacyImportPreview ReadSamplePreview()
    {
        using var stream = typeof(LibraryStore).Assembly.GetManifestResourceStream("TranSnowEmber.Samples.json")
            ?? throw new InvalidDataException("应用缺少内置示例。");
        using var content = new MemoryStream();
        stream.CopyTo(content);
        var preview = new LegacyImportPreview(ParseLegacy("Samples.json", SampleImport, content.ToArray()), []);
        if (preview.ErrorCount != 0)
            throw new InvalidDataException("内置示例含有无效记录。");
        return preview;
    }

    private static Dictionary<string, LegacyIdentity> ReadIdentities(SqliteConnection connection,
        SqliteTransaction? transaction, string format)
    {
        using var command = EmberSqlite.Command(connection, transaction, """
            SELECT item.legacy_id, item.record_id, item.content_sha256, record.kind
            FROM import_item item LEFT JOIN study_record record ON record.id = item.record_id
            WHERE item.source_format = $format
            """, ("$format", format));
        using var reader = command.ExecuteReader();
        var identities = new Dictionary<string, LegacyIdentity>(StringComparer.Ordinal);
        while (reader.Read())
            identities.Add(reader.GetString(0), new(reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
        return identities;
    }

    private static LegacyImportResult WriteImport(SqliteConnection connection, SqliteTransaction transaction,
        LegacyImportPreview preview)
    {
        var identities = ReadIdentities(connection, transaction, preview.Batch.Format);
        if (identities.Count != preview.Identities.Count ||
            identities.Any(entry => !preview.Identities.TryGetValue(entry.Key, out var expected) || entry.Value != expected))
            throw new InvalidOperationException("导入状态已变化，请重新预览。");

        var pending = preview.Batch.Rows.Where(row => !identities.ContainsKey(row.LegacyId)).ToList();
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var row in pending)
        {
            var record = row.Record;
            EmberSqlite.WriteRecord(connection, transaction, record);
            identities.Add(row.LegacyId, new(record.Id, row.Hash, record.Kind));
            EmberSqlite.Execute(connection, transaction, """
                INSERT INTO import_item(source_format, legacy_id, record_id, content_sha256, imported_utc_ms)
                VALUES ($format, $oldId, $id, $hash, $at)
                """, ("$format", preview.Batch.Format), ("$oldId", row.LegacyId),
                ("$id", record.Id), ("$hash", row.Hash), ("$at", timestamp));
        }

        foreach (var row in pending)
        {
            var references = row.Record.PaperIds.Where(paperId => paperId != row.LegacyId)
                .Select(paperId => identities.GetValueOrDefault(paperId))
                .Where(target => target is { Kind: "paper", Id: not null })
                .Select(target => target!.Id!);
            EmberSqlite.ReplacePaperLinks(connection, transaction, row.Record.Id, references);
        }
        foreach (var issue in preview.Issues)
        {
            EmberSqlite.Execute(connection, transaction, """
                INSERT INTO import_issue(source_format, input_sha256, source_row_number, legacy_id,
                    code, related_legacy_id, reported_utc_ms)
                SELECT $format, $hash, $row, $id, $code, $related, $at
                WHERE NOT EXISTS (
                    SELECT 1 FROM import_issue WHERE source_format = $format AND input_sha256 = $hash
                    AND source_row_number = $row AND code = $code AND legacy_id IS $id AND related_legacy_id IS $related
                )
                """, ("$format", preview.Batch.Format), ("$hash", preview.SourceSha256),
                ("$row", issue.RowNumber), ("$id", issue.LegacyId), ("$code", issue.Code),
                ("$related", issue.RelatedLegacyId), ("$at", timestamp));
        }
        return new(pending.Count, preview.ExistingCount, preview.ConflictCount, preview.Issues);
    }

    private static LegacyBatch ReadLegacy(string path)
    {
        var absolute = Path.GetFullPath(path);
        return ParseLegacy(absolute, DesktopImport, ReadLegacyBytes(absolute));
    }

    private static byte[] ReadLegacyBytes(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > LegacyByteLimit)
            throw new InvalidDataException("一次最多导入 64 MiB，可以将旧记录分成较小的文件。");
        var bytes = new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        return bytes;
    }

    private static LegacyBatch ParseLegacy(string path, string format, byte[] bytes)
    {
        var content = bytes.AsMemory();
        if (content.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf }))
            content = content[3..];
        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("旧记录文件的顶层必须为 JSON 数组。");
            if (document.RootElement.GetArrayLength() > LegacyRowLimit)
                throw new InvalidDataException("一次最多导入 100,000 条旧记录。");

            var batch = new LegacyBatch(path, format, Hash(bytes), [], []);
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            var rowNumber = 0;
            foreach (var entry in document.RootElement.EnumerateArray())
                ParseRow(entry, ++rowNumber, batch, seenIds);
            return batch;
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("旧记录不是有效的 UTF-8 JSON 文件。", error);
        }
    }

    private static void ParseRow(JsonElement entry, int rowNumber, LegacyBatch batch, HashSet<string> seenIds)
    {
        string? legacyId = null;
        void Error(string code) => batch.Issues.Add(new(rowNumber, legacyId, code, null, true));
        if (entry.ValueKind != JsonValueKind.Object)
        {
            Error("invalid-row");
            return;
        }

        var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var repeatedField = false;
        foreach (var field in entry.EnumerateObject())
            repeatedField |= !fields.TryAdd(field.Name, field.Value);
        legacyId = String(fields, "id");
        if (string.IsNullOrWhiteSpace(legacyId))
        {
            Error("missing-id");
            return;
        }
        if (!seenIds.Add(legacyId))
            throw new InvalidDataException($"旧记录文件的第 {rowNumber} 行含有重复 ID。");
        if (repeatedField)
        {
            Error("duplicate-field");
            return;
        }
        var title = String(fields, "title")?.Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            Error("missing-title");
            return;
        }
        var kind = fields.ContainsKey("kind") ? String(fields, "kind") : "note";
        if (!EmberSqlite.IsKind(kind))
        {
            Error("invalid-kind");
            return;
        }
        var textDate = String(fields, "created");
        if (textDate is null || !HasExplicitOffset(textDate) || !fields["created"].TryGetDateTimeOffset(out var created))
        {
            Error("invalid-created");
            return;
        }

        if (!ReadValues(fields, "tags", out var tags) || !ReadValues(fields, "paperIds", out var paperIds))
        {
            Error("invalid-list");
            return;
        }

        if (!ReadOptionalText(fields, "summary", out var summary) ||
            !ReadOptionalText(fields, "source", out var source) ||
            !ReadOptionalText(fields, "url", out var url))
        {
            Error("invalid-text");
            return;
        }

        if (fields.TryGetValue("reviewFirst", out var review) &&
            review.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            Error("invalid-review-first");
            return;
        }

        if (url.Length != 0 && EmberSqlite.PageKey(url) is null)
            batch.Issues.Add(new(rowNumber, legacyId, "invalid-url", null, false));
        var record = new StudyRecord
        {
            Title = title,
            Kind = kind!,
            Created = created,
            Summary = summary,
            Source = source,
            Url = url,
            Tags = [..EmberSqlite.NormalizeTags(tags)],
            PaperIds = [..paperIds.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal)],
            ReviewFirst = review.ValueKind == JsonValueKind.True
        };
        var canonical = JsonSerializer.SerializeToUtf8Bytes(new
        {
            record.Title, record.Kind, record.Summary, record.Source, record.Url, record.Tags, record.PaperIds,
            CreatedUtcMilliseconds = created.ToUnixTimeMilliseconds(),
            CreatedOffsetMinutes = (int)created.Offset.TotalMinutes,
            record.ReviewFirst
        });
        batch.Rows.Add(new(rowNumber, legacyId, record, Hash(canonical)));
    }

    private static bool HasExplicitOffset(string text) => text.EndsWith('Z') ||
        (text.Length >= 6 && text[^6] is '+' or '-' && text[^3] == ':');

    private static string? String(Dictionary<string, JsonElement> fields, string name) =>
        fields.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool ReadOptionalText(Dictionary<string, JsonElement> fields, string name, out string text)
    {
        text = "";
        if (!fields.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return true;
        if (value.ValueKind != JsonValueKind.String)
            return false;
        text = value.GetString()!;
        return true;
    }

    private static bool ReadValues(Dictionary<string, JsonElement> fields, string name, out List<string> values)
    {
        values = [];
        if (!fields.TryGetValue(name, out var value))
            return true;
        if (value.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var element in value.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String)
                return false;
            values.Add(element.GetString()!);
        }
        return true;
    }

    private static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
}
