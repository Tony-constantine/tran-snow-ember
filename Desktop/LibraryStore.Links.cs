using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace TranSnowEmber;

public sealed partial class LibraryStore
{
    private static void StoreFiles(SqliteConnection connection, SqliteTransaction tx, string id, List<string> files)
    {
        if (files.Any(path => !LocalDocuments.Supported(path)))
            throw new ArgumentException("仅支持本地 Word、PDF、Markdown 文件。");
        var key = "record_files:" + id;
        if (files.Count == 0)
            EmberSqlite.Execute(connection, tx, "DELETE FROM workspace_setting WHERE key=$key", ("$key",key));
        else
            EmberSqlite.Execute(connection, tx, """
                INSERT INTO workspace_setting(key,value_json) VALUES ($key,$files)
                ON CONFLICT(key) DO UPDATE SET value_json=excluded.value_json
                """, ("$key",key), ("$files",JsonSerializer.Serialize(files.Distinct(StringComparer.OrdinalIgnoreCase))));
    }

    private static void RemoveReferences(SqliteConnection connection, SqliteTransaction tx, string id)
    {
        StoreFiles(connection,tx,id,[]);
        string? Read(string key) => EmberSqlite.Scalar(connection,tx,
            "SELECT value_json FROM workspace_setting WHERE key=$key", ("$key",key)) is string json
            ? JsonSerializer.Deserialize<string>(json) : null;
        if (Read("record_card_order") is { } order)
            WriteSetting(connection,tx,"record_card_order",JsonSerializer.Serialize(
                (JsonSerializer.Deserialize<string[]>(order) ?? []).Where(entry => entry != id)));
        if (Read("study_routes") is not { } text) return;
        var routes = JsonSerializer.Deserialize<Dictionary<string,StudyRouteView.Question[]>>(text) ?? [];
        routes.Remove(id);
        foreach (var questions in routes.Values)
            for (int i = 0; i < questions.Length; i++)
                questions[i] = questions[i] with { MaterialIds = questions[i].MaterialIds.Where(key => key != id).ToArray() };
        WriteSetting(connection,tx,"study_routes",JsonSerializer.Serialize(routes));
    }
}
