using VniteGameCache.Persistence;

namespace VniteGameCache.Caching;

public sealed record CacheCleanupOptions(long? MaxTotalCacheBytes, long? MinimumFreeSpaceBytes, bool AutoApply = false);
public enum CacheTemperature { Cold, Warm, Hot, Locked }
public enum RebuildCostBasis { Measured, Estimated }

public sealed record LockedCache(string GameId, string DisplayName, string Reason)
{
    public CacheTemperature Temperature => CacheTemperature.Locked;
}

public sealed record CacheCleanupCandidate(
    string GameId,
    string DisplayName,
    string CacheRoot,
    long CacheSizeBytes,
    DateTimeOffset? LastPlayedUtc,
    string Reason,
    long EstimatedReclaimableBytes = 0,
    bool HasUserDataRisk = false)
{
    public CacheTemperature Temperature { get; init; }
    public long RebuildCostMilliseconds { get; init; }
    public RebuildCostBasis RebuildCostBasis { get; init; }
    public long IndexedFileCount { get; init; }
    public int PreviousRank { get; init; }
    public int NewRank { get; init; }
}

public sealed record CacheUsageStats(
    long ActiveCacheBytes,
    long QuarantineBytes,
    long StagingBytes,
    long InProgressBytes)
{
    public long TotalManagedBytes => ActiveCacheBytes + QuarantineBytes + StagingBytes + InProgressBytes;
}

public sealed record CacheCleanupPlan(
    CacheUsageStats Usage,
    long CurrentAvailableFreeSpaceBytes,
    long RequiredByCacheLimitBytes,
    long RequiredByFreeSpaceBytes,
    long RequiredReleaseBytes,
    IReadOnlyList<CacheCleanupCandidate> Candidates)
{
    public IReadOnlyList<string> PreviousOrder { get; init; } = [];
    public IReadOnlyList<string> NewOrder { get; init; } = [];
    public IReadOnlyList<LockedCache> Locked { get; init; } = [];
}

public sealed record LruCleanupItemResult(
    string GameId,
    string DisplayName,
    string CacheRoot,
    string Status,
    long PermanentlyDeletedBytes,
    long ProtectedUserDataBytes,
    string? Message);

public sealed record LruCleanupResult(
    string Status,
    bool AutoApply,
    CacheUsageStats BeforeUsage,
    CacheUsageStats AfterUsage,
    long FreeSpaceBeforeBytes,
    long FreeSpaceAfterBytes,
    long RequiredReleaseBytes,
    long MovedToQuarantineBytes,
    long ProtectedUserDataBytes,
    long PermanentlyDeletedBytes,
    long ActualFreeSpaceIncreaseBytes,
    long EstimatedReclaimableBytes,
    IReadOnlyList<CacheCleanupCandidate> Candidates,
    IReadOnlyList<LruCleanupItemResult> Deleted,
    IReadOnlyList<LruCleanupItemResult> SkippedOrFailed)
{
    public int StagingDirectoriesDeleted { get; init; }
    public long StagingBytesDeleted { get; init; }
    public IReadOnlyList<string> StagingCleanupErrors { get; init; } = [];
}

public sealed record QuarantineCleanupItemResult(
    string QuarantineId,
    string GameId,
    string QuarantinePath,
    string Status,
    long PermanentlyDeletedBytes,
    string? Message);

public sealed record QuarantineCleanupResult(
    string Status,
    int RetentionDays,
    int ScannedCount,
    int DeletedCount,
    int FailedCount,
    long PermanentlyDeletedBytes,
    long ActualFreeSpaceIncreaseBytes,
    IReadOnlyList<QuarantineCleanupItemResult> Items);

public sealed record CacheClearRequest(string GameId, bool BackupSaves = false, bool KeepUserData = false, bool Force = false, string Reason = "manual_clear");

public sealed record CacheClearResult(
    string Status,
    string GameId,
    bool Cleared,
    bool BlockedByPossibleSaveData,
    IReadOnlyList<string> DetectedUserDataPaths,
    QuarantineEntryRecord? QuarantineEntry)
{
    public string? TranslationNotice { get; init; }
}

public sealed record QuarantineRestoreResult(string Status, string QuarantineId, string RestoredPath);

internal static class CacheCleanupCandidateExtensions
{
    public static LruCleanupItemResult ToItem(this CacheCleanupCandidate candidate, string status, long permanentlyDeletedBytes, long protectedUserDataBytes, string? message) =>
        new(candidate.GameId, candidate.DisplayName, candidate.CacheRoot, status, permanentlyDeletedBytes, protectedUserDataBytes, message);
}
