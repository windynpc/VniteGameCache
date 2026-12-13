using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.Indexing;
using VniteGameCache.Persistence;

namespace VniteGameCache.Agent;

internal static class SaveRadarWorker
{
    public static async Task RunAsync(string gameId, string databasePath)
    {
        var resultPath = TryResultPath(gameId);
        try
        {
            var factory = new SqliteConnectionFactory(new DatabaseOptions(databasePath, 1500, ReadOnly: true));
            var games = new GameRepository(factory);
            var game = games.GetById(gameId) ?? games.GetByVniteGameId(gameId);
            if (game is null || string.IsNullOrWhiteSpace(game.CacheRoot)) return;
            var internalId = game.GameId;
            resultPath = SaveRadar.ResultPath(internalId);
            var engines = EngineFingerprint.FromIndex(factory, game.GameId).Candidates.Select(candidate => candidate.Engine);
            var external = games.Bindings(game.GameId).FirstOrDefault(b => b.IsDefaultVnite && b.State == "Managed");
            var coverage = external is null ? null : SaveRadar.Read<NativeSaveCoverage>(SaveRadar.CoveragePath(external.ExternalId));
            var now = DateTimeOffset.UtcNow;
            var attributed = coverage is not null && coverage.CapturedUtc <= now &&
                now - coverage.CapturedUtc <= TimeSpan.FromSeconds(5) ? coverage.Paths ?? [] : [];
            var userRoots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow"),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Saved Games")
            };
            if (attributed.Length > 32) attributed = [];
            var roots = SaveRadar.Roots(game.CacheRoot, engines, attributed, userRoots).Take(12).ToArray();
            var baseline = new Dictionary<RadarRoot, IReadOnlyList<RadarFile>>();
            var skipped = false;
            foreach (var root in roots)
            {
                var files = SaveRadar.TryScan(root.Path, TimeSpan.FromMilliseconds(100), out _);
                if (files is null) skipped = true;
                else baseline[root] = files;
            }
            await Console.Out.WriteLineAsync("ready");
            await Console.Out.FlushAsync();

            // The wrapper sends a receipt only after its existing Ready update and a normal exit.
            var message = await Console.In.ReadLineAsync();
            if (message is null) return;
            var times = message.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (times.Length != 2 || !long.TryParse(times[0], out var startTicks) || !long.TryParse(times[1], out var endTicks))
                return;
            var started = new DateTimeOffset(startTicks, TimeSpan.Zero);
            var ended = new DateTimeOffset(endTicks, TimeSpan.Zero);
            if (ended < started || ended > DateTimeOffset.UtcNow) return;

            // A separate worker has a hard deadline even if a file operation stalls.
            using var watchdog = new Timer(_ => Environment.Exit(0), null, TimeSpan.FromSeconds(8), Timeout.InfiniteTimeSpan);
            var candidates = new List<RadarCandidate>();
            foreach (var (root, previous) in baseline)
            {
                var after = SaveRadar.TryScan(root.Path, TimeSpan.FromMilliseconds(140), out _);
                if (after is not null)
                    candidates.AddRange(SaveRadar.Changes(root, previous, after, started.UtcDateTime, ended.UtcDateTime));
                else skipped = true;
            }
            var diagnostic = skipped ? "部分路径无法安全读取或超出扫描上限" : null;
            string? snapshotStatus = null;
            try
            {
                var snapshotOutcome = await SnapshotAsync(internalId, game, factory, started, ended);
                diagnostic = snapshotOutcome.Diagnostic ?? diagnostic;
                snapshotStatus = snapshotOutcome.SnapshotStatus;
            }
            catch (Exception error) when (IsFileError(error) || error is PersistenceException or Microsoft.Data.Sqlite.SqliteException)
            {
                diagnostic = $"自动快照已跳过（{error.GetType().Name}）";
                snapshotStatus = $"skipped:{error.GetType().Name}";
            }
            SaveRadar.Write(resultPath, new RadarResult(DateTimeOffset.UtcNow,
                candidates.OrderByDescending(candidate => candidate.EngineMatch).ThenByDescending(candidate => candidate.ModifiedUtc)
                    .DistinctBy(candidate => candidate.Path, StringComparer.OrdinalIgnoreCase).Take(15).ToArray(),
                diagnostic,
                snapshotStatus));
        }
        catch (Exception error)
        {
            if (resultPath is not null)
            {
                try { SaveRadar.Write(resultPath, new RadarResult(DateTimeOffset.UtcNow, [], $"存档雷达跳过（{error.GetType().Name}）")); }
                catch (Exception) { }
            }
        }
    }

    private static string? TryResultPath(string gameId)
    {
        try { return SaveRadar.ResultPath(gameId); }
        catch (Exception) { return null; }
    }

    private static async Task<(string? Diagnostic, string? SnapshotStatus)> SnapshotAsync(string gameId, GameRecord game, SqliteConnectionFactory factory,
        DateTimeOffset started, DateTimeOffset ended)
    {
        var bindings = new GameRepository(factory).Bindings(game.GameId);
        var legacy = bindings.FirstOrDefault(b => b.IsDefaultVnite && b.State == "Managed")?.ExternalId;
        var options = SaveRadar.ReadCompatible<RadarProfileOptions>(SaveRadar.OptionsPath, gameId, legacy);
        if (options is null) return (null, null);
        var profile = new SaveProfileRepository(factory).ListByGame(game.GameId)
            .FirstOrDefault(item => item.SaveProfileId == options.ProfileId && item.IsEnabled);
        if (profile is null) return ("自动快照已跳过（配置未启用）", "skipped:配置未启用");

        var earliest = ended.AddSeconds(-2) > started ? ended.AddSeconds(-2) : started;
        var status = bindings.Count == 0 && string.IsNullOrWhiteSpace(game.VniteGameId) ? SaveCoverage.NotCovered : SaveCoverage.Unknown;
        if (bindings.Count > 0)
        {
            for (var i = 0; i < 12; i++)
            {
                // Until an adapter supplies a verified report, its coverage remains unknown.
                var reports = bindings.Select(b => b.IsDefaultVnite && b.State == "Managed"
                    ? SaveRadar.Read<NativeSaveCoverage>(SaveRadar.CoveragePath(b.ExternalId)) : null);
                status = SaveRadar.AggregateCoverage(profile.ResolvedPath, reports, earliest, DateTimeOffset.UtcNow);
                if (status != SaveCoverage.Unknown) break;
                await Task.Delay(150);
            }
        }
        if (status != SaveCoverage.NotCovered) return ("自动快照已跳过（前端覆盖重叠或未知）", "skipped:前端覆盖重叠或未知");
        // Use a separate lock and avoid entering the game's launch lock.
        using var mutex = new Mutex(true, RuntimeGameLock.NameFor(gameId) + ".SaveRadar", out var acquired);
        if (!acquired || new GameRepository(factory).GetById(game.GameId)?.CacheStatus != CacheStatus.Ready)
            return ("自动快照已跳过（游戏或快照仍在运行）", "skipped:游戏或快照仍在运行");
        var destination = SaveRadar.SnapshotRoot(profile.SaveProfileId);
        var created = SaveRadar.Snapshot(profile.ResolvedPath, destination, options.Keep, TimeSpan.FromSeconds(3),
            () => !RuntimeGameLock.IsHeld(gameId) && new GameRepository(factory).GetById(game.GameId)?.CacheStatus == CacheStatus.Ready);
        return (null, created ? "created" : "unchanged");
    }

    private static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException or
        System.Text.Json.JsonException or ArgumentException or NotSupportedException;
}
