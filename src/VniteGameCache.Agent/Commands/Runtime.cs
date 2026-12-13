using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.Agent;

public static partial class AgentProgram
{
    private static async Task<int> RuntimeStateCliAsync(string[] args)
    {
        var gameId = RequireOption(args, "--game-id");
        var stateText = RequireOption(args, "--state");
        if (!Enum.TryParse<CacheStatus>(stateText, ignoreCase: false, out var status) ||
            status is not (CacheStatus.Running or CacheStatus.Ready))
        {
            await Console.Error.WriteLineAsync($"Invalid --state: {stateText}");
            return 10;
        }

        var factory = OpenFactory(args);
        var repository = new GameRepository(factory);
        var game = repository.GetById(gameId);
        if (game is null)
        {
            await WriteJsonAsync(new { status = "game_not_found", game_id = gameId });
            return 10;
        }

        if (ReadOption(args, "--session-id") is { } sessionId)
        {
            if (!Guid.TryParse(sessionId, out _) ||
                !int.TryParse(ReadOption(args, "--wrapper-pid"), out var wrapperPid) || wrapperPid <= 0 ||
                !long.TryParse(ReadOption(args, "--wrapper-started-ticks"), out var startedTicks) ||
                startedTicks <= 0 || startedTicks > DateTimeOffset.MaxValue.Ticks)
            {
                await Console.Error.WriteLineAsync("Invalid Wrapper session identity.");
                return 10;
            }

            var sessions = new WrapperRuntimeRepository(factory);
            var session = new WrapperRuntimeSession(gameId, sessionId, wrapperPid, new DateTimeOffset(startedTicks, TimeSpan.Zero));
            var updated = status == CacheStatus.Running ? sessions.Start(session) : sessions.Complete(session);
            await WriteJsonAsync(new { status = updated ? "updated" : "noop", game_id = gameId });
            return 0;
        }


        var now = DateTimeOffset.UtcNow;
        repository.UpdateRuntimeState(game.GameId, status, status == CacheStatus.Running ? now : null, now);
        await WriteJsonAsync(new
        {
            status = "updated",
            game_id = game.GameId,
            cache_status = status.ToString(),
            process_id = ReadOption(args, "--process-id")
        });
        return 0;
    }

    private static async Task<int> RuntimeRecoveryCliAsync(string[] args)
    {
        var gameId = ReadOption(args, "--game-id");
        var databasePath = ResolveDatabasePath(args);
        if (args[0] == "runtime-sessions")
        {
            if (!File.Exists(databasePath))
            {
                await WriteJsonAsync(Array.Empty<object>());
                return 0;
            }
            var readOnlySessions = new WrapperRuntimeRepository(OpenReadOnlyFactory(databasePath));
            await WriteJsonAsync(readOnlySessions.ListRunning(gameId).Select(session => new
            {
                game_id = session.GameId, session_id = session.SessionId
            }));
            return 0;
        }

        var sessions = new WrapperRuntimeRepository(new SqliteConnectionFactory(new DatabaseOptions(databasePath)));

        gameId = RequireOption(args, "--game-id");
        var sessionId = RequireOption(args, "--session-id");
        var current = sessions.ListRunning(gameId).SingleOrDefault(session => session.SessionId == sessionId);
        var recovered = current is not null && WrapperRuntimeRecovery.TryRecover(sessions, current, WrapperRuntimeRecovery.Probe);
        await WriteJsonAsync(new { status = recovered ? "recovered" : "noop", game_id = gameId });
        return 0;
    }
}
