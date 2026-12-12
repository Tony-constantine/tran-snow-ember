using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace TranSnowEmber;

internal static class ZoteroReader
{
    internal sealed record Tab(long Id, string Title, bool Selected);
    private sealed record Paper(long Id, string Title, string Identity);
    private static readonly object Gate = new();
    private static DateTime loaded, catalogLoaded;
    private static string? profile;
    private static string? data;
    private static List<Tab> tabs = [];
    private static List<Paper> catalog = [];

    internal static string? OpenLink(string? identity) =>
        identity != null && Regex.IsMatch(identity, @"\Azotero://open-pdf/(library|groups/[0-9]+)/items/[A-Z0-9]{8}\z")
            ? identity : null;

    private static string? Profile()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"Zotero","Zotero");
        string? fallback = null;
        foreach (var section in File.ReadAllText(Path.Combine(root,"profiles.ini")).Split("[Profile").Skip(1))
        {
            var path = Regex.Match(section, @"(?m)^Path=(.+)").Groups[1].Value.Trim();
            if (path.Length == 0) continue;
            var folder = Path.GetFullPath(path,root);
            if (!File.Exists(Path.Combine(folder,"prefs.js"))) continue;
            if (section.Contains("Default=1")) return folder;
            fallback ??= folder;
        }
        return fallback;
    }

    internal static string DataDirectory(string folder)
    {
        string prefs = File.ReadAllText(Path.Combine(folder,"prefs.js"));
        if (prefs.Contains("\"extensions.zotero.useDataDir\", true"))
        {
            foreach (var line in prefs.Split('\n'))
            {
                if (!line.StartsWith("user_pref(\"extensions.zotero.dataDir\",")) continue;
                var path = JsonSerializer.Deserialize<string>(line[(line.IndexOf(',')+1)..line.LastIndexOf(')')]);
                if (path != null && Path.IsPathFullyQualified(path)) return path;
            }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Zotero");
    }

    internal static List<Tab> Session(string folder)
    {
        using var file = new FileStream(Path.Combine(folder,"session.json"), FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var json = JsonDocument.Parse(file);
        var result = new List<Tab>();
        foreach (var window in json.RootElement.GetProperty("windows").EnumerateArray())
        {
            if (!window.TryGetProperty("tabs",out var entries)) continue;
            foreach (var entry in entries.EnumerateArray())
                if (entry.TryGetProperty("type",out var type) && type.GetString() is "reader" or "reader-unloaded" &&
                    entry.TryGetProperty("data",out var info) && info.TryGetProperty("itemID",out var id) && id.TryGetInt64(out var number))
                    result.Add(new(number,entry.TryGetProperty("title",out var title) ? title.GetString() ?? "" : "",
                        entry.TryGetProperty("selected",out var selected) && selected.ValueKind == JsonValueKind.True));
        }
        return result.DistinctBy(t=>t.Id).ToList();
    }

    // Zotero can hold an exclusive SQLite lock while its reader is open.
    // Never open a writable connection in its data directory or copy shared-memory locks.
    private static List<Paper> ReadCatalog(string dir)
    {
        var source = Path.Combine(dir,"zotero.sqlite");
        var wal = source + "-wal";
        if (!File.Exists(wal))
        {
            try { return QueryCatalog(source); }
            catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6 or 14) { }
        }
        static (long Size, DateTime Changed) Stamp(string file)
        {
            var info = new FileInfo(file);
            return info.Exists ? (info.Length,info.LastWriteTimeUtc) : (-1,DateTime.MinValue);
        }
        var temp = Path.Combine(AppContext.BaseDirectory, ".zotero-" + Guid.NewGuid().ToString("N") + ".sqlite");
        try
        {
            var before = (Stamp(source),Stamp(wal));
            if (File.Exists(source + "-journal")) throw new IOException("Zotero 正在更新，请稍后再试。");
            File.Copy(source,temp);
            if (before.Item2.Size > 32) File.Copy(wal,temp+"-wal");
            if (before != (Stamp(source),Stamp(wal)) || File.Exists(source+"-journal"))
                throw new IOException("Zotero 数据在读取期间发生变化。");
            return QueryCatalog(temp);
        }
        finally
        {
            foreach (var suffix in new[] { "-shm", "-wal", "" }) File.Delete(temp+suffix);
        }
    }

    private static List<Paper> QueryCatalog(string path)
    {
        var options = new SqliteConnectionStringBuilder { DataSource = path,
            Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1 };
        using var db = new SqliteConnection(options.ConnectionString);
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF; PRAGMA temp_store=MEMORY;";
        command.ExecuteNonQuery();
        command.CommandText = """
            SELECT a.itemID,i.key,l.type,g.groupID,v.value
            FROM itemAttachments a JOIN items i ON i.itemID=a.itemID
            JOIN libraries l ON l.libraryID=i.libraryID LEFT JOIN groups g ON g.libraryID=l.libraryID
            LEFT JOIN itemData d ON d.itemID=coalesce(a.parentItemID,a.itemID)
                AND d.fieldID=(SELECT fieldID FROM fields WHERE fieldName='title')
            LEFT JOIN itemDataValues v ON v.valueID=d.valueID
            WHERE a.contentType='application/pdf' AND NOT EXISTS
                (SELECT 1 FROM deletedItems x WHERE x.itemID=a.itemID OR x.itemID=a.parentItemID)
            """;
        using var reader = command.ExecuteReader();
        var result = new List<Paper>();
        while (reader.Read())
        {
            string? scope = reader.GetString(2) == "user" ? "library" :
                !reader.IsDBNull(3) ? "groups/" + reader.GetInt64(3) : null;
            if (scope == null) continue;
            var identity = $"zotero://open-pdf/{scope}/items/{reader.GetString(1)}";
            if (OpenLink(identity) != null)
                result.Add(new(reader.GetInt64(0), reader.IsDBNull(4) ? "" : reader.GetString(4), identity));
        }
        return result;
    }

    private static string Normalize(string value) => string.Concat(value.Where(char.IsLetterOrDigit)).ToUpperInvariant();
    private static bool Matches(string label,string title)
    {
        var a=Normalize(label);
        var b=Normalize(title);
        return a.Length > 0 && (a==b || b.Length>=10 && a.Contains(b) || a.Length>=15 && b.StartsWith(a));
    }

    internal static ForegroundTarget[] Resolve(ForegroundTarget window, IEnumerable<string> visible)
    {
        lock (Gate)
        {
            if ((DateTime.UtcNow-loaded).TotalSeconds > 1)
            {
                try
                {
                    profile ??= Profile();
                    if (profile == null) return [];
                    var directory = DataDirectory(profile);
                    var current = File.Exists(Path.Combine(profile,"session.json")) ? Session(profile) : [];
                    bool reload = directory != data || catalog.Count==0 ||
                        !tabs.SequenceEqual(current) && current.Any(tab=>!catalog.Any(p=>p.Id==tab.Id)) ||
                        (DateTime.UtcNow-catalogLoaded).TotalMinutes>5;
                    if (reload)
                    {
                        catalog = ReadCatalog(directory);
                        catalogLoaded=DateTime.UtcNow;
                    }
                    data=directory;
                    tabs=current;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException or
                    JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException)
                {
                    tabs=[];
                    catalog=[];
                }
                loaded=DateTime.UtcNow;
            }
            return ResolveTabs(window,visible,tabs,catalog);
        }
    }

    private static ForegroundTarget[] ResolveTabs(ForegroundTarget window,IEnumerable<string> visible,
        List<Tab> session,List<Paper> papers)
    {
        var results = new List<ForegroundTarget>();
        var live = visible.Where(x=>x.Length>0 && x is not ("Zotero" or "我的文库" or "My Library")).Distinct().ToList();
        var open = session.Join(papers,t=>t.Id,p=>p.Id,(t,p)=>(t,p)).ToList();
        void Add(Paper paper, bool confirmed)
        {
            var title = string.IsNullOrWhiteSpace(paper.Title) ? session.FirstOrDefault(t=>t.Id==paper.Id)?.Title : paper.Title;
            if (string.IsNullOrWhiteSpace(title)) return;
            results.Add(window with { Title=title,DocumentIdentity=paper.Identity, RequiresConfirmation=!confirmed });
        }
        foreach (var label in live)
        {
            var found = open.Where(pair=>Matches(label,pair.t.Title)||Matches(label,pair.p.Title)).Select(pair=>pair.p).ToArray();
            if (found.Length==0) found=papers.Where(p=>Matches(label,p.Title)).ToArray();
            foreach (var paper in found) Add(paper,true);
        }
        // Session snapshots can lag a closed tab. Never auto-save from a snapshot alone.
        foreach (var pair in open) Add(pair.p,false);
        return results.DistinctBy(r=>r.DocumentIdentity).ToArray();
    }

    internal static ForegroundContent Extract(ForegroundTarget target)
    {
        var identity=OpenLink(target.DocumentIdentity);
        if (identity != null && data is { } dir)
        {
            try
            {
                string path=Path.Combine(dir,"storage",identity.Split('/')[^1],".zotero-ft-cache");
                using var input = new StreamReader(path);
                var buffer=new char[20000];
                string body = new string(buffer,0,input.ReadBlock(buffer,0,buffer.Length)).Trim();
                if (body.Length>0) return new(target,"accessible",body,null);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return new(target,"link",null,"未找到索引正文，已获取论文题名和 Zotero 链接。");
    }
}
