namespace VniteGameCache.Persistence;

public interface IGameRepository
{
    void Create(GameRecord game);
    GameRecord? GetById(string gameId);
    GameRecord? GetByVniteGameId(string vniteGameId);
    IReadOnlyList<GameRecord> List();
    void Update(GameRecord game);
    void UpdateCacheStatus(string gameId, CacheStatus status, DateTimeOffset updatedUtc);
    void UpdateRuntimeState(string gameId, CacheStatus status, DateTimeOffset? lastPlayedUtc, DateTimeOffset updatedUtc);
    void UpdateCacheState(
        string gameId,
        CacheStatus cacheStatus,
        long? cacheRevision,
        long? cacheSizeBytes,
        DateTimeOffset? lastCacheRefreshUtc,
        DateTimeOffset? lastPlayedUtc,
        bool? containsPossibleSaveData,
        bool? pendingManualSaveBackup,
        DateTimeOffset updatedUtc, long? expectedRevision = null);
    void UpdateManagementIntent(string gameId, ManagementIntent intent, DateTimeOffset updatedUtc);
    void UpdateLaunchModeOverride(string gameId, GameLaunchModeOverride mode, DateTimeOffset updatedUtc);
    void UpdateLaunchPolicy(string gameId, LaunchPolicy policy, DateTimeOffset updatedUtc);
    void UpdatePinned(string gameId, bool isPinned, DateTimeOffset updatedUtc);
    void UpdateLaunchTarget(
        string gameId,
        string sourceRoot,
        string workingDirectory,
        string executablePath,
        string executableRelativePath,
        string workingDirectoryRelativePath,
        CacheStatus cacheStatus,
        DateTimeOffset updatedUtc);
    void Upsert(GameRecord game);
    void Delete(string gameId);
}

public interface ILaunchCandidateRepository
{
    void ReplaceForGame(string gameId, IEnumerable<GameLaunchCandidateRecord> candidates);
    void Upsert(GameLaunchCandidateRecord candidate);
    IReadOnlyList<GameLaunchCandidateRecord> ListByGame(string gameId);
    GameLaunchCandidateRecord? GetPrimary(string gameId);
    void MarkPrimary(string gameId, string candidateId, bool userConfirmed);
    void SetIgnored(string gameId, string candidateId, bool ignored);
}

public interface IFileEntryRepository
{
    void UpsertMany(IEnumerable<FileEntryRecord> entries);
    IReadOnlyList<FileEntryRecord> ListByGame(string gameId);
    FileEntryRecord? Get(string gameId, string relativePath);
    void DeleteByGame(string gameId);
    void ReplaceForGame(string gameId, IEnumerable<FileEntryRecord> entries);
}

public interface IDirectoryFingerprintRepository
{
    void UpsertMany(IEnumerable<DirectoryFingerprintRecord> records);
    IReadOnlyList<DirectoryFingerprintRecord> ListByGame(string gameId);
}

public interface IMutablePathRepository
{
    void Create(MutablePathRecord record);
    IReadOnlyList<MutablePathRecord> ListByGame(string gameId);
}

public interface ITaskRepository
{
    void Create(TaskRecord record);
    TaskRecord? GetById(string taskId);
    IReadOnlyList<TaskRecord> ListByGame(string gameId);
    IReadOnlyList<TaskRecord> GetPendingOrInterrupted();
    int MarkStaleActiveTasksInterrupted(DateTimeOffset staleBeforeUtc);
    void UpdateState(string taskId, TaskState state, string? errorCode = null, string? errorMessage = null);
    void UpdateProgress(string taskId, long current, long? total);
}

public interface IConflictRepository
{
    void Create(ConflictRecord record);
    IReadOnlyList<ConflictRecord> GetUnresolvedByGame(string gameId);
    void Resolve(string conflictId, string resolutionPayloadJson);
}

public interface ISaveProfileRepository
{
    void Upsert(SaveProfileRecord record);
    SaveProfileRecord? GetById(string saveProfileId);
    IReadOnlyList<SaveProfileRecord> ListByGame(string gameId);
    void UpdateBackupUtc(string saveProfileId, DateTimeOffset backupUtc);
    void UpdateRestoreUtc(string saveProfileId, DateTimeOffset restoreUtc);
}

public interface ISaveBackupRepository
{
    void Create(SaveBackupRecord record);
    SaveBackupRecord? GetById(string backupId);
    IReadOnlyList<SaveBackupRecord> ListByProfile(string saveProfileId);
}

public interface IQuarantineRepository
{
    void Create(QuarantineEntryRecord record);
    QuarantineEntryRecord? GetById(string quarantineId);
    IReadOnlyList<QuarantineEntryRecord> ListByGame(string gameId);
    IReadOnlyList<QuarantineEntryRecord> ListActive();
    void MarkRestored(string quarantineId, DateTimeOffset restoredUtc);
    void MarkDeleted(string quarantineId, DateTimeOffset deletedUtc);
    void Delete(string quarantineId);
}
