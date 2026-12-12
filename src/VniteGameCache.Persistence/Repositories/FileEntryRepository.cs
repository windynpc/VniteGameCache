using Microsoft.Data.Sqlite;

namespace VniteGameCache.Persistence;

public sealed class FileEntryRepository(SqliteConnectionFactory factory) : IFileEntryRepository
{
    public void UpsertMany(IEnumerable<FileEntryRecord> entries)
    {
        using var connection = factory.OpenConnection();
        using var transaction = connection.BeginTransaction();
        foreach (var entry in entries)
        {
            UpsertOne(connection, transaction, entry);
        }
        transaction.Commit();
    }

    public IReadOnlyList<FileEntryRecord> ListByGame(string gameId)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM file_entries WHERE game_id = $game_id ORDER BY relative_path;";
        command.Parameters.AddWithValue("$game_id", gameId);
        using var reader = command.ExecuteReader();
        var records = new List<FileEntryRecord>();
        while (reader.Read()) records.Add(ReadFileEntry(reader));
        return records;
    }

    public FileEntryRecord? Get(string gameId, string relativePath)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM file_entries WHERE game_id = $game_id AND relative_path = $relative_path;";
        command.Parameters.AddWithValue("$game_id", gameId);
        command.Parameters.AddWithValue("$relative_path", relativePath);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadFileEntry(reader) : null;
    }

    public void DeleteByGame(string gameId)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM file_entries WHERE game_id = $game_id;";
        command.Parameters.AddWithValue("$game_id", gameId);
        command.ExecuteNonQuery();
    }

    public void ReplaceForGame(string gameId, IEnumerable<FileEntryRecord> entries)
    {
        using var connection = factory.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM file_entries WHERE game_id = $game_id;";
            delete.Parameters.AddWithValue("$game_id", gameId);
            delete.ExecuteNonQuery();
        }
        foreach (var entry in entries)
        {
            if (entry.GameId != gameId) throw new PersistenceException("invalid_game_id", "Replacement entries must match the target game_id.");
            UpsertOne(connection, transaction, entry);
        }
        transaction.Commit();
    }

    private static void UpsertOne(SqliteConnection connection, SqliteTransaction transaction, FileEntryRecord entry)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO file_entries(game_id, relative_path, size_bytes, modified_utc, file_role, quick_hash, full_hash,
            source_revision, cache_revision, created_utc, updated_utc)
            VALUES($game_id, $relative_path, $size_bytes, $modified_utc, $file_role, $quick_hash, $full_hash,
            $source_revision, $cache_revision, $created_utc, $updated_utc)
            ON CONFLICT(game_id, relative_path) DO UPDATE SET
            size_bytes=excluded.size_bytes, modified_utc=excluded.modified_utc, file_role=excluded.file_role,
            quick_hash=excluded.quick_hash, full_hash=excluded.full_hash, source_revision=excluded.source_revision,
            cache_revision=excluded.cache_revision, updated_utc=excluded.updated_utc;
            """;
        command.Parameters.AddWithValue("$game_id", entry.GameId);
        command.Parameters.AddWithValue("$relative_path", entry.RelativePath);
        command.Parameters.AddWithValue("$size_bytes", entry.SizeBytes);
        command.Parameters.AddWithValue("$modified_utc", DbConvert.Utc(entry.ModifiedUtc));
        command.Parameters.AddWithValue("$file_role", DbConvert.Enum(entry.FileRole));
        command.Parameters.AddWithValue("$quick_hash", (object?)entry.QuickHash ?? DBNull.Value);
        command.Parameters.AddWithValue("$full_hash", (object?)entry.FullHash ?? DBNull.Value);
        command.Parameters.AddWithValue("$source_revision", entry.SourceRevision);
        command.Parameters.AddWithValue("$cache_revision", entry.CacheRevision);
        command.Parameters.AddWithValue("$created_utc", DbConvert.Utc(entry.CreatedUtc));
        command.Parameters.AddWithValue("$updated_utc", DbConvert.Utc(entry.UpdatedUtc));
        command.ExecuteNonQuery();
    }

    private static FileEntryRecord ReadFileEntry(SqliteDataReader reader) => new()
    {
        GameId = reader.String("game_id"),
        RelativePath = reader.String("relative_path"),
        SizeBytes = reader.Int64("size_bytes"),
        ModifiedUtc = DbConvert.Date(reader.String("modified_utc")),
        FileRole = DbConvert.Enum<FileRole>(reader.String("file_role")),
        QuickHash = reader.NullableString("quick_hash"),
        FullHash = reader.NullableString("full_hash"),
        SourceRevision = reader.Int64("source_revision"),
        CacheRevision = reader.Int64("cache_revision"),
        CreatedUtc = DbConvert.Date(reader.String("created_utc")),
        UpdatedUtc = DbConvert.Date(reader.String("updated_utc"))
    };
}
