using Microsoft.Data.Sqlite;

namespace VniteGameCache.Persistence;

public sealed class ConflictRepository(SqliteConnectionFactory factory) : IConflictRepository
{
    public void Create(ConflictRecord record)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO conflict_records(conflict_id, game_id, mutable_path_id, relative_path, local_version_json,
            nas_version_json, detected_utc, resolution_state, resolved_utc, resolution_payload_json)
            VALUES($conflict_id, $game_id, $mutable_path_id, $relative_path, $local_version_json,
            $nas_version_json, $detected_utc, $resolution_state, $resolved_utc, $resolution_payload_json);
            """;
        command.Parameters.AddWithValue("$conflict_id", record.ConflictId);
        command.Parameters.AddWithValue("$game_id", record.GameId);
        command.Parameters.AddWithValue("$mutable_path_id", record.MutablePathId);
        command.Parameters.AddWithValue("$relative_path", record.RelativePath);
        command.Parameters.AddWithValue("$local_version_json", record.LocalVersionJson);
        command.Parameters.AddWithValue("$nas_version_json", record.NasVersionJson);
        command.Parameters.AddWithValue("$detected_utc", DbConvert.Utc(record.DetectedUtc));
        command.Parameters.AddWithValue("$resolution_state", DbConvert.Enum(record.ResolutionState));
        command.Parameters.AddWithValue("$resolved_utc", (object?)DbConvert.Utc(record.ResolvedUtc) ?? DBNull.Value);
        command.Parameters.AddWithValue("$resolution_payload_json", (object?)record.ResolutionPayloadJson ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<ConflictRecord> GetUnresolvedByGame(string gameId)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM conflict_records WHERE game_id=$game_id AND resolution_state='Unresolved' ORDER BY detected_utc;";
        command.Parameters.AddWithValue("$game_id", gameId);
        using var reader = command.ExecuteReader();
        var records = new List<ConflictRecord>();
        while (reader.Read()) records.Add(ReadConflict(reader));
        return records;
    }

    public void Resolve(string conflictId, string resolutionPayloadJson)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE conflict_records SET resolution_state='Resolved', resolved_utc=$resolved_utc, resolution_payload_json=$payload WHERE conflict_id=$conflict_id;";
        command.Parameters.AddWithValue("$conflict_id", conflictId);
        command.Parameters.AddWithValue("$resolved_utc", DbConvert.Utc(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$payload", resolutionPayloadJson);
        command.ExecuteNonQuery();
    }

    private static ConflictRecord ReadConflict(SqliteDataReader reader) => new()
    {
        ConflictId = reader.String("conflict_id"),
        GameId = reader.String("game_id"),
        MutablePathId = reader.String("mutable_path_id"),
        RelativePath = reader.String("relative_path"),
        LocalVersionJson = reader.String("local_version_json"),
        NasVersionJson = reader.String("nas_version_json"),
        DetectedUtc = DbConvert.Date(reader.String("detected_utc")),
        ResolutionState = DbConvert.Enum<ResolutionState>(reader.String("resolution_state")),
        ResolvedUtc = DbConvert.DateOrNull(reader.NullableString("resolved_utc")),
        ResolutionPayloadJson = reader.NullableString("resolution_payload_json")
    };
}
