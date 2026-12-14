using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.Caching;

public sealed partial class CacheManagementService
{
    public LruCleanupResult ApplyLruCleanup(CacheCleanupOptions options, int maxItems = int.MaxValue)
    {
        var beforePlan = PlanCleanup(options);
        var freeBefore = beforePlan.CurrentAvailableFreeSpaceBytes;
        var (stagesDeleted, stagingBytesDeleted, stagingErrors) = CleanupExpiredStaging();
        var cleanupPlan = stagesDeleted > 0 ? PlanCleanup(options) : beforePlan;
        if (cleanupPlan.RequiredReleaseBytes <= 0)
        {
            return new LruCleanupResult(
                stagesDeleted > 0 ? "cleaned" : stagingErrors.Count > 0 ? "blocked" : "not_needed",
                true,
                beforePlan.Usage,
                cleanupPlan.Usage,
                freeBefore,
                cleanupPlan.CurrentAvailableFreeSpaceBytes,
                beforePlan.RequiredReleaseBytes,
                0,
                0,
                stagingBytesDeleted,
                Math.Max(0, cleanupPlan.CurrentAvailableFreeSpaceBytes - freeBefore),
                0,
                cleanupPlan.Candidates,
                [],
                [])
            {
                StagingDirectoriesDeleted = stagesDeleted,
                StagingBytesDeleted = stagingBytesDeleted,
                StagingCleanupErrors = stagingErrors
            };
        }

        var deleted = new List<LruCleanupItemResult>();
        var skipped = new List<LruCleanupItemResult>();
        var movedToQuarantineBytes = 0L;
        var protectedUserDataBytes = 0L;
        var permanentlyDeletedBytes = stagingBytesDeleted;
        var gameRepository = new GameRepository(factory);
        var quarantineRepository = new QuarantineRepository(factory);
        var appliedCount = 0;

        foreach (var candidate in cleanupPlan.Candidates)
        {
            if (appliedCount >= Math.Max(1, maxItems))
            {
                break;
            }

            if (CleanupTargetReached(options))
            {
                break;
            }

            var game = gameRepository.GetById(candidate.GameId);
            if (game is null)
            {
                skipped.Add(candidate.ToItem("game_not_found", 0, 0, null));
                continue;
            }

            var validation = ValidateLruCandidate(game, gameRepository);
            if (validation is not null)
            {
                skipped.Add(candidate.ToItem(validation, 0, 0, null));
                continue;
            }

            using var cleanupLock = RuntimeGameLock.TryAcquire(game.GameId);
            if (cleanupLock is null)
            {
                skipped.Add(candidate.ToItem("cache_in_use", 0, 0, null));
                continue;
            }

            try
            {
                new CacheStore(factory, translationAssets).ProtectTranslations(game);
                var cacheStats = DirectoryStats(game.CacheRoot);
                var translationPaths = TranslationAssets.ManagedPaths(game, new ArchiveSourceRepository(factory).GetByGameId(game.GameId) is not null);
                var report = new LocalCacheDiff(factory).Scan(game);
                var protectedPaths = DetectProtectedUserData(game, report).Where(path => !translationPaths.Contains(path)).ToArray();
                var patchFiles = report.Items.Where(i => i.Kind == "LocalPatchOrMod")
                    .Select(i => i.RelativePath).ToHashSet(LocalCacheDiff.Names);
                var patchOnly = patchFiles.Count > 0 && protectedPaths.All(path =>
                    patchFiles.Contains(Path.GetRelativePath(game.CacheRoot, path).Replace('\\', '/')));
                if (report.HasPatches) new LocalPatchVault(factory).BackupLocked(game);
                var protectedRoot = protectedPaths.Length == 0
                    ? null
                    : Path.Combine(Path.GetDirectoryName(game.CacheRoot) ?? game.CacheRoot, "Quarantine", $"{Guid.NewGuid():N}-userdata");
                if (protectedRoot != null) SaveRadar.EnsureLocalUnlinked(protectedRoot);
                var protectedStats = protectedRoot is null
                    ? (FileCount: 0L, TotalBytes: 0L)
                    : CopyProtectedUserData(game.CacheRoot, protectedRoot, protectedPaths, translationPaths);

                EnsureSafeManagedDirectoryTarget(game.CacheRoot, "cache_root");
                deleteDirectory(game.CacheRoot);
                if (protectedRoot is not null)
                {
                    quarantineRepository.Create(new QuarantineEntryRecord
                    {
                        QuarantineId = $"quarantine-{Guid.NewGuid():N}",
                        GameId = game.GameId,
                        OriginalCacheRoot = game.CacheRoot,
                        QuarantinePath = protectedRoot,
                        Reason = report.HasPatches ? "protected_local_patch" : "auto_lru_user_data",
                        SizeBytes = protectedStats.TotalBytes,
                        FileCount = protectedStats.FileCount,
                        ContainsPossibleSaveData = !patchOnly
                    });
                }

                gameRepository.UpdateCacheState(
                    game.GameId,
                    CacheStatus.NotCached,
                    cacheRevision: 0,
                    cacheSizeBytes: 0,
                    lastCacheRefreshUtc: null,
                    lastPlayedUtc: null,
                    containsPossibleSaveData: !patchOnly && protectedStats.TotalBytes > 0,
                    pendingManualSaveBackup: !patchOnly && protectedStats.TotalBytes > 0,
                    updatedUtc: DateTimeOffset.UtcNow);

                var deletedBytes = Math.Max(0, cacheStats.TotalBytes - protectedStats.TotalBytes);
                permanentlyDeletedBytes += deletedBytes;
                movedToQuarantineBytes += protectedStats.TotalBytes;
                protectedUserDataBytes += protectedStats.TotalBytes;
                deleted.Add(candidate.ToItem("deleted_game_body", deletedBytes, protectedStats.TotalBytes, null));
                appliedCount++;
                _ = availableFreeSpaceProvider(game.CacheRoot);
            }
            catch (Exception ex)
            {
                skipped.Add(candidate.ToItem("delete_failed", 0, 0, ex.Message));
                break;
            }
        }

        var afterUsage = CalculateUsageStats();
        var freeAfter = availableFreeSpaceProvider(FindPrimaryCacheRoot() ?? AppContext.BaseDirectory);
        var status = deleted.Count > 0 || stagesDeleted > 0
            ? CleanupTargetReached(options) ? "cleaned" : "partial"
            : skipped.Count > 0 || stagingErrors.Count > 0 ? "blocked" : "not_needed";
        return new LruCleanupResult(
            status,
            true,
            beforePlan.Usage,
            afterUsage,
            freeBefore,
            freeAfter,
            beforePlan.RequiredReleaseBytes,
            movedToQuarantineBytes,
            protectedUserDataBytes,
            permanentlyDeletedBytes,
            Math.Max(0, freeAfter - freeBefore),
            cleanupPlan.Candidates.Sum(candidate => Math.Max(0, candidate.EstimatedReclaimableBytes)),
            cleanupPlan.Candidates,
            deleted,
            skipped)
        {
            StagingDirectoriesDeleted = stagesDeleted,
            StagingBytesDeleted = stagingBytesDeleted,
            StagingCleanupErrors = stagingErrors
        };
    }

