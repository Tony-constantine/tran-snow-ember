namespace TranSnowEmber;

public sealed partial class LibraryStore
{
    internal event Action<string?, string?>? TopicChanged;

    internal string[] ReadTopicNames() => WithDatabase(connection =>
    {
        using var command = EmberSqlite.Command(connection, null, "SELECT display_name FROM tag ORDER BY normalized_name");
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
            names.Add(reader.GetString(0));
        return names.ToArray();
    });

    internal string CreateTopic(string name) => WithDatabase(connection =>
    {
        var topic = ValidateTopic(name);
        var inserted = EmberSqlite.Execute(connection, null, """
            INSERT INTO tag (display_name, normalized_name) VALUES ($name, $key)
            ON CONFLICT(normalized_name) DO NOTHING
            """, ("$name", topic), ("$key", EmberSqlite.TagKey(topic)));
        if (inserted == 0)
            throw new InvalidOperationException("这个知识点已存在，请使用其他名称。");

        Publish(() => TopicChanged?.Invoke(null, topic));
        return topic;
    });

    public void DeleteTopic(string name) => WithDatabase(connection =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var key = EmberSqlite.TagKey(name.Trim());
        using var transaction = connection.BeginTransaction(deferred: false);
        var previous = EmberSqlite.Scalar(connection, transaction,
            "SELECT display_name FROM tag WHERE normalized_name=$key", ("$key", key)) as string
            ?? throw new InvalidOperationException("该知识点已不存在。");
        EmberSqlite.Execute(connection, transaction, """
            UPDATE study_record SET revision=revision+1, updated_utc_ms=$now
            WHERE id IN (SELECT record_id FROM study_record_tag JOIN tag ON tag.id=tag_id WHERE normalized_name=$key)
            """, ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("$key", key));
        EmberSqlite.Execute(connection, transaction, "DELETE FROM tag WHERE normalized_name=$key", ("$key", key));
        var snapshot = EmberSqlite.ReadRecords(connection, transaction);
        transaction.Commit();
        PublishSnapshot(snapshot);
        Publish(() => TopicChanged?.Invoke(previous, null));
        return true;
    });

    internal string RenameTopic(string currentName, string newName) => WithDatabase(connection =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentName);
        var topic = ValidateTopic(newName);
        var currentKey = EmberSqlite.TagKey(currentName.Trim());
        var nextKey = EmberSqlite.TagKey(topic);
        using var transaction = connection.BeginTransaction(deferred: false);
        var previous = EmberSqlite.Scalar(connection, transaction,
            "SELECT display_name FROM tag WHERE normalized_name = $key", ("$key", currentKey)) as string;
        if (previous is null)
            throw new InvalidOperationException("找不到这个知识点，请重新打开知识点索引。");

        if (previous == topic)
        {
            transaction.Commit();
            return previous;
        }

        if (currentKey != nextKey && EmberSqlite.Scalar(connection, transaction,
            "SELECT 1 FROM tag WHERE normalized_name = $key", ("$key", nextKey)) is not null)
            throw new InvalidOperationException("这个知识点已存在，请使用其他名称。");

        var affected = EmberSqlite.Execute(connection, transaction, """
            UPDATE study_record SET revision = revision + 1, updated_utc_ms = $updated
            WHERE id IN (
                SELECT link.record_id FROM study_record_tag link
                JOIN tag ON tag.id = link.tag_id WHERE tag.normalized_name = $key
            )
            """, ("$updated", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("$key", currentKey));
        EmberSqlite.Execute(connection, transaction, """
            UPDATE tag SET display_name = $name, normalized_name = $nextKey WHERE normalized_name = $key
            """, ("$name", topic), ("$nextKey", nextKey), ("$key", currentKey));
        var snapshot = affected == 0 ? null : EmberSqlite.ReadRecords(connection, transaction);
        transaction.Commit();
        if (snapshot is not null)
            PublishSnapshot(snapshot);
        Publish(() => TopicChanged?.Invoke(previous, topic));
        return topic;
    });
}
