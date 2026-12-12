namespace VniteGameCache.Persistence;

public sealed class MutablePathRepository(SqliteConnectionFactory factory) : IMutablePathRepository
{
    public void Create(MutablePathRecord record)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO mutable_paths(mutable_path_id, game_id, path_template, path_kind, sync_mode, snapshot_enabled,
            conflict_policy, exclude_patterns_json, created_utc, updated_utc)
            VALUES($mutable_path_id, $game_id, $path_template, $path_kind, $sync_mode, $snapshot_enabled,
            $conflict_policy, $exclude_patterns_json, $created_utc, $updated_utc);
            """;
        command.Parameters.AddWithValue("$mutable_path_id", record.MutablePathId);
        command.Parameters.AddWithValue("$game_id", record.GameId);
        command.Parameters.AddWithValue("$path_template", record.PathTemplate);
        command.Parameters.AddWithValue("$path_kind", DbConvert.Enum(record.PathKind));
        command.Parameters.AddWithValue("$sync_mode", DbConvert.Enum(record.SyncMode));
        command.Parameters.AddWithValue("$snapshot_enabled", record.SnapshotEnabled ? 1 : 0);
        command.Parameters.AddWithValue("$conflict_policy", DbConvert.Enum(record.ConflictPolicy));
        command.Parameters.AddWithValue("$exclude_patterns_json", record.ExcludePatternsJson);
        command.Parameters.AddWithValue("$created_utc", DbConvert.Utc(record.CreatedUtc));
        command.Parameters.AddWithValue("$updated_utc", DbConvert.Utc(record.UpdatedUtc));
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<MutablePathRecord> ListByGame(string gameId)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM mutable_paths WHERE game_id = $game_id ORDER BY path_template;";
        command.Parameters.AddWithValue("$game_id", gameId);
        using var reader = command.ExecuteReader();
        var records = new List<MutablePathRecord>();
        while (reader.Read())
        {
            records.Add(new MutablePathRecord
            {
                MutablePathId = reader.String("mutable_path_id"),
                GameId = reader.String("game_id"),
                PathTemplate = reader.String("path_template"),
                PathKind = DbConvert.Enum<PathKind>(reader.String("path_kind")),
                SyncMode = DbConvert.Enum<SyncMode>(reader.String("sync_mode")),
                SnapshotEnabled = reader.Int64("snapshot_enabled") == 1,
                ConflictPolicy = DbConvert.Enum<ConflictPolicy>(reader.String("conflict_policy")),
                ExcludePatternsJson = reader.String("exclude_patterns_json"),
                CreatedUtc = DbConvert.Date(reader.String("created_utc")),
                UpdatedUtc = DbConvert.Date(reader.String("updated_utc"))
            });
        }
        return records;
    }
}
