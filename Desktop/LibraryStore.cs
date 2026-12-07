using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace TranSnowEmber;

public sealed class StudyRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public string Kind { get; set; } = "note";
    public string Summary { get; set; } = "";
    public string Source { get; set; } = "";
    public string Url { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public List<string> PaperIds { get; set; } = [];
    public DateTimeOffset Created { get; set; } = DateTimeOffset.Now;
    public bool ReviewFirst { get; set; }
    public long Revision { get; set; }
}

public sealed class PageContext
{
    public string Title { get; init; } = "";
    public string Url { get; init; } = "";
    public string Summary { get; init; } = "";
    public string Source { get; init; } = "";
    public List<string> Tags { get; init; } = [];
    public int? Progress { get; init; }
    public bool IsExample { get; init; }
    public static PageContext Example => new()
    {
        Title = "从矩阵乘法理解 TPU 的脉动阵列", Source = "知乎", Tags = ["TPU", "矩阵乘法"],
        Url = "https://zhuanlan.zhihu.com/p/1953396882102555192", IsExample = true,
        Summary = "脉动阵列让数据在相邻计算单元之间传递，复用中间结果，减少矩阵乘法中的数据搬运。"
    };
}

public sealed partial class LibraryStore : IDisposable
{
    private readonly FileStream workspaceLock;
    private readonly object gate = new();
    private readonly SynchronizationContext? ownerContext = SynchronizationContext.Current;
    private readonly int ownerThread = Environment.CurrentManagedThreadId;
    private readonly Queue<Action> notifications = new();
    private readonly RecordCollection records;
    private bool disposed;

    public string WorkspaceRoot { get; }
    public string DatabasePath { get; }
    public ObservableCollection<StudyRecord> Records => records;

    public static string ResolveWorkspaceRoot(string? workspaceRoot = null) => Path.GetFullPath(
        workspaceRoot ?? Environment.GetEnvironmentVariable("TRANSNOW_EMBER_DATA_DIR") ?? AppContext.BaseDirectory);

