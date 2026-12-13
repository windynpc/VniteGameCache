using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.LibraryImport;
using VniteGameCache.Persistence;

namespace VniteGameCache.Agent;

public static partial class AgentProgram
{
    private static async Task<int> MToolValidateCliAsync(string[] args)
    {
        var path = ReadOption(args, "--mtool-path");
        var result = await new MToolValidator().ValidateAsync(path);
        await WriteJsonAsync(result);
        return result.Status == MToolCompatibilityStatus.ExecutableMissing ? 20 : 0;
    }

    private static async Task<int> CacheLruSuggestCliAsync(string[] args)
    {
        var factory = OpenReadOnlyFactory(ReadOption(args, "--db-path") ?? VgcSettingsStore.ResolveDatabasePath());
        var maxBytes = long.TryParse(ReadOption(args, "--max-total-cache-bytes"), out var parsedMax) ? parsedMax : (long?)null;
        var minFree = long.TryParse(ReadOption(args, "--minimum-free-space-bytes"), out var parsedFree) ? parsedFree : (long?)null;
        var service = CreateCacheManagementService(factory, ReadMinimumFreeSpace(args));
        var result = service.PlanCleanup(new CacheCleanupOptions(maxBytes, minFree));
        await WriteJsonAsync(new { auto_apply = false, candidates = result.Candidates, result });
        return 0;
    }

    private static async Task<int> CacheLruApplyCliAsync(string[] args)
    {
        var factory = OpenFactory(args);
        var maxBytes = long.TryParse(ReadOption(args, "--max-total-cache-bytes"), out var parsedMax) ? parsedMax : (long?)null;
        var minFree = long.TryParse(ReadOption(args, "--minimum-free-space-bytes"), out var parsedFree) ? parsedFree : (long?)null;
        var maxItems = int.TryParse(ReadOption(args, "--max-items"), out var parsedMaxItems) ? parsedMaxItems : int.MaxValue;
        var service = CreateCacheManagementService(factory, ReadMinimumFreeSpace(args));
        var expired = service.PlanCleanup(new CacheCleanupOptions(maxBytes, minFree)).RequiredReleaseBytes > 0
            ? service.CleanupExpiredQuarantine(ReadQuarantineRetentionDays(args)) : null;
        var result = service.ApplyLruCleanup(new CacheCleanupOptions(maxBytes, minFree, AutoApply: true), maxItems);
        await WriteJsonAsync(new { expired_quarantine = expired, result });
        return result.Status is "cleaned" or "partial" or "not_needed" ? 0 : 20;
    }

    private static async Task<int> CacheQuickRefreshCliAsync(string[] args)
    {
        var gameId = RequireOption(args, "--game-id");
        var factory = OpenFactory(args);
        var result = await CreateCacheManagementService(factory, ReadMinimumFreeSpace(args)).QuickRefreshAsync(gameId);
        await WriteJsonAsync(result);
        return result.Status is CacheResultStatus.Success or CacheResultStatus.CacheAlreadyReady ? 0 : 20;
    }

    private static async Task<int> CacheCleanRebuildCliAsync(string[] args)
    {
        var gameId = RequireOption(args, "--game-id");
        var factory = OpenFactory(args);
        var games = new GameRepository(factory);
        if (new ArchiveSourceRepository(factory).GetByGameId(gameId) is { } source && games.GetById(gameId) is { } game)
        {
            using var gameLock = RuntimeGameLock.TryAcquire(gameId);
            if (gameLock is null || game.PendingManualSaveBackup || game.ContainsPossibleSaveData ||
                game.CacheStatus is CacheStatus.Running or CacheStatus.Checking or CacheStatus.Copying or
                    CacheStatus.Verifying or CacheStatus.Conflict or CacheStatus.PendingSaveSync)
            {
                await WriteJsonAsync(new CacheClearResult("archive_rebuild_requires_review", gameId, false, false, [], null));
                return 20;
            }

            var rebuilt = await ArchiveCachePreparer.PrepareAsync(game, source, ReadMinimumFreeSpace(args), rebuild: true);
            var success = rebuilt.Status == CacheResultStatus.Success;
            if (success)
            {
                var now = DateTimeOffset.UtcNow;
                games.UpdateCacheState(
                    game.GameId,
                    CacheStatus.Ready,
                    cacheRevision: game.SourceRevision,
                    cacheSizeBytes: source.ExpandedBytes,
                    lastCacheRefreshUtc: now,
                    lastPlayedUtc: null,
                    containsPossibleSaveData: null,
                    pendingManualSaveBackup: null,
                    updatedUtc: now);
            }
            await WriteJsonAsync(new CacheClearResult(success ? "rebuilt" : $"rebuild_failed:{rebuilt.ErrorCode}",
                gameId, success, false, rebuilt.ErrorMessage is { } reason ? [reason] : [], null)
                { TranslationNotice = rebuilt.TranslationNotice });
            return success ? 0 : 20;
        }
        var result = await CreateCacheManagementService(factory, ReadMinimumFreeSpace(args)).CleanRebuildAsync(gameId);
        await WriteJsonAsync(result);
        return result.Cleared ? 0 : 20;
    }

    private static async Task<int> CacheClearCliAsync(string[] args)
    {
        var gameId = RequireOption(args, "--game-id");
        var factory = OpenFactory(args);
        var result = CreateCacheManagementService(factory, ReadMinimumFreeSpace(args)).ClearCache(new CacheClearRequest(
            gameId,
            args.Any(arg => arg.Equals("--backup-saves", StringComparison.OrdinalIgnoreCase)),
            args.Any(arg => arg.Equals("--keep-user-data", StringComparison.OrdinalIgnoreCase)),
            args.Any(arg => arg.Equals("--force", StringComparison.OrdinalIgnoreCase)),
            ReadOption(args, "--reason") ?? "manual_clear"));
        await WriteJsonAsync(result);
        return result.Cleared || result.Status == "cache_missing" ? 0 : 20;
    }

    private static async Task<int> QuarantineRestoreCliAsync(string[] args)
    {
        var quarantineId = RequireOption(args, "--quarantine-id");
        var factory = OpenFactory(args);
        var result = CreateCacheManagementService(factory, ReadMinimumFreeSpace(args)).RestoreQuarantine(quarantineId);
        await WriteJsonAsync(result);
        return 0;
    }

    private static async Task<int> QuarantineCleanExpiredCliAsync(string[] args)
    {
        var factory = OpenFactory(args);
        var result = CreateCacheManagementService(factory, ReadMinimumFreeSpace(args)).CleanupExpiredQuarantine(ReadQuarantineRetentionDays(args));
        await WriteJsonAsync(result);
        return result.FailedCount == 0 ? 0 : 20;
    }
}
