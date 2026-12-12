namespace VniteGameCache.Persistence;

public sealed class DirectoryFingerprintRepository(SqliteConnectionFactory factory) : IDirectoryFingerprintRepository
{
    public void UpsertMany(IEnumerable<DirectoryFingerprintRecord> records)
    {
        using var connection = factory.OpenConnection();
        using var transaction = connection.BeginTransaction();
        foreach (var record in records)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO directory_fingerprints(game_id, relative_path, direct_file_count, direct_directory_count,
                aggregate_size_bytes, latest_known_modified_utc, source_revision, created_utc, updated_utc)
                VALUES($game_id, $relative_path, $direct_file_count, $direct_directory_count, $aggregate_size_bytes,
                $latest_known_modified_utc, $source_revision, $created_utc, $updated_utc)
                ON CONFLICT(game_id, relative_path) DO UPDATE SET
                direct_file_count=excluded.direct_file_count, direct_directory_count=excluded.direct_directory_count,
                aggregate_size_bytes=excluded.aggregate_size_bytes, latest_known_modified_utc=excluded.latest_known_modified_utc,
                source_revision=excluded.source_revision, updated_utc=excluded.updated_utc;
                """;
            command.Parameters.AddWithValue("$game_id", record.GameId);
            command.Parameters.AddWithValue("$relative_path", record.RelativePath);
            command.Parameters.AddWithValue("$direct_file_count", record.DirectFileCount);
            command.Parameters.AddWithValue("$direct_directory_count", record.DirectDirectoryCount);
            command.Parameters.AddWithValue("$aggregate_size_bytes", record.AggregateSizeBytes);
            command.Parameters.AddWithValue("$latest_known_modified_utc", (object?)DbConvert.Utc(record.LatestKnownModifiedUtc) ?? DBNull.Value);
            command.Parameters.AddWithValue("$source_revision", record.SourceRevision);
            command.Parameters.AddWithValue("$created_utc", DbConvert.Utc(record.CreatedUtc));
            command.Parameters.AddWithValue("$updated_utc", DbConvert.Utc(record.UpdatedUtc));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public IReadOnlyList<DirectoryFingerprintRecord> ListByGame(string gameId)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM directory_fingerprints WHERE game_id = $game_id ORDER BY relative_path;";
        command.Parameters.AddWithValue("$game_id", gameId);
        using var reader = command.ExecuteReader();
        var records = new List<DirectoryFingerprintRecord>();
        while (reader.Read())
        {
            records.Add(new DirectoryFingerprintRecord
            {
                GameId = reader.String("game_id"),
                RelativePath = reader.String("relative_path"),
                DirectFileCount = reader.Int64("direct_file_count"),
                DirectDirectoryCount = reader.Int64("direct_directory_count"),
                AggregateSizeBytes = reader.Int64("aggregate_size_bytes"),
                LatestKnownModifiedUtc = DbConvert.DateOrNull(reader.NullableString("latest_known_modified_utc")),
                SourceRevision = reader.Int64("source_revision"),
                CreatedUtc = DbConvert.Date(reader.String("created_utc")),
                UpdatedUtc = DbConvert.Date(reader.String("updated_utc"))
            });
        }
        return records;
    }
}
