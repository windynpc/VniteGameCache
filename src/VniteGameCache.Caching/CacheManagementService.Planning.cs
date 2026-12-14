using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.Caching;

public sealed partial class CacheManagementService
{
    public CacheCleanupPlan PlanCleanup(CacheCleanupOptions options)
    {
        var pressure = CalculatePressure(options);
        var (candidates, previous, locked) = BuildCleanupCandidates(pressure.RequiredReleaseBytes);
        return pressure with
        {
            Candidates = candidates,
            PreviousOrder = previous,
            NewOrder = candidates.Select(candidate => candidate.GameId).ToArray(),
            Locked = locked
        };
    }

    private CacheCleanupPlan CalculatePressure(CacheCleanupOptions options)
    {
        var usage = CalculateUsageStats();
        var cacheRoot = FindPrimaryCacheRoot() ?? AppContext.BaseDirectory;
        var availableFreeSpace = availableFreeSpaceProvider(cacheRoot);
        var capacityLimit = options.MaxTotalCacheBytes is null ? 0 : Math.Max(0, options.MaxTotalCacheBytes.Value);
        var minimumFreeSpace = options.MinimumFreeSpaceBytes is null ? 0 : Math.Max(0, options.MinimumFreeSpaceBytes.Value);
        var requiredByCacheLimit = capacityLimit == 0 ? 0 : Math.Max(0, usage.TotalManagedBytes - capacityLimit);
        var requiredByFreeSpace = minimumFreeSpace == 0 ? 0 : Math.Max(0, minimumFreeSpace - availableFreeSpace);
        var requiredRelease = Math.Max(requiredByCacheLimit, requiredByFreeSpace);
        return new CacheCleanupPlan(usage, availableFreeSpace, requiredByCacheLimit, requiredByFreeSpace, requiredRelease, []);
    }

    public IReadOnlyList<CacheCleanupCandidate> SuggestCleanup(CacheCleanupOptions options) => PlanCleanup(options).Candidates;