    public QuarantineCleanupResult CleanupExpiredQuarantine(int retentionDays)
    {
        if (retentionDays <= 0)
        {
            return new QuarantineCleanupResult("disabled", retentionDays, 0, 0, 0, 0, 0, []);
        }

        var repository = new QuarantineRepository(factory);
        var gameRepository = new GameRepository(factory);
        var expiredBefore = DateTimeOffset.UtcNow.AddDays(-retentionDays);
        var entries = repository.ListActive()
            .Where(entry => entry.CreatedUtc <= expiredBefore)
            .ToList();
        var freeBefore = availableFreeSpaceProvider(FindPrimaryCacheRoot() ?? AppContext.BaseDirectory);
        var items = new List<QuarantineCleanupItemResult>();
        var deletedBytes = 0L;

        foreach (var entry in entries)
        {
            if (entry.Reason == "protected_local_patch")
            {
                items.Add(new(entry.QuarantineId, entry.GameId, entry.QuarantinePath, "protected_local_patch", 0, null));
                continue;
            }
            if (entry.ContainsPossibleSaveData ||
                string.Equals(entry.Reason, "auto_lru_user_data", StringComparison.OrdinalIgnoreCase))
            {
                items.Add(new QuarantineCleanupItemResult(
                    entry.QuarantineId,
                    entry.GameId,
                    entry.QuarantinePath,
                    "protected_save_data",
                    0,
                    "Possible save data quarantine entries are never auto-deleted by retention days."));
                continue;
            }

            if (HasActiveTask(entry.GameId))
            {
                items.Add(new QuarantineCleanupItemResult(entry.QuarantineId, entry.GameId, entry.QuarantinePath, "active_task", 0, null));
                continue;
            }

            using var entryLock = RuntimeGameLock.TryAcquire(entry.GameId);
            if (entryLock == null)
            {
                items.Add(new QuarantineCleanupItemResult(entry.QuarantineId, entry.GameId, entry.QuarantinePath, "game_running", 0, null));
                continue;
            }

            try
            {
                SaveRadar.EnsureLocalUnlinked(entry.QuarantinePath);
                if (Directory.Exists(entry.QuarantinePath))
                {
                    if (DetectUserData(entry.QuarantinePath, includeConfigData: false).Count > 0 ||
                        ContainsPossibleSaveFile(entry.QuarantinePath))
                    {
                        items.Add(new QuarantineCleanupItemResult(
                            entry.QuarantineId,
                            entry.GameId,
                            entry.QuarantinePath,
                            "protected_save_data",
                            0,
                            "Detected possible save files in quarantine directory; preserved permanently."));
                        continue;
                    }

                    var game = gameRepository.GetById(entry.GameId);
                    var report = game == null ? null : new LocalCacheDiff(factory).Scan(QuarantinedGame(game, entry.QuarantinePath));
                    var status = report?.Items.Any(i => i.Kind == "Translation") == true ? "protected_local_translation" :
                        report?.Items.Any(i => i.Kind == "Save") == true ? "protected_save_data" :
                        report == null || report.HasUnverified || report.HasPatches ? "protected_local_patch" :
                        report.Items.Count != 0 ? "protected_save_data" : null;
                    if (status != null)
                    {
                        items.Add(new(entry.QuarantineId, entry.GameId, entry.QuarantinePath, status, 0, null));
                        continue;
                    }
                }

                var stats = DirectoryStats(entry.QuarantinePath);
                if (Directory.Exists(entry.QuarantinePath))
                {
                    EnsureSafeManagedDirectoryTarget(entry.QuarantinePath, "quarantine_path");
                    deleteDirectory(entry.QuarantinePath);
                }
                repository.Delete(entry.QuarantineId);
                deletedBytes += stats.TotalBytes;
                items.Add(new QuarantineCleanupItemResult(entry.QuarantineId, entry.GameId, entry.QuarantinePath, "deleted", stats.TotalBytes, null));
            }
            catch (Exception ex)
            {
                items.Add(new QuarantineCleanupItemResult(entry.QuarantineId, entry.GameId, entry.QuarantinePath, "delete_failed_retry", 0, ex.Message));
            }
        }

        var freeAfter = availableFreeSpaceProvider(FindPrimaryCacheRoot() ?? AppContext.BaseDirectory);
        var failedCount = items.Count(item => item.Status is not ("deleted" or "protected_save_data" or "protected_local_translation" or "protected_local_patch"));
        return new QuarantineCleanupResult(
            failedCount == 0 ? "cleaned" : "partial",
            retentionDays,
            entries.Count,
            items.Count(item => item.Status == "deleted"),
            failedCount,
            deletedBytes,
            Math.Max(0, freeAfter - freeBefore),
            items);
    }

