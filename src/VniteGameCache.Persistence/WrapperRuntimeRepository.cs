using Microsoft.Data.Sqlite;

namespace VniteGameCache.Persistence;

public sealed record WrapperRuntimeSession(string GameId, string SessionId, int WrapperPid, DateTimeOffset WrapperStartedUtc);

public sealed class WrapperRuntimeRepository(SqliteConnectionFactory factory)
{
    public bool Start(WrapperRuntimeSession session)
    {
        using var connection = factory.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE games SET cache_status = 'Running', last_played_utc = $now, updated_utc = $now
            WHERE game_id = $game;
            """;
        AddIdentity(command, session);
        if (command.ExecuteNonQuery() == 0) return false;

        command.CommandText = """
            UPDATE launch_sessions SET completed_utc = $now
            WHERE game_id = $game AND trace_id = 'wrapper-runtime' AND completed_utc IS NULL;
            INSERT INTO launch_sessions(launch_session_id, trace_id, game_id, started_utc, process_id)
            VALUES($session, 'wrapper-runtime', $game, $started, $pid);
            """;
        command.Parameters.AddWithValue("$started", DbConvert.Utc(session.WrapperStartedUtc));
        command.Parameters.AddWithValue("$pid", session.WrapperPid);
        command.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }

    public IReadOnlyList<WrapperRuntimeSession> ListRunning(string? gameId)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.game_id, s.launch_session_id, s.process_id, s.started_utc
            FROM launch_sessions s JOIN games g ON g.game_id = s.game_id
            WHERE s.trace_id = 'wrapper-runtime' AND s.completed_utc IS NULL
            AND g.cache_status = 'Running' AND ($game IS NULL OR s.game_id = $game);
            """;
        command.Parameters.AddWithValue("$game", (object?)gameId ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var sessions = new List<WrapperRuntimeSession>();
        while (reader.Read())
        {
            sessions.Add(new WrapperRuntimeSession(reader.GetString(0), reader.GetString(1),
                reader.GetInt32(2), DateTimeOffset.Parse(reader.GetString(3), System.Globalization.CultureInfo.InvariantCulture)));
        }
        return sessions;
    }

    public bool Complete(WrapperRuntimeSession session)
    {
        using var connection = factory.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE games SET cache_status = 'Ready', updated_utc = $now
            WHERE game_id = $game AND cache_status = 'Running' AND EXISTS (
                SELECT 1 FROM launch_sessions
                WHERE launch_session_id = $session AND game_id = $game
                AND trace_id = 'wrapper-runtime' AND completed_utc IS NULL
            );
            """;
        AddIdentity(command, session);
        if (command.ExecuteNonQuery() == 0) return false;
        command.CommandText = "UPDATE launch_sessions SET completed_utc = $now WHERE launch_session_id = $session;";
        command.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }

    private static void AddIdentity(SqliteCommand command, WrapperRuntimeSession session)
    {
        command.Parameters.AddWithValue("$game", session.GameId);
        command.Parameters.AddWithValue("$session", session.SessionId);
        command.Parameters.AddWithValue("$now", DbConvert.Utc(DateTimeOffset.UtcNow));
    }
}
