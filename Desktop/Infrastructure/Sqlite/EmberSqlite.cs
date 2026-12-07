using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;

namespace TranSnowEmber;

internal static class EmberSqlite
{
    internal const int ApplicationId = 1414743365;
    internal const int Version = 1;
    private static readonly (string Type, string[] Names)[] SchemaObjects =
    [
        ("table", ["study_record", "tag", "study_record_tag", "study_record_paper", "workspace_setting", "import_item", "import_issue"]),
        ("index", ["study_record_by_creation", "study_record_by_review", "study_record_by_url_key", "study_record_tag_by_tag",
            "study_record_paper_by_paper", "import_item_by_record", "import_issue_by_legacy_id"]),
        ("trigger", ["study_record_paper_requires_paper_on_insert", "study_record_paper_requires_paper_on_update",
            "study_record_keeps_linked_paper_kind"])
    ];

    internal static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            ForeignKeys = true,
            Pooling = false,
            DefaultTimeout = 3,
            Mode = mode
        }.ToString());
        try
        {
            connection.Open();
            Execute(connection, null, "PRAGMA synchronous=FULL; PRAGMA trusted_schema=OFF;");
            if (Convert.ToInt32(Scalar(connection, null, "PRAGMA foreign_keys")) != 1)
                throw new InvalidDataException("无法启用记录库的外键校验。");
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal static void SetJournalMode(SqliteConnection connection)
    {
        if (!string.Equals(Scalar(connection, null, "PRAGMA journal_mode=DELETE") as string, "delete",
            StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("无法启用记录库的回滚日志。");
    }

    internal static void Initialize(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var stream = typeof(EmberSqlite).Assembly.GetManifestResourceStream("TranSnowEmber.Schema.001-initial.sql")
            ?? throw new InvalidDataException("应用缺少首版数据库架构。");
        using var reader = new StreamReader(stream);
        Execute(connection, transaction, reader.ReadToEnd());
    }

    internal static void Validate(SqliteConnection connection)
    {
        var identity = Convert.ToInt32(Scalar(connection, null, "PRAGMA application_id"));
        var version = Convert.ToInt32(Scalar(connection, null, "PRAGMA user_version"));
        if (identity != ApplicationId)
            throw new InvalidDataException("所选数据库不是雪烬工作区。");
        if (version != Version)
            throw new InvalidDataException($"无法读取架构版号 {version}，请使用支持该版号的雪烬程序。");

        using (var command = Command(connection, null, "SELECT type, name FROM sqlite_schema"))
        using (var reader = command.ExecuteReader())
        {
            var names = new HashSet<(string, string)>();
            while (reader.Read())
                names.Add((reader.GetString(0), reader.GetString(1)));
            if (SchemaObjects.Any(group => group.Names.Any(name => !names.Contains((group.Type, name)))))
                throw new InvalidDataException("雪烬数据库缺少必需的数据表、索引或关联约束。");
        }
        if (Scalar(connection, null, "PRAGMA foreign_key_check") is not null || Scalar(connection, null, """
            SELECT 1 FROM study_record_paper link JOIN study_record paper ON paper.id = link.paper_id
            WHERE paper.kind <> 'paper' LIMIT 1
            """) is not null)
            throw new InvalidDataException("雪烬数据库含有无效的资料关联。");
    }

    internal static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction,
        string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    internal static int Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        return command.ExecuteNonQuery();
    }

    internal static object? Scalar(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        return command.ExecuteScalar();
    }

    internal static IOException Explain(SqliteException error)
    {
        var message = error.SqliteErrorCode switch
        {
            5 or 6 => "记录库正在被占用，请稍后再试。",
            8 or 23 => "记录库目录没有写入权限。",
            11 or 26 => "记录库无法读取，可能已经损坏。",
            13 => "磁盘空间不足，记录库未完成写入。",
            14 => "无法打开记录库，请检查目录和权限。",
            19 => "资料关联违反记录库约束，请检查关联论文后重试。",
            _ => "记录库操作失败，请检查磁盘并重试。"
        };
        return new IOException(message, error);
    }

    internal static List<StudyRecord> ReadRecords(SqliteConnection connection, SqliteTransaction? transaction,
        string? id = null)
    {
        const string columns = """
            SELECT id, kind, title, summary, source, url, created_utc_ms, created_offset_min, review_first, revision
            FROM study_record
            """;
        var rows = new List<StudyRecord>();
        var where = id is null ? "" : " WHERE id = $id ";
        var args = id is null ? [] : new (string, object?)[] { ("$id", id) };
        using (var command = Command(connection, transaction, columns + where + " ORDER BY created_utc_ms DESC, id", args))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                rows.Add(new StudyRecord
                {
                    Id = reader.GetString(0),
                    Kind = reader.GetString(1),
                    Title = reader.GetString(2),
                    Summary = reader.GetString(3),
                    Source = reader.GetString(4),
                    Url = reader.GetString(5),
                    Created = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6))
                        .ToOffset(TimeSpan.FromMinutes(reader.GetInt32(7))),
                    ReviewFirst = reader.GetBoolean(8),
                    Revision = reader.GetInt64(9)
                });
            }
        }
        if (rows.Count == 0)
            return rows;

        var byId = rows.ToDictionary(record => record.Id, StringComparer.Ordinal);
        ReadRelated("""
            SELECT link.record_id, tag.display_name
            FROM study_record_tag link JOIN tag ON tag.id = link.tag_id
            """, (row, value) => row.Tags.Add(value));
        ReadRelated("SELECT link.record_id, link.paper_id FROM study_record_paper link",
            (row, value) => row.PaperIds.Add(value));
        return rows;

        void ReadRelated(string sql, Action<StudyRecord, string> add)
        {
            var selector = id is null ? "" : " WHERE link.record_id = $id ";
            using var command = Command(connection, transaction, sql + selector + " ORDER BY link.record_id, link.ordinal", args);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                add(byId[reader.GetString(0)], reader.GetString(1));
        }
    }

    internal static string? PageKey(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address)
            || (address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps)
            || address.Host.Length == 0)
            return null;
        var builder = new UriBuilder(address);
        if (!address.Fragment.StartsWith("#/", StringComparison.Ordinal)
            && !address.Fragment.StartsWith("#!", StringComparison.Ordinal))
            builder.Fragment = "";
        return builder.Uri.AbsoluteUri;
    }

    internal static string TagKey(string name) => name.Normalize(NormalizationForm.FormKC).ToUpperInvariant();

    internal static IEnumerable<string> NormalizeTags(IEnumerable<string> tags)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in tags)
        {
            var name = value.Trim();
            if (name.Length != 0 && seen.Add(TagKey(name)))
                yield return name;
        }
    }

    internal static bool IsKind(string? kind) => kind is "web" or "paper" or "note" or "ai";

    internal static void WriteRecord(SqliteConnection connection, SqliteTransaction transaction,
        StudyRecord record, long? expectedRevision = null)
    {
        var time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var args = new (string, object?)[]
        {
            ("$id", record.Id), ("$kind", record.Kind), ("$title", record.Title.Trim()),
            ("$summary", record.Summary ?? ""), ("$source", record.Source ?? ""),
            ("$url", record.Url ?? ""), ("$urlKey", record.Kind == "web" ? PageKey(record.Url) : null),
            ("$created", record.Created.ToUnixTimeMilliseconds()), ("$offset", (int)record.Created.Offset.TotalMinutes),
            ("$updated", time), ("$review", record.ReviewFirst ? 1 : 0)
        };
        if (expectedRevision is long revision)
        {
            var affected = Execute(connection, transaction, """
                UPDATE study_record
                SET kind = $kind, title = $title, summary = $summary, source = $source,
                    url = $url, url_key = $urlKey, created_utc_ms = $created, created_offset_min = $offset,
                    updated_utc_ms = $updated, review_first = $review, revision = revision + 1
                WHERE id = $id AND revision = $revision
                """, [.. args, ("$revision", revision)]);
            if (affected == 0)
                throw new InvalidOperationException("记录已更改，请重新打开详情后再编辑。");
        }
        else
        {
            Execute(connection, transaction, """
                INSERT INTO study_record (id, kind, title, summary, source, url, url_key, created_utc_ms,
                    created_offset_min, updated_utc_ms, review_first)
                VALUES ($id, $kind, $title, $summary, $source, $url, $urlKey, $created, $offset, $updated, $review)
                """, args);
        }

        Execute(connection, transaction, "DELETE FROM study_record_tag WHERE record_id = $id", ("$id", record.Id));
        var position = 0;
        foreach (var tag in NormalizeTags(record.Tags))
        {
            var key = TagKey(tag);
            Execute(connection, transaction, """
                INSERT INTO tag (display_name, normalized_name) VALUES ($tag, $key)
                ON CONFLICT(normalized_name) DO NOTHING
                """, ("$tag", tag), ("$key", key));
            Execute(connection, transaction, """
                INSERT INTO study_record_tag (record_id, tag_id, ordinal)
                SELECT $id, id, $ordinal FROM tag WHERE normalized_name = $key
                """, ("$id", record.Id), ("$ordinal", position++), ("$key", key));
        }
    }

    internal static void ReplacePaperLinks(SqliteConnection connection, SqliteTransaction transaction,
        string id, IEnumerable<string> papers)
    {
        Execute(connection, transaction, "DELETE FROM study_record_paper WHERE record_id = $id", ("$id", id));
        var position = 0;
        foreach (var paperId in papers.Distinct(StringComparer.Ordinal))
            Execute(connection, transaction, """
                INSERT INTO study_record_paper (record_id, paper_id, ordinal) VALUES ($id, $paper, $ordinal)
                """, ("$id", id), ("$paper", paperId), ("$ordinal", position++));
    }
}