    private (IReadOnlyList<CacheCleanupCandidate> Candidates, IReadOnlyList<string> PreviousOrder,
        IReadOnlyList<LockedCache> Locked) BuildCleanupCandidates(long requiredReleaseBytes)
    {
        var repository = new GameRepository(factory);
        var entries = new FileEntryRepository(factory);
        var store = new CacheStore(factory, translationAssets);
        var archives = new ArchiveSourceRepository(factory);
        var now = _clock();
        var pinsReadable = true;
        try { PinRetentionStore.PruneExpired(now, _pinRetentionPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { pinsReadable = false; }
        var eligible = new List<CacheCleanupCandidate>();
        var locked = new List<LockedCache>();
        foreach (var game in repository.List().Where(game => game.CacheStatus is CacheStatus.Ready or CacheStatus.Running
            or CacheStatus.Copying or CacheStatus.Checking or CacheStatus.Verifying or CacheStatus.PendingSaveSync or CacheStatus.Conflict))
        {
            var block = !pinsReadable ? "pin_retention_unreadable" : ValidateLruCandidate(game, repository, checkIndex: false);
            var files = block is null ? entries.ListByGame(game.GameId) : [];
            var archive = archives.GetByGameId(game.GameId);
            if (block is null && files.Count == 0 && archive is null) block = "missing_file_index";
            var hasUserData = false;
            if (block is null)
            {
                try
                {
                    store.InspectTranslationProtection(game, files);
                    hasUserData = DetectProtectedUserData(game).Count > 0;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException)
                { block = $"translation_protection_blocked:{error.Message}"; }
            }
            if (block is not null)
            {
                locked.Add(new LockedCache(game.GameId, game.DisplayName, block));
                continue;
            }

            var activity = new[] { game.LastPlayedUtc, game.LastCacheRefreshUtc }.Max();
            var age = activity is { } last ? now - last : TimeSpan.MaxValue;
            var temperature = age <= TimeSpan.FromDays(7) ? CacheTemperature.Hot :
                age <= TimeSpan.FromDays(30) ? CacheTemperature.Warm : CacheTemperature.Cold;
            var stats = DirectoryStats(game.CacheRoot);
            var sourceBytes = archive?.ExpandedBytes ?? files.Sum(file => (double)Math.Max(0, file.SizeBytes));
            var fileCount = archive?.FileCount ?? files.Count;
            var estimate = (long)Math.Max(1000, Math.Ceiling(1000 * (sourceBytes / (80 * 1024 * 1024) + fileCount / 400d)));
            var measured = CacheVerifier.ReadFullPrepareDuration(game);
            eligible.Add(new CacheCleanupCandidate(game.GameId, game.DisplayName, game.CacheRoot, game.CacheSizeBytes,
                game.LastPlayedUtc, requiredReleaseBytes > 0 ? "cleanup_required" : "manual_cleanup_review",
                Math.Max(0, stats.TotalBytes), hasUserData)
            {
                Temperature = temperature,
                RebuildCostMilliseconds = measured ?? estimate,
                RebuildCostBasis = measured.HasValue ? RebuildCostBasis.Measured : RebuildCostBasis.Estimated,
                IndexedFileCount = fileCount
            });
        }

        var old = eligible.OrderBy(candidate => candidate.LastPlayedUtc ?? DateTimeOffset.MinValue)
            .ThenByDescending(candidate => candidate.CacheSizeBytes)
            .ThenBy(candidate => candidate.HasUserDataRisk).ToArray();
        var ranked = old.Select((candidate, index) => candidate with { PreviousRank = index + 1 })
            .OrderBy(candidate => candidate.Temperature)
            .ThenBy(candidate => candidate.RebuildCostMilliseconds)
            .Select((candidate, index) => candidate with { NewRank = index + 1 }).ToArray();
        return (ranked, old.Select(candidate => candidate.GameId).ToArray(), locked);
    }

    private string? ValidateLruCandidate(GameRecord game, GameRepository repository, bool checkIndex = true)
    {
        if (game.IsPinned) return "pinned";
        try
        {
            if (PinRetentionStore.IsTemporarilyPinned(_pinRetentionPath, game.GameId, _clock())) return "pinned_temporary";
        }
        catch (IOException) { return "pin_retention_unreadable"; }
        if (game.PendingManualSaveBackup || game.ContainsPossibleSaveData ||
            game.CacheStatus is CacheStatus.PendingSaveSync or CacheStatus.Conflict ||
            new ConflictRepository(factory).GetUnresolvedByGame(game.GameId).Count > 0)
            return "save_protection_pending";
        if (game.CacheStatus != CacheStatus.Ready || IsGameActuallyRunning(game, repository, allowStateRepair: false)) return "cache_in_use";
        if (HasActiveTask(game.GameId)) return "active_task";
        if (!Directory.Exists(game.SourceRoot)) return "source_unavailable";
        if (!Directory.Exists(game.CacheRoot)) return "cache_missing";
        try
        {
            if (!IsSafeManagedDirectoryTarget(game.CacheRoot) || !CacheStaging.IsUnlinkedDirectory(game.CacheRoot)) return "unsafe_cache_path";
            if (CacheStaging.HasSiblingLease(game.CacheRoot)) return "active_stage_lease";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return "stage_lease_unknown"; }
        var archive = new ArchiveSourceRepository(factory).GetByGameId(game.GameId);
        if (archive is not null)
        {
            var file = new FileInfo(archive.ArchivePath);
            if (!file.Exists || file.Length != archive.ArchiveSizeBytes || file.LastWriteTimeUtc != archive.ArchiveLastWriteUtc.UtcDateTime)
                return "source_unavailable_or_changed";
            if (Directory.Exists(game.CacheRoot + ".vgc-archive-previous")) return "archive_replacement_requires_review";
        }
        if (checkIndex && archive is null && new FileEntryRepository(factory).ListByGame(game.GameId).Count == 0) return "missing_file_index";
        return null;
    }

    private bool CleanupTargetReached(CacheCleanupOptions options) => CalculatePressure(options).RequiredReleaseBytes <= 0;

    private CacheUsageStats CalculateUsageStats()
    {
        var activeCacheBytes = 0L;
        var inProgressBytes = 0L;
        var stagingBytes = 0L;
        var seenStagingRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var games = new GameRepository(factory).List();
        foreach (var game in games)
        {
            if (Directory.Exists(game.CacheRoot) && IsSafeManagedDirectoryTarget(game.CacheRoot))
            {
                var size = DirectoryStats(game.CacheRoot).TotalBytes;
                if (game.CacheStatus is CacheStatus.Copying or CacheStatus.Verifying or CacheStatus.Checking)
                {
                    inProgressBytes += size;
                }
                else
                {
                    activeCacheBytes += size;
                }
            }

            var parent = Path.GetDirectoryName(game.CacheRoot);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                seenStagingRoots.Add(Path.Combine(parent, "Staging"));
                seenStagingRoots.Add(Path.Combine(parent, ".staging"));
            }
        }

        foreach (var stagingRoot in seenStagingRoots.Where(Directory.Exists))
        {
            stagingBytes += DirectoryStats(stagingRoot).TotalBytes;
        }

        foreach (var stage in EnumerateManagedStages(games))
        {
            stagingBytes += DirectoryStats(stage).TotalBytes;
        }

        var quarantineBytes = new QuarantineRepository(factory).ListActive()
            .Where(entry => Directory.Exists(entry.QuarantinePath))
            .Where(entry => IsSafeManagedDirectoryTarget(entry.QuarantinePath))
            .Sum(entry => DirectoryStats(entry.QuarantinePath).TotalBytes);
        return new CacheUsageStats(activeCacheBytes, quarantineBytes, stagingBytes, inProgressBytes);
    }

    private bool HasActiveTask(string gameId) =>
        new TaskRepository(factory).ListByGame(gameId)
            .Any(task => task.State is TaskState.Checking or TaskState.Copying or TaskState.Verifying or TaskState.Cleaning
                or TaskState.Launching or TaskState.Running or TaskState.SyncingSaves);

    private static bool IsGameActuallyRunning(GameRecord game, GameRepository repository, bool allowStateRepair = false)
    {
        if (RuntimeGameLock.IsHeld(game.GameId))
        {
            return true;
        }

        if (game.CacheStatus != CacheStatus.Running)
        {
            return false;
        }

        if (allowStateRepair)
        {
            var repairedStatus = Directory.Exists(game.CacheRoot) ? CacheStatus.Ready : CacheStatus.NotCached;
            repository.UpdateCacheStatus(game.GameId, repairedStatus, DateTimeOffset.UtcNow);
        }
        return false;
    }

    private string? FindPrimaryCacheRoot() =>
        new GameRepository(factory).List()
            .Select(game => Directory.Exists(game.CacheRoot) ? game.CacheRoot : Path.GetDirectoryName(game.CacheRoot))
            .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path));

    private static long ReadAvailableFreeSpace(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.IsNullOrWhiteSpace(root) ? 0 : new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return 0;
        }
    }
}
