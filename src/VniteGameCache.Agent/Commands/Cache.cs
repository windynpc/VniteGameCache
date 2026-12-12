using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.LibraryImport;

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
        var expired = service.CleanupExpiredQuarantine(ReadQuarantineRetentionDays(args));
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
