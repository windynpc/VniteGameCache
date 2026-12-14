using VniteGameCache.Persistence;

namespace VniteGameCache.Caching;

public sealed partial class CacheManagementService(
    SqliteConnectionFactory factory,
    CacheService cacheService,
    bool protectConfigFiles = false,
    Func<string, long>? availableFreeSpaceProvider = null,
    Action<string>? deleteDirectory = null,
    TranslationAssets? translationAssets = null,
    string? pinRetentionPath = null,
    Func<DateTimeOffset>? clock = null)
{
    private readonly Func<string, long> availableFreeSpaceProvider = availableFreeSpaceProvider ?? ReadAvailableFreeSpace;
    private readonly Action<string> deleteDirectory = deleteDirectory ?? (path => Directory.Delete(path, recursive: true));
    private readonly string? _pinRetentionPath = pinRetentionPath;
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    private static readonly string[] SaveDataPathHints = SaveRadar.Common;

    private static readonly string[] ConfigDataPathHints =
    [
        "config",
        "screenshots",
        "screenshot",
        "mods",
        "mod",
        "MTool",
        "MToolScripts",
        "MToolData",
        "MCenter",
        "scripts"
    ];

    public async Task<CacheResult> QuickRefreshAsync(string gameId, CancellationToken cancellationToken = default)
    {
        using var lease = VniteGameCache.Contracts.RuntimeGameLock.TryAcquire(gameId);
        if (lease == null || new ArchiveSourceRepository(factory).GetByGameId(gameId) is not null)
            return new CacheResult(CacheResultStatus.VerificationFailed, gameId, false,
                lease == null ? "game_running" : "archive_refresh_requires_review", "Cache unavailable for refresh.",
                null, null, null, null);
        return await cacheService.PrepareCacheAsync(new CacheRequest(Guid.NewGuid(), gameId, ForceRefresh: true), cancellationToken);
    }

    public async Task<CacheClearResult> CleanRebuildAsync(string gameId, CancellationToken cancellationToken = default)
    {
        if (new ArchiveSourceRepository(factory).GetByGameId(gameId) is not null)
            return new CacheClearResult("archive_rebuild_requires_review", gameId, false, false, [], null);
        using var lease = VniteGameCache.Contracts.RuntimeGameLock.TryAcquire(gameId);
        if (lease == null) return new CacheClearResult("cache_in_use", gameId, false, false, [], null);
        var clear = ClearLocked(new CacheClearRequest(gameId, Force: false, Reason: "clean_rebuild"));
        if (!clear.Cleared)
        {
            return clear;
        }

        var refreshed = await cacheService.PrepareCacheAsync(
            new CacheRequest(Guid.NewGuid(), gameId, ForceRefresh: true, RestoreQuarantine: false), cancellationToken);
        return refreshed.Status is CacheResultStatus.Success or CacheResultStatus.CacheAlreadyReady
            ? clear with { TranslationNotice = refreshed.TranslationNotice }
            : clear with { Status = $"rebuild_failed:{refreshed.ErrorCode ?? refreshed.Status.ToString()}" };
    }

    public CacheClearResult ClearCache(CacheClearRequest request)
    {
        using var lease = VniteGameCache.Contracts.RuntimeGameLock.TryAcquire(request.GameId);
        return lease == null ? new CacheClearResult("cache_in_use", request.GameId, false, false, [], null)
            : ClearLocked(request);
    }

    private CacheClearResult ClearLocked(CacheClearRequest request)
    {
        var game = new GameRepository(factory).GetById(request.GameId);
        if (game is null)
        {
            return new CacheClearResult("game_not_found", request.GameId, false, false, [], null);
        }

        if (game.CacheStatus is CacheStatus.Copying or CacheStatus.Checking or CacheStatus.Verifying ||
            game.CacheStatus == CacheStatus.Running)
        {
            return new CacheClearResult("cache_in_use", game.GameId, false, false, [], null);
        }


        SaveRadar.EnsureLocalUnlinked(game.CacheRoot);
        var detected = DetectUserData(game.CacheRoot, protectConfigFiles).ToList();
        if (new ArchiveSourceRepository(factory).GetByGameId(game.GameId) is not null &&
            IsSubPathOf(game.WorkingDirectory, game.CacheRoot))
        {
            detected.AddRange(DetectUserData(game.WorkingDirectory, protectConfigFiles));
        }
        var hasPossibleSaveData = ContainsPossibleSaveFile(game.CacheRoot) || game.ContainsPossibleSaveData || game.PendingManualSaveBackup || detected.Count > 0 ||
                                  new SaveProfileRepository(factory).ListByGame(game.GameId).Any(profile => profile.IsEnabled);
        if (hasPossibleSaveData && !request.BackupSaves && !request.KeepUserData && !request.Force)
        {
            return new CacheClearResult("blocked_possible_save_data", game.GameId, false, true, detected, null);
        }

        if (!Directory.Exists(game.CacheRoot))
        {
            return new CacheClearResult("cache_missing", game.GameId, false, hasPossibleSaveData, detected, null);
        }

        EnsureSafeManagedDirectoryTarget(game.CacheRoot, "cache_root");
        try
        {
            new CacheStore(factory, translationAssets).ProtectTranslations(game);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException)
        {
            return new CacheClearResult("translation_protection_failed", game.GameId, false, hasPossibleSaveData,
                [.. detected, error.Message], null);
        }
        if (Directory.Exists(game.CacheRoot + ".vgc-archive-previous"))
            return new CacheClearResult("archive_replacement_requires_review", game.GameId, false, false, detected, null);
        var report = new LocalCacheDiff(factory).Scan(game);
        if (report.HasPatches && report.SourceFingerprint != null && !report.SkippedLinks)
            new LocalPatchVault(factory).BackupLocked(game);
        var stats = DirectoryStats(game.CacheRoot);
        var quarantineRoot = Path.Combine(Path.GetDirectoryName(game.CacheRoot) ?? game.CacheRoot, "Quarantine");
        SaveRadar.EnsureLocalUnlinked(quarantineRoot);
        Directory.CreateDirectory(quarantineRoot);
        // Clear resets games.cache_revision. Keep the quarantined copy's revision with its managed path.
        var quarantinePath = LocalCacheDiff.Under(quarantineRoot,
            $"{Guid.NewGuid():N}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-rev{game.CacheRevision}");
        Directory.Move(game.CacheRoot, quarantinePath);

        var entry = new QuarantineEntryRecord
        {
            QuarantineId = $"quarantine-{Guid.NewGuid():N}",
            GameId = game.GameId,
            OriginalCacheRoot = game.CacheRoot,
            QuarantinePath = quarantinePath,
            Reason = report.HasPatches ? "protected_local_patch" : request.Reason,
            SizeBytes = stats.TotalBytes,
            FileCount = stats.FileCount,
            ContainsPossibleSaveData = hasPossibleSaveData
        };
        new QuarantineRepository(factory).Create(entry);
        new GameRepository(factory).UpdateCacheState(
            game.GameId,
            CacheStatus.NotCached,
            cacheRevision: 0,
            cacheSizeBytes: 0,
            lastCacheRefreshUtc: null,
            lastPlayedUtc: null,
            containsPossibleSaveData: hasPossibleSaveData,
            pendingManualSaveBackup: null,
            updatedUtc: DateTimeOffset.UtcNow);
        return new CacheClearResult("cleared_to_quarantine", game.GameId, true, hasPossibleSaveData, detected, entry);
    }

    public QuarantineRestoreResult RestoreQuarantine(string quarantineId)
    {
        var repository = new QuarantineRepository(factory);
        var entry = repository.GetById(quarantineId) ?? throw new CacheException(CacheResultStatus.InvalidCachePath, "quarantine_not_found", $"Quarantine entry not found: {quarantineId}");
        using var restoreLock = VniteGameCache.Contracts.RuntimeGameLock.TryAcquire(entry.GameId)
            ?? throw new IOException("Game is in use");
        if (!Directory.Exists(entry.QuarantinePath))
        {
            throw new CacheException(CacheResultStatus.InvalidCachePath, "quarantine_path_missing", $"Quarantine path missing: {entry.QuarantinePath}");
        }

        if (Directory.Exists(entry.OriginalCacheRoot) && Directory.EnumerateFileSystemEntries(entry.OriginalCacheRoot).Any())
        {
            throw new CacheException(CacheResultStatus.InvalidCachePath, "cache_target_not_empty", $"Cache target is not empty: {entry.OriginalCacheRoot}");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(entry.OriginalCacheRoot) ?? ".");
        if (Directory.Exists(entry.OriginalCacheRoot))
        {
            Directory.Delete(entry.OriginalCacheRoot);
        }

        Directory.Move(entry.QuarantinePath, entry.OriginalCacheRoot);
        repository.MarkRestored(entry.QuarantineId, DateTimeOffset.UtcNow);
        var gameRepository = new GameRepository(factory);
        var game = gameRepository.GetById(entry.GameId);
        if (game is not null)
        {
            gameRepository.UpdateCacheState(
                game.GameId,
                CacheStatus.Incomplete,
                cacheRevision: null,
                cacheSizeBytes: entry.SizeBytes,
                lastCacheRefreshUtc: null,
                lastPlayedUtc: null,
                containsPossibleSaveData: entry.ContainsPossibleSaveData,
                pendingManualSaveBackup: null,
                updatedUtc: DateTimeOffset.UtcNow);
        }

        return new QuarantineRestoreResult("restored", entry.QuarantineId, entry.OriginalCacheRoot);
    }
}
