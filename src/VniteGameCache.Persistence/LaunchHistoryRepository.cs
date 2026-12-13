using System.Text.Json;
using VniteGameCache.Contracts;

namespace VniteGameCache.Persistence;

public sealed record LaunchRecipe(string RelativePath, long Length, long WriteTicks, DateTimeOffset? CacheRefreshUtc, string ConfiguredEntry);
public sealed record LaunchReceipt(string Line, string? Diagnostic, LaunchRecipe? Recipe, SessionExitStatus ExitStatus = SessionExitStatus.Unknown);

public sealed class LaunchHistoryRepository(SqliteConnectionFactory factory)
{
    internal const string WaitingForExit = " → 等待退出";

    public (string Mode, LaunchRecipe Recipe)? LastSuccess(string gameId, string? mode = null)
    {
        var result = Read(gameId, mode, recipeOnly: true);
        return result.HasValue && result.Value.Receipt.Recipe is { } recipe
            ? (result.Value.Mode, recipe) : null;
    }

    public LaunchReceipt? Latest(string gameId) => Read(gameId, null, recipeOnly: false)?.Receipt;

    private (string Mode, LaunchReceipt Receipt)? Read(string gameId, string? mode, bool recipeOnly)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT effective_launch_mode, json_extract(agent_result_json, '$.launchReceipt'),
                exit_code IS NULL AND completed_utc IS NOT NULL
            FROM launch_sessions
            WHERE game_id = $game AND json_valid(agent_result_json)
              AND json_type(agent_result_json, '$.launchReceipt') = 'object'
              AND ($mode IS NULL OR effective_launch_mode = $mode)
              AND ($recipe = 0 OR json_type(agent_result_json, '$.launchReceipt.Recipe') = 'object')
            ORDER BY started_utc DESC, rowid DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$game", gameId);
        command.Parameters.AddWithValue("$mode", (object?)mode ?? DBNull.Value);
        command.Parameters.AddWithValue("$recipe", recipeOnly ? 1 : 0);
        using var reader = command.ExecuteReader();
        if (!reader.Read() || JsonSerializer.Deserialize<LaunchReceipt>(reader.GetString(1)) is not { } receipt)
            return null;
        var modeValue = reader.GetString(0);
        var completedWithoutExit = reader.GetBoolean(2);
        var wasWaiting = receipt.ExitStatus == SessionExitStatus.Running ||
            (receipt.ExitStatus == SessionExitStatus.Unknown && receipt.Line.Contains(WaitingForExit, StringComparison.Ordinal));
        if (completedWithoutExit && wasWaiting)
        {
            receipt = receipt with
            {
                Line = receipt.Line.Replace(WaitingForExit, " → 会话已结束", StringComparison.Ordinal),
                Diagnostic = receipt.Diagnostic ?? "Wrapper 未记录正常退出结果",
                ExitStatus = SessionExitStatus.Unknown
            };
        }
        return (modeValue, receipt);
    }

    public void Record(string gameId, Guid requestId, DateTimeOffset started, string? mode, int? exitCode,
        string? errorCode, LaunchReceipt receipt)
    {
        using var connection = factory.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO launch_sessions(launch_session_id, trace_id, game_id, started_utc, completed_utc,
                effective_launch_mode, executable_path, exit_code, failure_stage, failure_message, agent_result_json)
            SELECT $request, 'wrapper-receipt', game_id, $started, CASE WHEN $exit IS NOT NULL THEN $now END, $mode, $entry, $exit, $error, $diagnostic,
                json_object('launchReceipt', json($receipt))
            FROM games WHERE game_id = $game
            ON CONFLICT(launch_session_id) DO UPDATE SET
                effective_launch_mode = excluded.effective_launch_mode, executable_path = excluded.executable_path,
                completed_utc = CASE WHEN launch_sessions.trace_id = 'wrapper-receipt'
                    THEN excluded.completed_utc ELSE launch_sessions.completed_utc END,
                exit_code = excluded.exit_code, failure_stage = excluded.failure_stage, failure_message = excluded.failure_message,
                agent_result_json = json_set(launch_sessions.agent_result_json, '$.launchReceipt', json($receipt))
            WHERE launch_sessions.game_id = excluded.game_id;
            """;
        command.Parameters.AddWithValue("$game", gameId);
        command.Parameters.AddWithValue("$request", requestId.ToString());
        command.Parameters.AddWithValue("$started", started.ToUniversalTime().ToString("O"));
        var now = DateTimeOffset.UtcNow.ToString("O");
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$mode", mode ?? "");
        command.Parameters.AddWithValue("$entry", receipt.Recipe?.RelativePath ?? "");
        command.Parameters.AddWithValue("$exit", (object?)exitCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$error", errorCode ?? "");
        command.Parameters.AddWithValue("$diagnostic", receipt.Diagnostic ?? "");
        command.Parameters.AddWithValue("$receipt", JsonSerializer.Serialize(receipt));
        var written = command.ExecuteNonQuery();
        if (written > 0 && receipt.Recipe is { } recipe)
        {
            command.CommandText = """
                UPDATE game_launch_candidates
                SET last_launch_session_id = $request, last_test_status = 'TestSucceeded', last_test_utc = $now
                WHERE game_id = $game AND candidate_type = 'Executable' AND is_ignored = 0
                  AND last_test_status <> 'HardBlocked' AND relative_path = $entry COLLATE NOCASE;
                """;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}
