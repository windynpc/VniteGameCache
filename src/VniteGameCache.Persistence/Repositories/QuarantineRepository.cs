using Microsoft.Data.Sqlite;

namespace VniteGameCache.Persistence;

public sealed class QuarantineRepository(SqliteConnectionFactory factory) : IQuarantineRepository
{
    public void Create(QuarantineEntryRecord record)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO quarantine_entries(quarantine_id, game_id, original_cache_root, quarantine_path, reason,
            created_utc, restored_utc, deleted_utc, size_bytes, file_count, contains_possible_save_data)
            VALUES($quarantine_id, $game_id, $original_cache_root, $quarantine_path, $reason,
            $created_utc, $restored_utc, $deleted_utc, $size_bytes, $file_count, $contains_possible_save_data);
            """;
        command.Parameters.AddWithValue("$quarantine_id", record.QuarantineId);
        command.Parameters.AddWithValue("$game_id", record.GameId);
        command.Parameters.AddWithValue("$original_cache_root", record.OriginalCacheRoot);
        command.Parameters.AddWithValue("$quarantine_path", record.QuarantinePath);
        command.Parameters.AddWithValue("$reason", record.Reason);
        command.Parameters.AddWithValue("$created_utc", DbConvert.Utc(record.CreatedUtc));
        command.Parameters.AddWithValue("$restored_utc", (object?)DbConvert.Utc(record.RestoredUtc) ?? DBNull.Value);
        command.Parameters.AddWithValue("$deleted_utc", (object?)DbConvert.Utc(record.DeletedUtc) ?? DBNull.Value);
        command.Parameters.AddWithValue("$size_bytes", record.SizeBytes);
        command.Parameters.AddWithValue("$file_count", record.FileCount);
        command.Parameters.AddWithValue("$contains_possible_save_data", record.ContainsPossibleSaveData ? 1 : 0);
        command.ExecuteNonQuery();
    }

    public QuarantineEntryRecord? GetById(string quarantineId)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM quarantine_entries WHERE quarantine_id=$quarantine_id;";
        command.Parameters.AddWithValue("$quarantine_id", quarantineId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    public IReadOnlyList<QuarantineEntryRecord> ListByGame(string gameId)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM quarantine_entries WHERE game_id=$game_id ORDER BY created_utc DESC;";
        command.Parameters.AddWithValue("$game_id", gameId);
        using var reader = command.ExecuteReader();
        var records = new List<QuarantineEntryRecord>();
        while (reader.Read()) records.Add(Read(reader));
        return records;
    }

    public IReadOnlyList<QuarantineEntryRecord> ListActive()
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT * FROM quarantine_entries
            WHERE restored_utc IS NULL
              AND deleted_utc IS NULL
            ORDER BY created_utc DESC;
            """;
        using var reader = command.ExecuteReader();
        var records = new List<QuarantineEntryRecord>();
        while (reader.Read()) records.Add(Read(reader));
        return records;
    }

    public QuarantineEntryRecord? GetLatestRestorable(string gameId, string originalCacheRoot)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT * FROM quarantine_entries
            WHERE game_id=$game_id
              AND original_cache_root=$original_cache_root
              AND restored_utc IS NULL
              AND deleted_utc IS NULL
            ORDER BY created_utc DESC
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$game_id", gameId);
        command.Parameters.AddWithValue("$original_cache_root", originalCacheRoot);
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    public void MarkRestored(string quarantineId, DateTimeOffset restoredUtc) => Mark(quarantineId, "restored_utc", restoredUtc);
    public void MarkDeleted(string quarantineId, DateTimeOffset deletedUtc) => Mark(quarantineId, "deleted_utc", deletedUtc);

    public void Delete(string quarantineId)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM quarantine_entries WHERE quarantine_id=$quarantine_id;";
        command.Parameters.AddWithValue("$quarantine_id", quarantineId);
        command.ExecuteNonQuery();
    }

    private void Mark(string quarantineId, string column, DateTimeOffset value)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE quarantine_entries SET {column}=$value WHERE quarantine_id=$quarantine_id;";
        command.Parameters.AddWithValue("$quarantine_id", quarantineId);
        command.Parameters.AddWithValue("$value", DbConvert.Utc(value));
        command.ExecuteNonQuery();
    }

    private static QuarantineEntryRecord Read(SqliteDataReader reader) => new()
    {
        QuarantineId = reader.String("quarantine_id"),
        GameId = reader.String("game_id"),
        OriginalCacheRoot = reader.String("original_cache_root"),
        QuarantinePath = reader.String("quarantine_path"),
        Reason = reader.String("reason"),
        CreatedUtc = DbConvert.Date(reader.String("created_utc")),
        RestoredUtc = DbConvert.DateOrNull(reader.NullableString("restored_utc")),
        DeletedUtc = DbConvert.DateOrNull(reader.NullableString("deleted_utc")),
        SizeBytes = reader.Int64("size_bytes"),
        FileCount = reader.Int64("file_count"),
        ContainsPossibleSaveData = reader.Int64("contains_possible_save_data") == 1
    };
}
