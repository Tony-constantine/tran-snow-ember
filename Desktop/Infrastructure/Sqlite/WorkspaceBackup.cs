using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace TranSnowEmber;

internal static class WorkspaceBackup
{
    private const string Format = "transnow-ember-backup";
    private const string ManifestName = "manifest.json";
    private const string DatabaseEntryName = "Data/ember.db";
    private const long MaximumDatabaseLength = 2L * 1024 * 1024 * 1024;
    private const int MaximumManifestLength = 64 * 1024;
    private static readonly JsonSerializerOptions ManifestJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        WriteIndented = true
    };

    public static void Export(LibraryStore store, string backupPath)
    {
        var destination = Path.GetFullPath(backupPath);
        if (File.Exists(destination))
            throw new IOException("此备份文件已存在，请为新备份指定其他名称。");
        var directory = Path.GetDirectoryName(destination)!;
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"找不到备份保存目录：{directory}");

        // Stage on the destination volume so the verified archive can be renamed atomically.
        var temporary = Path.Combine(directory, ".ember-backup-" + Guid.NewGuid().ToString("N"));
        var snapshot = Path.Combine(temporary, "ember.db");
        var stagedArchive = Path.Combine(temporary, "backup.zip");
        Directory.CreateDirectory(temporary);
        try
        {
            store.CreateSnapshot(snapshot);
            var snapshotTime = DateTimeOffset.UtcNow;
            var schemaVersion = ValidateDatabase(snapshot);
            using (var database = File.OpenRead(snapshot))
            {
                if (database.Length > MaximumDatabaseLength)
                    throw new InvalidDataException("记录库超过备份格式支持的 2 GiB 上限。");

                var version = typeof(WorkspaceBackup).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                    ?.InformationalVersion ?? typeof(WorkspaceBackup).Assembly.GetName().Version?.ToString() ?? "1.0.0";
                var manifest = new Manifest(Format, 1, version, schemaVersion, snapshotTime,
                    [new Entry(DatabaseEntryName, database.Length, Convert.ToHexStringLower(SHA256.HashData(database)))]);
                database.Position = 0;
                using var output = new FileStream(stagedArchive, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                {
                    using (var header = zip.CreateEntry(ManifestName).Open())
                        JsonSerializer.Serialize(header, manifest, ManifestJson);
                    using var contents = zip.CreateEntry(DatabaseEntryName, CompressionLevel.Optimal).Open();
                    database.CopyTo(contents);
                }
                output.Flush(flushToDisk: true);
            }

            using (var zip = ZipFile.OpenRead(stagedArchive))
            {
                var (manifest, entry) = ReadManifest(zip);
                CopyVerifiedDatabase(entry, manifest.Entries[0], Stream.Null);
            }
            File.Move(stagedArchive, destination);
        }
        finally
        {
            RemoveTemporaryFiles(stagedArchive, snapshot, snapshot + "-journal", temporary);
        }
    }

    public static void Restore(string backupPath, string workspaceRoot)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var destinationData = Path.Combine(root, "Data");
        if (Directory.Exists(destinationData) || File.Exists(destinationData))
            throw new IOException("目标工作区已有 Data，请选择其他目录。");

        using var zip = ZipFile.OpenRead(backupPath);
        var (manifest, entry) = ReadManifest(zip);
        EnsureFreeSpace(root, manifest.Entries[0].Bytes);

        // With an existing workspace, stage on its own volume. For a new workspace,
        // stage next to it so the entire validated directory can be moved into place.
        var rootExists = Directory.Exists(root);
        var stagingParent = rootExists ? root : Path.GetDirectoryName(root)!;
        var stagingRoot = Path.Combine(stagingParent, ".ember-restore-" + Guid.NewGuid().ToString("N"));
        var stagingData = Path.Combine(stagingRoot, "Data");
        var database = Path.Combine(stagingData, "ember.db");
        try
        {
            Directory.CreateDirectory(stagingData);
            using (var output = new FileStream(database, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                CopyVerifiedDatabase(entry, manifest.Entries[0], output);
                output.Flush(flushToDisk: true);
            }

            if (ValidateDatabase(database) != manifest.SchemaVersion)
                throw new InvalidDataException("备份清单中的架构版号与数据库不符。");

            if (rootExists)
                Directory.Move(stagingData, destinationData);
            else
                Directory.Move(stagingRoot, root);
        }
        finally
        {
            RemoveTemporaryFiles(database, stagingData, stagingRoot);
        }
    }

    private static (Manifest Manifest, ZipArchiveEntry Database) ReadManifest(ZipArchive zip)
    {
        if (zip.Entries.Count != 2 || zip.GetEntry(ManifestName) is not { } manifestEntry
            || zip.GetEntry(DatabaseEntryName) is not { } databaseEntry
            || !IsRegularFile(manifestEntry) || !IsRegularFile(databaseEntry))
            throw new InvalidDataException("备份必须且只能包含 manifest.json 和 Data/ember.db 两个文件。");

        if (manifestEntry.Length is <= 0 or > MaximumManifestLength)
            throw new InvalidDataException("备份清单大小无效。");

        Manifest manifest;
        try
        {
            using var input = manifestEntry.Open();
            var json = new byte[(int)manifestEntry.Length];
            input.ReadExactly(json);
            if (input.ReadByte() != -1)
                throw new InvalidDataException("备份清单的长度与实际内容不一致。");
            manifest = JsonSerializer.Deserialize<Manifest>(json, ManifestJson)
                ?? throw new InvalidDataException("备份清单为空。");
        }
        catch (Exception error) when (error is JsonException or EndOfStreamException)
        {
            throw new InvalidDataException("无法读取备份清单。", error);
        }

        if (manifest.Format != Format)
            throw new InvalidDataException("所选文件不是雪烬备份。");
        if (manifest.FormatVersion != 1)
            throw new InvalidDataException($"不支持备份格式版号 {manifest.FormatVersion}，请使用支持该版号的雪烬。");
        if (manifest.SchemaVersion is < 1 || manifest.SchemaVersion > EmberSqlite.Version)
            throw new InvalidDataException($"不支持备份架构版号 {manifest.SchemaVersion}，请使用支持该版号的雪烬。");
        if (string.IsNullOrWhiteSpace(manifest.AppVersion) || manifest.CreatedUtc == default
            || manifest.CreatedUtc.Offset != TimeSpan.Zero || manifest.Entries is not [Entry file]
            || file.Path != DatabaseEntryName || file.Bytes is < 0 or > MaximumDatabaseLength
            || file.Bytes != databaseEntry.Length || file.Sha256 is not { Length: 64 }
            || !file.Sha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("备份清单中的时间、数据库路径、长度或校验值无效。");

        return (manifest, databaseEntry);
    }

    private static bool IsRegularFile(ZipArchiveEntry file)
    {
        const int unsupportedWindowsAttributes = (int)(FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device);
        var unixFileType = (uint)file.ExternalAttributes >> 16 & 0xF000;
        return (file.ExternalAttributes & unsupportedWindowsAttributes) == 0
            && unixFileType is 0 or 0x8000;
    }

    private static void CopyVerifiedDatabase(ZipArchiveEntry entry, Entry expected, Stream output)
    {
        using var input = entry.Open();
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long copied = 0;
        int read;
        while ((read = input.Read(buffer)) != 0)
        {
            copied += read;
            if (copied > expected.Bytes)
                throw new InvalidDataException("备份数据库解包后的长度超出清单声明。");
            digest.AppendData(buffer, 0, read);
            output.Write(buffer, 0, read);
        }
        if (copied != expected.Bytes || !CryptographicOperations.FixedTimeEquals(
                digest.GetHashAndReset(), Convert.FromHexString(expected.Sha256)))
            throw new InvalidDataException("备份数据库的长度或 SHA-256 校验不一致。");
    }

    private static int ValidateDatabase(string path)
    {
        try
        {
            using var restored = EmberSqlite.Open(path, SqliteOpenMode.ReadOnly);
            if (Convert.ToInt32(EmberSqlite.Scalar(restored, null, "PRAGMA application_id")) != EmberSqlite.ApplicationId)
                throw new InvalidDataException("备份中的数据库不是雪烬工作区。");
            var version = Convert.ToInt32(EmberSqlite.Scalar(restored, null, "PRAGMA user_version"));
            if (version is < 1 || version > EmberSqlite.Version)
                throw new InvalidDataException($"不支持备份数据库的架构版号 {version}，请使用支持该版号的雪烬。");
            if (!string.Equals(EmberSqlite.Scalar(restored, null, "PRAGMA journal_mode") as string, "delete",
                StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("备份数据库不能脱离日志文件单独打开。");

            using var expected = EmberSqlite.Open(":memory:", SqliteOpenMode.ReadWriteCreate);
            using (var transaction = expected.BeginTransaction())
            {
                EmberSqlite.Initialize(expected, transaction, version);
                transaction.Commit();
            }
            if (!DescribeSchema(restored).SequenceEqual(DescribeSchema(expected)))
                throw new InvalidDataException("备份中的表、字段、索引或关联约束与当前数据库架构不一致。");

            EmberSqlite.Validate(restored);
            using var check = EmberSqlite.Command(restored, null, "PRAGMA integrity_check");
            using var result = check.ExecuteReader();
            if (!result.Read() || result.GetString(0) != "ok" || result.Read())
                throw new InvalidDataException("备份数据库未通过 SQLite 完整性检查。");

            return version;
        }
        catch (SqliteException error)
        {
            throw EmberSqlite.Explain(error);
        }
    }

    private static List<(string Type, string Name, string Table, string Sql)> DescribeSchema(SqliteConnection database)
    {
        using var command = EmberSqlite.Command(database, null, """
            SELECT type, name, tbl_name, sql
            FROM sqlite_schema WHERE substr(name, 1, 7) <> 'sqlite_' ORDER BY type, name
            """);
        using var rows = command.ExecuteReader();
        var schema = new List<(string, string, string, string)>();
        while (rows.Read())
            schema.Add((rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3)));
        return schema;
    }

    private static void EnsureFreeSpace(string path, long bytes)
    {
        var volume = new DriveInfo(Path.GetPathRoot(path)!);
        if (volume.AvailableFreeSpace < bytes)
            throw new IOException("目标工作区所在磁盘空间不足。");
    }

    private static void RemoveTemporaryFiles(params string[] entries)
    {
        foreach (var entry in entries)
        {
            try
            {
                if (Directory.Exists(entry))
                    Directory.Delete(entry);
                else
                    File.Delete(entry);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private sealed record Manifest(
        [property: JsonRequired] string Format,
        [property: JsonRequired] int FormatVersion,
        [property: JsonRequired] string AppVersion,
        [property: JsonRequired] int SchemaVersion,
        [property: JsonRequired] DateTimeOffset CreatedUtc,
        [property: JsonRequired] Entry[] Entries);

    private sealed record Entry(
        [property: JsonRequired] string Path,
        [property: JsonRequired] long Bytes,
        [property: JsonRequired] string Sha256);
}
