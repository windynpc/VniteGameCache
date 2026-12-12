using Microsoft.Data.Sqlite;

namespace VniteGameCache.Persistence;

public sealed class LaunchCandidateRepository(SqliteConnectionFactory factory) : ILaunchCandidateRepository
{
    public void ReplaceForGame(string gameId, IEnumerable<GameLaunchCandidateRecord> candidates)
    {
        using var connection = factory.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM game_launch_candidates WHERE game_id=$game_id;";
            delete.Parameters.AddWithValue("$game_id", gameId);
            delete.ExecuteNonQuery();
        }

        foreach (var candidate in candidates)
        {
            UpsertOne(connection, transaction, candidate with { GameId = gameId });
        }

        transaction.Commit();
    }

    public void Upsert(GameLaunchCandidateRecord candidate)
    {
        using var connection = factory.OpenConnection();
        using var transaction = connection.BeginTransaction();
        UpsertOne(connection, transaction, candidate);
        transaction.Commit();
    }

    public IReadOnlyList<GameLaunchCandidateRecord> ListByGame(string gameId)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM game_launch_candidates WHERE game_id=$game_id ORDER BY is_primary DESC, is_ignored ASC, score DESC, confidence DESC, relative_path;";
        command.Parameters.AddWithValue("$game_id", gameId);
        using var reader = command.ExecuteReader();
        var records = new List<GameLaunchCandidateRecord>();
        while (reader.Read()) records.Add(Read(reader));
        return records;
    }

    public GameLaunchCandidateRecord? GetPrimary(string gameId)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM game_launch_candidates WHERE game_id=$game_id AND is_primary=1 LIMIT 1;";
        command.Parameters.AddWithValue("$game_id", gameId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    public void MarkPrimary(string gameId, string candidateId, bool userConfirmed)
    {
        using var connection = factory.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using (var clear = connection.CreateCommand())
        {
            clear.Transaction = transaction;
            clear.CommandText = "UPDATE game_launch_candidates SET is_primary=0, updated_utc=$updated_utc WHERE game_id=$game_id;";
            clear.Parameters.AddWithValue("$game_id", gameId);
            clear.Parameters.AddWithValue("$updated_utc", DbConvert.Utc(DateTimeOffset.UtcNow));
            clear.ExecuteNonQuery();
        }

        using (var mark = connection.CreateCommand())
        {
            mark.Transaction = transaction;
            mark.CommandText = "UPDATE game_launch_candidates SET is_primary=1, user_confirmed=$user_confirmed, updated_utc=$updated_utc WHERE game_id=$game_id AND candidate_id=$candidate_id;";
            mark.Parameters.AddWithValue("$game_id", gameId);
            mark.Parameters.AddWithValue("$candidate_id", candidateId);
            mark.Parameters.AddWithValue("$user_confirmed", userConfirmed ? 1 : 0);
            mark.Parameters.AddWithValue("$updated_utc", DbConvert.Utc(DateTimeOffset.UtcNow));
            if (mark.ExecuteNonQuery() == 0) throw new PersistenceException("candidate_not_found", $"Launch candidate not found: {candidateId}");
        }

        transaction.Commit();
    }

    public void SetIgnored(string gameId, string candidateId, bool ignored)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE game_launch_candidates SET is_ignored=$is_ignored, is_primary=CASE WHEN $is_ignored=1 THEN 0 ELSE is_primary END, updated_utc=$updated_utc WHERE game_id=$game_id AND candidate_id=$candidate_id;";
        command.Parameters.AddWithValue("$game_id", gameId);
        command.Parameters.AddWithValue("$candidate_id", candidateId);
        command.Parameters.AddWithValue("$is_ignored", ignored ? 1 : 0);
        command.Parameters.AddWithValue("$updated_utc", DbConvert.Utc(DateTimeOffset.UtcNow));
        if (command.ExecuteNonQuery() == 0) throw new PersistenceException("candidate_not_found", $"Launch candidate not found: {candidateId}");
    }

    private static void UpsertOne(SqliteConnection connection, SqliteTransaction transaction, GameLaunchCandidateRecord candidate)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO game_launch_candidates(candidate_id, game_id, relative_path, candidate_type, candidate_role,
            candidate_source, score, confidence, is_primary, fallback_priority, is_ignored, user_confirmed,
            file_size, last_write_utc, metadata_fingerprint, last_test_status, last_test_utc, last_launch_session_id,
            metadata_json, reasons_json, exclusion_reasons_json, created_utc, updated_utc)
            VALUES($candidate_id, $game_id, $relative_path, $candidate_type, $candidate_role,
            $candidate_source, $score, $confidence, $is_primary, $fallback_priority, $is_ignored, $user_confirmed,
            $file_size, $last_write_utc, $metadata_fingerprint, $last_test_status, $last_test_utc, $last_launch_session_id,
            $metadata_json, $reasons_json, $exclusion_reasons_json, $created_utc, $updated_utc)
            ON CONFLICT(game_id, relative_path, candidate_type) DO UPDATE SET
            candidate_role=excluded.candidate_role, candidate_source=excluded.candidate_source,
            score=excluded.score, confidence=excluded.confidence, is_primary=excluded.is_primary,
            fallback_priority=excluded.fallback_priority, is_ignored=excluded.is_ignored,
            user_confirmed=excluded.user_confirmed, file_size=excluded.file_size,
            last_write_utc=excluded.last_write_utc, metadata_fingerprint=excluded.metadata_fingerprint,
            last_test_status=excluded.last_test_status, last_test_utc=excluded.last_test_utc,
            last_launch_session_id=excluded.last_launch_session_id, metadata_json=excluded.metadata_json,
            reasons_json=excluded.reasons_json, exclusion_reasons_json=excluded.exclusion_reasons_json,
            updated_utc=excluded.updated_utc;
            """;
        Add(command, candidate);
        command.ExecuteNonQuery();
    }

    private static void Add(SqliteCommand command, GameLaunchCandidateRecord candidate)
    {
        command.Parameters.AddWithValue("$candidate_id", candidate.CandidateId);
        command.Parameters.AddWithValue("$game_id", candidate.GameId);
        command.Parameters.AddWithValue("$relative_path", candidate.RelativePath);
        command.Parameters.AddWithValue("$candidate_type", DbConvert.Enum(candidate.CandidateType));
        command.Parameters.AddWithValue("$candidate_role", DbConvert.Enum(candidate.CandidateRole));
        command.Parameters.AddWithValue("$candidate_source", DbConvert.Enum(candidate.CandidateSource));
        command.Parameters.AddWithValue("$score", candidate.Score);
        command.Parameters.AddWithValue("$confidence", candidate.Confidence);
        command.Parameters.AddWithValue("$is_primary", candidate.IsPrimary ? 1 : 0);
        command.Parameters.AddWithValue("$fallback_priority", (object?)candidate.FallbackPriority ?? DBNull.Value);
        command.Parameters.AddWithValue("$is_ignored", candidate.IsIgnored ? 1 : 0);
        command.Parameters.AddWithValue("$user_confirmed", candidate.UserConfirmed ? 1 : 0);
        command.Parameters.AddWithValue("$file_size", candidate.FileSize);
        command.Parameters.AddWithValue("$last_write_utc", (object?)DbConvert.Utc(candidate.LastWriteUtc) ?? DBNull.Value);
        command.Parameters.AddWithValue("$metadata_fingerprint", candidate.MetadataFingerprint);
        command.Parameters.AddWithValue("$last_test_status", DbConvert.Enum(candidate.LastTestStatus));
        command.Parameters.AddWithValue("$last_test_utc", (object?)DbConvert.Utc(candidate.LastTestUtc) ?? DBNull.Value);
        command.Parameters.AddWithValue("$last_launch_session_id", (object?)candidate.LastLaunchSessionId ?? DBNull.Value);
        command.Parameters.AddWithValue("$metadata_json", candidate.MetadataJson);
        command.Parameters.AddWithValue("$reasons_json", candidate.ReasonsJson);
        command.Parameters.AddWithValue("$exclusion_reasons_json", candidate.ExclusionReasonsJson);
        command.Parameters.AddWithValue("$created_utc", DbConvert.Utc(candidate.CreatedUtc));
        command.Parameters.AddWithValue("$updated_utc", DbConvert.Utc(candidate.UpdatedUtc));
    }

    private static GameLaunchCandidateRecord Read(SqliteDataReader reader) => new()
    {
        CandidateId = reader.String("candidate_id"),
        GameId = reader.String("game_id"),
        RelativePath = reader.String("relative_path"),
        CandidateType = DbConvert.Enum<LaunchCandidateType>(reader.String("candidate_type")),
        CandidateRole = DbConvert.Enum<LaunchCandidateRole>(reader.String("candidate_role")),
        CandidateSource = DbConvert.Enum<LaunchCandidateSource>(reader.String("candidate_source")),
        Score = (int)reader.Int64("score"),
        Confidence = (int)reader.Int64("confidence"),
        IsPrimary = reader.Int64("is_primary") == 1,
        FallbackPriority = reader.NullableInt64("fallback_priority") is { } priority ? (int)priority : null,
        IsIgnored = reader.Int64("is_ignored") == 1,
        UserConfirmed = reader.Int64("user_confirmed") == 1,
        FileSize = reader.Int64("file_size"),
        LastWriteUtc = DbConvert.DateOrNull(reader.NullableString("last_write_utc")),
        MetadataFingerprint = reader.String("metadata_fingerprint"),
        LastTestStatus = DbConvert.Enum<LaunchCandidateTestStatus>(reader.String("last_test_status")),
        LastTestUtc = DbConvert.DateOrNull(reader.NullableString("last_test_utc")),
        LastLaunchSessionId = reader.NullableString("last_launch_session_id"),
        MetadataJson = reader.String("metadata_json"),
        ReasonsJson = reader.String("reasons_json"),
        ExclusionReasonsJson = reader.String("exclusion_reasons_json"),
        CreatedUtc = DbConvert.Date(reader.String("created_utc")),
        UpdatedUtc = DbConvert.Date(reader.String("updated_utc"))
    };
}