    internal static GameRecord QuarantinedGame(GameRecord game, string path)
    {
        var name = Path.GetFileName(path);
        var revision = game.CacheRevision;
        if (name.Length > 51 && name[32] == '-' && name.AsSpan(47, 4).SequenceEqual("-rev") &&
            Guid.TryParseExact(name.AsSpan(0, 32), "N", out _) && long.TryParse(name.AsSpan(51), out var recorded))
            revision = recorded;
        return game with { CacheRoot = path, CacheRevision = revision };
    }

    private static bool ContainsPossibleSaveFile(string root)
    {
        if (!Directory.Exists(root)) return false;
        foreach (var file in Directory.EnumerateFileSystemEntries(root, "*", new EnumerationOptions
                 { AttributesToSkip = 0, IgnoreInaccessible = false }))
        {
            var attributes = File.GetAttributes(file);
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) return true;
            if (attributes.HasFlag(FileAttributes.Directory))
            {
                if (ContainsPossibleSaveFile(file)) return true;
                continue;
            }
            if (Path.GetFileName(file).Equals("persistent", StringComparison.OrdinalIgnoreCase) ||
                Path.GetExtension(file).ToLowerInvariant() is ".save" or ".rmmzsave") return true;
            var ext = Path.GetExtension(file);
            if (ext.Equals(".sav", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".rpgsave", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".rvdata2", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".rxdata", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private (int Count, long Bytes, List<string> Errors) CleanupExpiredStaging()
    {
        var cutoff = DateTime.UtcNow.AddHours(-6);
        var count = 0;
        long bytes = 0;
        var errors = new List<string>();
        var games = new GameRepository(factory).List();
        foreach (var stage in EnumerateManagedStages(games))
        {
            try
            {
                if (CacheStaging.Delete(stage, cutoff) is not { } removedBytes) continue;
                count++;
                bytes += removedBytes;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{Path.GetFileName(stage)}: {error.Message}");
            }
        }

        return (count, bytes, errors);
    }

    private static IEnumerable<string> EnumerateManagedStages(IReadOnlyList<GameRecord> games)
    {
        var cacheRoots = games.Select(game => game.CacheRoot)
            .Where(root => !string.IsNullOrWhiteSpace(root) && Path.IsPathFullyQualified(root))
            .Select(Path.GetFullPath)
            .ToArray();
        var protectedRoots = cacheRoots.Concat(games.Select(game => game.SourceRoot)
            .Where(root => !string.IsNullOrWhiteSpace(root) && Path.IsPathFullyQualified(root))
            .Select(Path.GetFullPath)).ToArray();
        var parents = cacheRoots.Select(Path.GetDirectoryName).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var parent in parents)
        {
            string[] directories;
            try
            {
                if (!IsSafeManagedDirectoryTarget(parent) || !CacheStaging.IsUnlinkedDirectory(parent)) continue;
                directories = Directory.GetDirectories(parent, ".vgc-*", SearchOption.TopDirectoryOnly);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var stage in directories)
            {
                if (!CacheStaging.IsStageName(Path.GetFileName(stage)) || IsReparsePoint(stage)) continue;
                if (protectedRoots.Any(root => IsSubPathOf(stage, root) || IsSubPathOf(root, stage))) continue;
                yield return stage;
            }
        }
    }
}
