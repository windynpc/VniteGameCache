using System.Diagnostics;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.Launching;

public static partial class WrapperRunner
{
    private static Task<IReadOnlyList<int>> MonitorGameAsync(
        Process process, LaunchRequest request, ResolvedLaunchPlan launchPlan, WrapperOptions options,
        string workingDirectory, DateTimeOffset processStarted, GameProcessJob? processJob,
        CancellationToken cancellationToken, Action onEvidence, Action pollStop)
    {
        var monitor = new ProcessMonitor();
        return monitor.WaitForExitTreeAsync(
            process,
            request.AdditionalProcessNames.Concat(new[] { Path.GetFileNameWithoutExtension(launchPlan.TrackedExecutablePath) }).ToArray(),
            ReadExpectedProcessRoot(request.GameId, options.DatabasePath) ?? workingDirectory,
            processStarted,
            TimeSpan.FromSeconds(20),
            TimeSpan.FromSeconds(2),
            cancellationToken,
            launchPlan.RestrictDescendantsToExpectedRoot,
            launchPlan.AdditionalTrackingRoots,
            processJob is { AssignedProcessCount: > 0 } ? processJob.HasActiveProcesses : null,
            launchPlan.Mode == VgcLaunchMode.MTool ? launchPlan.TrackedExecutablePath : null,
            onEvidence, pollStop);
    }

    private static string? ReadExpectedProcessRoot(string gameId, string? databasePath)
    {
        try
        {
            var resolvedPath = string.IsNullOrWhiteSpace(databasePath)
                ? VgcSettingsStore.ResolveDatabasePath()
                : databasePath;
            if (!File.Exists(resolvedPath)) return null;
            var factory = new SqliteConnectionFactory(new DatabaseOptions(resolvedPath, BusyTimeoutMilliseconds: 1500, ReadOnly: true));
            var repository = new GameRepository(factory);
            var game = repository.GetById(gameId) ?? repository.GetByVniteGameId(gameId);
            return string.IsNullOrWhiteSpace(game?.CacheRoot) ? null : Path.GetFullPath(game.CacheRoot);
        }
        catch
        {
            return null;
        }
    }
}