    public static string LegacyRecordsPath
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable("TRANSNOW_EMBER_DATA_DIR");
            return Path.Combine(configured ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TranSnowEmber"), "records.json");
        }
    }

    public LibraryStore(string? workspaceRoot = null, LegacyImportPreview? initialImport = null,
        bool includeSamples = false, bool importValidRowsOnly = false, bool requireExisting = false)
    {
        WorkspaceRoot = ResolveWorkspaceRoot(workspaceRoot);
        var folder = Path.Combine(WorkspaceRoot, "Data");
        DatabasePath = Path.Combine(folder, "ember.db");
        Directory.CreateDirectory(folder);
        try
        {
            workspaceLock = new FileStream(Path.Combine(folder, ".ember.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error)
        {
            throw new IOException("无法独占打开这个雪烬工作区，请确认是否正在使用。", error);
        }

        try
        {
            if (!File.Exists(DatabasePath))
            {
                if (requireExisting) throw new FileNotFoundException("所选工作区中没有雪烬资料库。", DatabasePath);
                CreateDatabase(initialImport, includeSamples, importValidRowsOnly);
            }
            else if (initialImport is not null || includeSamples)
                throw new InvalidOperationException("该工作区已创建，请在设置中导入记录。");
            using var connection = EmberSqlite.Open(DatabasePath, SqliteOpenMode.ReadWrite);
            EmberSqlite.Validate(connection);
            EmberSqlite.SetJournalMode(connection);
            records = new(EmberSqlite.ReadRecords(connection, null));
        }
        catch (Exception error)
        {
            workspaceLock.Dispose();
            if (error is SqliteException sqliteError)
                throw EmberSqlite.Explain(sqliteError);
            throw;
        }
    }

    private void CreateDatabase(LegacyImportPreview? import, bool includeSamples, bool validRowsOnly)
    {
        if (import is not null)
            ValidatePreview(import, validRowsOnly);

        var stagingPath = DatabasePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var connection = EmberSqlite.Open(stagingPath, SqliteOpenMode.ReadWriteCreate))
            {
                EmberSqlite.SetJournalMode(connection);
                using (var transaction = connection.BeginTransaction(deferred: false))
                {
                    EmberSqlite.Initialize(connection, transaction);
                    WriteSetting(connection, transaction, "workspace_id", Guid.NewGuid().ToString("N"));
                    WriteSetting(connection, transaction, "detail_mode", "inline");
                    if (includeSamples)
                        WriteImport(connection, transaction, ReadSamplePreview());
                    if (import is not null)
                        WriteImport(connection, transaction, import);
                    transaction.Commit();
                }
                EmberSqlite.Validate(connection);
            }
            File.Move(stagingPath, DatabasePath);
        }
        finally
        {
            File.Delete(stagingPath);
        }
    }

    public string? GetSetting(string key) => WithDatabase(connection =>
    {
        var json = EmberSqlite.Scalar(connection, null,
            "SELECT value_json FROM workspace_setting WHERE key = $key", ("$key", key)) as string;
        if (json is null)
            return null;
        using var value = JsonDocument.Parse(json);
        return value.RootElement.ValueKind == JsonValueKind.String ? value.RootElement.GetString() : null;
    });

    public void SetSetting(string key, string value) => WithDatabase(connection =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return WriteSetting(connection, null, key, value);
    });

    private static int WriteSetting(SqliteConnection connection, SqliteTransaction? transaction,
        string key, string value) => EmberSqlite.Execute(connection, transaction, """
        INSERT INTO workspace_setting(key, value_json) VALUES ($key, $value)
        ON CONFLICT(key) DO UPDATE SET value_json = excluded.value_json
        """, ("$key", key), ("$value", JsonSerializer.Serialize(value)));

    public void Save(StudyRecord record) => WithDatabase(connection =>
    {
        if (string.IsNullOrWhiteSpace(record.Title))
            throw new ArgumentException("请填写标题。");
        if (string.IsNullOrWhiteSpace(record.Id) || !EmberSqlite.IsKind(record.Kind))
            throw new ArgumentException("记录 ID 或资料类型无效。");
        using var transaction = connection.BeginTransaction(deferred: false);
        var old = EmberSqlite.ReadRecords(connection, transaction, record.Id).SingleOrDefault();
        if (!string.IsNullOrWhiteSpace(record.Url) && EmberSqlite.PageKey(record.Url) is null && record.Url != old?.Url)
            throw new ArgumentException("原文链接须为以 HTTP 或 HTTPS 开头的完整地址。");
        if (old is null && record.Revision > 0)
            throw new InvalidOperationException("记录已删除，请关闭编辑窗口。");
        var revision = record.Revision > 0 ? record.Revision : old?.Revision;
        EmberSqlite.WriteRecord(connection, transaction, record, revision);
        EmberSqlite.ReplacePaperLinks(connection, transaction, record.Id, record.PaperIds);
        var updated = EmberSqlite.ReadRecords(connection, transaction, record.Id).Single();
        transaction.Commit();
        PublishRecord(updated);
        return updated;
    });

    public void Delete(StudyRecord record) => WithDatabase(connection =>
    {
        using var transaction = connection.BeginTransaction(deferred: false);
        // If a linked paper is removed, pending edits on its dependent records also become stale.
        EmberSqlite.Execute(connection, transaction, """
            UPDATE study_record SET revision = revision + 1, updated_utc_ms = $updated
            WHERE id IN (SELECT record_id FROM study_record_paper WHERE paper_id = $id)
            """, ("$id", record.Id), ("$updated", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        var affected = EmberSqlite.Execute(connection, transaction, """
            DELETE FROM study_record WHERE id = $id AND ($revision = 0 OR revision = $revision)
            """, ("$id", record.Id), ("$revision", record.Revision));
        if (affected == 0)
            throw new InvalidOperationException("记录已更改或删除，请重新打开详情。");
        var records = EmberSqlite.ReadRecords(connection, transaction);
        transaction.Commit();
        PublishSnapshot(records);
        return affected;
    });

    public void SetReviewFirst(StudyRecord record, bool reviewFirst) => WithDatabase(connection =>
    {
        using var transaction = connection.BeginTransaction(deferred: false);
        var current = EmberSqlite.ReadRecords(connection, transaction, record.Id).SingleOrDefault();
        if (current is null)
            throw new InvalidOperationException("记录已删除，请关闭详情。");
        if (current.ReviewFirst == reviewFirst)
        {
            transaction.Commit();
            return current;
        }
        if (record.Revision > 0 && current.Revision != record.Revision)
            throw new InvalidOperationException("记录已更改，请重新打开详情。");

        EmberSqlite.Execute(connection, transaction, """
            UPDATE study_record SET review_first = $review, updated_utc_ms = $updated, revision = revision + 1
            WHERE id = $id
            """, ("$review", reviewFirst ? 1 : 0), ("$updated", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            ("$id", record.Id));
        current.ReviewFirst = reviewFirst;
        current.Revision++;
        transaction.Commit();
        PublishRecord(current);
        return current;
    });

    public void CreateSnapshot(string outputPath) => WithDatabase(connection =>
    {
        var path = Path.GetFullPath(outputPath);
        using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        using var snapshot = EmberSqlite.Open(path, SqliteOpenMode.ReadWrite);
        connection.BackupDatabase(snapshot);
        EmberSqlite.SetJournalMode(snapshot);
        return true;
    });

    public StudyRecord? FindPage(PageContext page)
    {
        // WPF calls this often while displaying reading progress. Use its committed snapshot;
        // Capture rechecks the authoritative index inside the write transaction.
        var key = EmberSqlite.PageKey(page.Url);
        return Records.Where(row => row.Kind == "web" &&
            (key is not null ? EmberSqlite.PageKey(row.Url) == key :
                page.IsExample && page.Url.Length == 0 && row.Url.Length == 0 &&
                row.Source == page.Source && row.Title == page.Title))
            .OrderByDescending(row => row.Created).ThenBy(row => row.Id, StringComparer.Ordinal).FirstOrDefault();
    }

    public StudyRecord Capture(PageContext page) => WithDatabase(connection =>
    {
        var key = EmberSqlite.PageKey(page.Url);
        if (key is null)
            throw new ArgumentException("请先选择可打开的网页。");
        using var transaction = connection.BeginTransaction(deferred: false);
        var candidate = EmberSqlite.Scalar(connection, transaction, """
            SELECT id FROM study_record WHERE url_key = $key AND kind = 'web'
            ORDER BY created_utc_ms DESC, id LIMIT 1
            """, ("$key", key)) as string;
        if (candidate is not null)
        {
            var existing = EmberSqlite.ReadRecords(connection, transaction, candidate).Single();
            transaction.Commit();
            return existing;
        }

        var record = new StudyRecord
        {
            Kind = "web", Title = string.IsNullOrWhiteSpace(page.Title) ? new Uri(page.Url).Host : page.Title,
            Url = page.Url, Source = page.Source, Summary = page.Summary, Tags = [..page.Tags]
        };
        EmberSqlite.WriteRecord(connection, transaction, record);
        var captured = EmberSqlite.ReadRecords(connection, transaction, record.Id).Single();
        transaction.Commit();
        PublishRecord(captured);
        return captured;
    });

    private T WithDatabase<T>(Func<SqliteConnection, T> operation)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            try
            {
                using var connection = EmberSqlite.Open(DatabasePath, SqliteOpenMode.ReadWrite);
                return operation(connection);
            }
            catch (SqliteException error)
            {
                throw EmberSqlite.Explain(error);
            }
        }
    }

    private void PublishRecord(StudyRecord updated) => Publish(() =>
    {
        var current = Records.FirstOrDefault(row => row.Id == updated.Id);
        if (current is null)
            Records.Insert(0, updated);
        else
            Records[Records.IndexOf(current)] = updated;
    });

    private void PublishSnapshot(IReadOnlyList<StudyRecord> snapshot) => Publish(() => records.Apply(snapshot));

    private void Publish(Action action)
    {
        notifications.Enqueue(action);
        if (ownerContext is not null && ownerThread != Environment.CurrentManagedThreadId)
            ownerContext.Post(_ => FlushNotifications(), null);
        else
            FlushNotifications();
    }

    private void FlushNotifications()
    {
        lock (gate)
        {
            while (notifications.TryDequeue(out var action))
                action();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            workspaceLock.Dispose();
        }
    }

    private sealed class RecordCollection(IEnumerable<StudyRecord> initial) : ObservableCollection<StudyRecord>(initial)
    {
        internal void Apply(IReadOnlyList<StudyRecord> snapshot)
        {
            CheckReentrancy();
            var current = Items.ToDictionary(record => record.Id, StringComparer.Ordinal);
            Items.Clear();
            foreach (var row in snapshot)
                Items.Add(current.TryGetValue(row.Id, out var prior) && prior.Revision == row.Revision ? prior : row);
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }
}
