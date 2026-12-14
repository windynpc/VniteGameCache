using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.Indexing;
using VniteGameCache.Persistence;

namespace VniteGameCache.Caching.Tests;

public sealed class CachingTests
{
    [Fact]
    public async Task NullHashIndexMatchesFreshCopyAndLruReclaimsBody()
    {
        using var fixture = TestFixture.Create(availableFreeSpaceProvider: _ => 0);
        fixture.CreateSource("Game.exe", "data.bin");
        fixture.CreateGameAndIndex();
        var entries = new FileEntryRepository(fixture.Factory).ListByGame("game-1");
        Assert.Equal(2, entries.Count);
        Assert.All(entries, entry => { Assert.Null(entry.FullHash); Assert.Null(entry.QuickHash); });
        Assert.Equal(CacheResultStatus.Success, (await fixture.Cache.PrepareCacheAsync(new(Guid.NewGuid(), "game-1"))).Status);
        var report = new LocalCacheDiff(fixture.Factory).Scan("game-1");
        Assert.Empty(report.Items);
        Assert.False(report.HasUnverified);
        var result = fixture.Management.ApplyLruCleanup(new CacheCleanupOptions(1, 0), 1);
        Assert.Single(result.Deleted);
        Assert.True(result.PermanentlyDeletedBytes >= entries.Sum(e => e.SizeBytes));
        Assert.Equal(0, result.MovedToQuarantineBytes);
        Assert.Empty(new QuarantineRepository(fixture.Factory).ListByGame("game-1"));
    }

    [Fact]
    public async Task CleanQuarantineExpiresAfterCacheRevisionReset()
    {
        using var fixture = TestFixture.Create(availableFreeSpaceProvider: _ => 0);
        fixture.CreateSource("Game.exe", "data.bin");
        fixture.CreateGameAndIndex();
        await fixture.Cache.PrepareCacheAsync(new(Guid.NewGuid(), "game-1"));
        var entry = fixture.Management.ClearCache(new CacheClearRequest("game-1")).QuarantineEntry!;
        Assert.Equal(0, fixture.Games.GetById("game-1")!.CacheRevision);
        using var db = fixture.Factory.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE quarantine_entries SET created_utc='2000-01-01T00:00:00.0000000Z'";
        cmd.ExecuteNonQuery();
        Assert.Equal(1, fixture.Management.CleanupExpiredQuarantine(30).DeletedCount);
        Assert.False(Directory.Exists(entry.QuarantinePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NullHashOverwriteCanBeRestoredAfterCleanRebuild(bool sameSize)
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe", "data.bin");
        fixture.CreateGameAndIndex();
        await fixture.Cache.PrepareCacheAsync(new(Guid.NewGuid(), "game-1"));
        var path = Path.Combine(fixture.CacheRoot, "data.bin");
        var stamp = File.GetLastWriteTimeUtc(path);
        var audit = new LocalCacheDiff(fixture.Factory);
        File.SetLastWriteTimeUtc(path, stamp.AddSeconds(-2));
        Assert.Empty(audit.Scan("game-1").Items);
        var changed = sameSize ? "patched!" : "longer patch";
        File.WriteAllText(path, changed);
        File.SetLastWriteTimeUtc(path, sameSize ? stamp.AddSeconds(2).AddTicks(1) : stamp);
        Assert.Equal("LocalPatchOrMod", Assert.Single(audit.Scan("game-1").Items).Kind);
        var vault = new LocalPatchVault(fixture.Factory);
        var bundle = vault.Backup("game-1");
        Assert.True((await fixture.Management.CleanRebuildAsync("game-1")).Cleared);
        Assert.NotNull(vault.Restorable("game-1"));
        Assert.Equal("data.bin", File.ReadAllText(path));
        vault.Restore("game-1", bundle.Path);
        Assert.Equal(changed, File.ReadAllText(path));
    }

    [Theory]
    [InlineData("mods")]
    [InlineData("patch")]
    [InlineData("patches")]
    public async Task PartialCacheStillProtectsExplicitAdditions(string folder)
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe");
        fixture.CreateGameAndIndex();
        var path = Directory.CreateDirectory(Path.Combine(fixture.CacheRoot, folder)).FullName;
        File.WriteAllText(Path.Combine(fixture.CacheRoot, "Game.exe"), "par");
        File.WriteAllText(Path.Combine(path, "extra.dat"), "local");
        var report = new LocalCacheDiff(fixture.Factory).Scan("game-1");
        Assert.Equal(folder + "/extra.dat", Assert.Single(report.Items).RelativePath);
        Assert.Equal("local_patch_review", (await fixture.Cache.PrepareCacheAsync(new(Guid.NewGuid(), "game-1"))).ErrorCode);
        Assert.Equal(0, fixture.Runner.CallCount);
    }

    [Fact]
    public void LocalPatchLruRetainsOverwriteAndBlocksExpiry()
    {
        using var fixture = TestFixture.Create(availableFreeSpaceProvider: _ => 0);
        fixture.CreateSource("Game.exe", "data.bin");
        fixture.CreateGameAndIndex();
        fixture.CopyIndexedOriginals(withHash: true);
        File.WriteAllText(Path.Combine(fixture.CacheRoot, "data.bin"), "changed!");
        fixture.Games.Update(fixture.Games.GetById("game-1")! with { CacheStatus = CacheStatus.Ready, CacheSizeBytes = 16 });
        var result = fixture.Management.ApplyLruCleanup(new CacheCleanupOptions(1, 0), 1);
        Assert.Single(result.Deleted);
        var repository = new QuarantineRepository(fixture.Factory);
        var entry = Assert.Single(repository.ListByGame("game-1"));
        Assert.Equal("protected_local_patch", entry.Reason);
        Assert.False(entry.ContainsPossibleSaveData);
        Assert.False(fixture.Games.GetById("game-1")!.PendingManualSaveBackup);
        Assert.Equal("changed!", File.ReadAllText(Path.Combine(entry.QuarantinePath, "data.bin")));
        repository.Create(entry with { QuarantineId = "expired", CreatedUtc = DateTimeOffset.UtcNow.AddDays(-80) });
        var cleanup = fixture.Management.CleanupExpiredQuarantine(30);
        Assert.Equal("protected_local_patch", Assert.Single(cleanup.Items).Status);
        Assert.Equal(0, cleanup.FailedCount);
        Assert.True(Directory.Exists(entry.QuarantinePath));
    }

    [Fact]
    public void LocalPatchLegacyUnverifiedQuarantineNeverExpires()
    {
        using var fixture = TestFixture.Create(availableFreeSpaceProvider: _ => 0);
        fixture.CreateSource("Game.exe");
        fixture.CreateGameAndIndex();
        var dir = Directory.CreateDirectory(Path.Combine(fixture.Root, "Quarantine", "legacy")).FullName;
        File.WriteAllText(Path.Combine(dir, "Game.exe"), "changed!");
        new QuarantineRepository(fixture.Factory).Create(new QuarantineEntryRecord
        {
            QuarantineId = "old", GameId = "game-1", OriginalCacheRoot = fixture.CacheRoot,
            QuarantinePath = dir, Reason = "manual_clear", CreatedUtc = DateTimeOffset.UtcNow.AddDays(-90)
        });
        var cleanup = fixture.Management.CleanupExpiredQuarantine(30);
        Assert.Equal("protected_local_patch", Assert.Single(cleanup.Items).Status);
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public async Task LocalPatchRefreshRefusesOverwriteAndCleanRebuildOnlyOffersMatchingVault()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe", "data.bin");
        fixture.CreateGameAndIndex();
        fixture.CopyIndexedOriginals(withHash: true);
        var slot = Path.Combine(fixture.CacheRoot, "data.bin");
        File.WriteAllText(slot, "changed!");
        Assert.Equal("local_patch_review", (await fixture.Management.QuickRefreshAsync("game-1")).ErrorCode);
        Assert.Equal("changed!", File.ReadAllText(slot));
        var rebuild = await fixture.Management.CleanRebuildAsync("game-1");
        Assert.Contains("版本相符", rebuild.TranslationNotice);
        Assert.Equal("data.bin", File.ReadAllText(slot));
    }

    [Fact]
    public async Task First_cache_copy_updates_cache_revision_and_ready_status()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe", "data.bin");
        fixture.CreateGameAndIndex();

        var result = await fixture.Cache.PrepareCacheAsync(new CacheRequest(Guid.NewGuid(), "game-1"));

        Assert.Equal(CacheResultStatus.Success, result.Status);
        Assert.True(result.RobocopyCalled);
        Assert.Equal(1, fixture.Runner.CallCount);
        Assert.True(File.Exists(Path.Combine(fixture.CacheRoot, "Game.exe")));
        var game = fixture.Games.GetById("game-1")!;
        Assert.Equal(1, game.CacheRevision);
        Assert.Equal(CacheStatus.Ready, game.CacheStatus);
    }

    [Fact]
    public async Task Ready_matching_revision_skips_robocopy()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe", "data.bin");
        fixture.CreateGameAndIndex();
        await fixture.Cache.PrepareCacheAsync(new CacheRequest(Guid.NewGuid(), "game-1"));
        fixture.Runner.Reset();

        var result = await fixture.Cache.PrepareCacheAsync(new CacheRequest(Guid.NewGuid(), "game-1"));

        Assert.Equal(CacheResultStatus.CacheAlreadyReady, result.Status);
        Assert.False(result.RobocopyCalled);
        Assert.Equal(0, fixture.Runner.CallCount);
    }

    [Fact]
    public async Task Completed_cache_writes_ready_marker_for_fast_repeat_launch()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe", "data.bin");
        fixture.CreateGameAndIndex();

        await fixture.Cache.PrepareCacheAsync(new CacheRequest(Guid.NewGuid(), "game-1"));

        Assert.True(File.Exists(Path.Combine(fixture.CacheRoot, ".vgc-cache-ready.json")));
        fixture.Runner.Reset();
        var result = await fixture.Cache.PrepareCacheAsync(new CacheRequest(Guid.NewGuid(), "game-1"));
        Assert.Equal(CacheResultStatus.CacheAlreadyReady, result.Status);
        Assert.Equal(0, fixture.Runner.CallCount);
    }

    [Fact]
    public async Task Cache_copy_persists_streaming_byte_progress_and_snapshot()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe", "data.bin");
        fixture.CreateGameAndIndex();

        var result = await fixture.Cache.PrepareCacheAsync(new CacheRequest(Guid.NewGuid(), "game-1"));

        Assert.Equal(CacheResultStatus.Success, result.Status);
        var task = new TaskRepository(fixture.Factory).ListByGame("game-1")
            .Single(record => record.TaskType == "PrepareCache");
        Assert.Equal(TaskState.Completed, task.State);
        Assert.True(task.ProgressTotal > 0);
        Assert.Equal(task.ProgressTotal, task.ProgressCurrent);
        var snapshot = Directory.EnumerateFiles(Path.Combine(fixture.Root, "logs"), "*.progress.json", SearchOption.AllDirectories).Single();
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(snapshot));
        Assert.Equal("Completed", document.RootElement.GetProperty("phase").GetString());
    }

    [Fact]
    public async Task Missing_index_uses_full_robocopy_and_launches_from_cache()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe", "data.bin");
        fixture.CreateGameOnly();

        var result = await fixture.Cache.PrepareCacheAsync(new CacheRequest(Guid.NewGuid(), "game-1"));

        Assert.Equal(CacheResultStatus.Success, result.Status);
        Assert.True(result.RobocopyCalled);
        Assert.Equal(1, fixture.Runner.CallCount);
        Assert.Equal(Path.Combine(fixture.CacheRoot, "Game.exe"), result.LaunchExecutablePath);
        Assert.True(File.Exists(Path.Combine(fixture.CacheRoot, "data.bin")));
    }

    [Fact]
    public async Task Fast_verification_ignores_mutable_logs_and_saves()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe", "debug.log", "save/file1.rmmzsave");
        fixture.CreateGameAndIndex();
        await fixture.Cache.PrepareCacheAsync(new CacheRequest(Guid.NewGuid(), "game-1"));
        File.WriteAllText(Path.Combine(fixture.CacheRoot, "debug.log"), "changed");
        File.WriteAllText(Path.Combine(fixture.CacheRoot, "save", "file1.rmmzsave"), "changed");
        fixture.Runner.Reset();

        var result = await fixture.Cache.PrepareCacheAsync(new CacheRequest(Guid.NewGuid(), "game-1"));

        Assert.Equal(CacheResultStatus.CacheAlreadyReady, result.Status);
        Assert.False(result.RobocopyCalled);
    }

    [Fact]
    public async Task Launch_working_directory_maps_source_subdirectory_to_cache_subdirectory()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("bin/Game.exe", "bin/data.bin");
        fixture.CreateGameAndIndex("bin/Game.exe", "bin");

        var result = await fixture.Cache.PrepareCacheAsync(new CacheRequest(Guid.NewGuid(), "game-1"));

        Assert.Equal(CacheResultStatus.Success, result.Status);
        Assert.Equal(Path.Combine(fixture.CacheRoot, "bin"), result.LaunchWorkingDirectory);
    }

    [Fact]
    public async Task Force_refresh_calls_robocopy_even_when_ready()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe");
        fixture.CreateGameAndIndex();
        await fixture.Cache.PrepareCacheAsync(new CacheRequest(Guid.NewGuid(), "game-1"));
        fixture.Runner.Reset();

        var result = await fixture.Cache.PrepareCacheAsync(new CacheRequest(Guid.NewGuid(), "game-1", ForceRefresh: true));

        Assert.Equal(CacheResultStatus.Success, result.Status);
        Assert.True(result.RobocopyCalled);
        Assert.Equal(1, fixture.Runner.CallCount);
    }

    [Fact]
    public async Task Source_revision_ahead_triggers_incremental_robocopy()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe");
        fixture.CreateGameAndIndex();
        await fixture.Cache.PrepareCacheAsync(new CacheRequest(Guid.NewGuid(), "game-1"));
        fixture.CreateSource("patch.dat");
        File.WriteAllText(Path.Combine(fixture.SourceRoot, "Game.exe"), "revision two");
        fixture.IndexAgain();
        var audit = new LocalCacheDiff(fixture.Factory).Scan("game-1");
        Assert.True(audit.SkippedIndexedFiles);
        Assert.False(audit.HasPatches);
        fixture.Runner.Reset();

        var result = await fixture.Cache.PrepareCacheAsync(new CacheRequest(Guid.NewGuid(), "game-1"));

        Assert.Equal(CacheResultStatus.Success, result.Status);
        Assert.True(result.RobocopyCalled);
        Assert.Equal(1, fixture.Runner.CallCount);
        Assert.Equal("revision two", File.ReadAllText(Path.Combine(fixture.CacheRoot, "Game.exe")));
        Assert.Equal(2, fixture.Games.GetById("game-1")!.CacheRevision);
        Assert.True(File.Exists(Path.Combine(fixture.CacheRoot, "patch.dat")));
    }

    [Fact]
    public async Task Robocopy_failure_does_not_advance_cache_revision()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe");
        fixture.CreateGameAndIndex();
        fixture.Runner.NextExitCode = 8;

        var result = await fixture.Cache.PrepareCacheAsync(new CacheRequest(Guid.NewGuid(), "game-1"));

        Assert.Equal(CacheResultStatus.RobocopyFailed, result.Status);
        Assert.Contains("exit code 8", result.ErrorMessage);
        Assert.Contains(".robocopy.log", result.ErrorMessage);
        var game = fixture.Games.GetById("game-1")!;
        Assert.Equal(0, game.CacheRevision);
        Assert.Equal(CacheStatus.Failed, game.CacheStatus);
    }

    [Fact]
    public async Task Robocopy_failure_with_complete_cache_is_accepted_after_fast_verification()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe", "d3dcompiler_47.dll");
        fixture.CreateGameAndIndex();
        fixture.Runner.CopyBeforeReturningFailure = true;
        fixture.Runner.NextExitCode = 8;

        var result = await fixture.Cache.PrepareCacheAsync(new CacheRequest(Guid.NewGuid(), "game-1"));

        Assert.Equal(CacheResultStatus.Success, result.Status);
        Assert.Equal(8, result.RobocopyExitCode);
        var game = fixture.Games.GetById("game-1")!;
        Assert.Equal(1, game.CacheRevision);
        Assert.Equal(CacheStatus.Ready, game.CacheStatus);
        Assert.True(File.Exists(Path.Combine(fixture.CacheRoot, "d3dcompiler_47.dll")));
    }

    [Fact]
    public async Task Cancelled_copy_marks_incomplete_and_next_run_can_complete()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe", "data.bin");
        fixture.CreateGameAndIndex();
        fixture.Runner.CancelNext = true;

        var cancelled = await fixture.Cache.PrepareCacheAsync(new CacheRequest(Guid.NewGuid(), "game-1"));

        Assert.Equal(CacheResultStatus.Cancelled, cancelled.Status);
        Assert.Equal(CacheStatus.Incomplete, fixture.Games.GetById("game-1")!.CacheStatus);
        Assert.Equal(0, fixture.Games.GetById("game-1")!.CacheRevision);

        var completed = await fixture.Cache.PrepareCacheAsync(new CacheRequest(Guid.NewGuid(), "game-1"));

        Assert.Equal(CacheResultStatus.Success, completed.Status);
        Assert.Equal(1, fixture.Games.GetById("game-1")!.CacheRevision);
        Assert.True(File.Exists(Path.Combine(fixture.CacheRoot, "data.bin")));
    }

    [Fact]
    public void Path_safety_rejects_overlap_and_dangerous_roots()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe");

        Assert.Throws<CacheException>(() => CachePathSafety.Validate(fixture.SourceRoot, fixture.SourceRoot));
        Assert.Throws<CacheException>(() => CachePathSafety.Validate(fixture.SourceRoot, Path.Combine(fixture.SourceRoot, "cache")));
        Assert.Throws<CacheException>(() => CachePathSafety.Validate(fixture.SourceRoot, Path.GetPathRoot(fixture.SourceRoot)!));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(7, true)]
    [InlineData(8, false)]
    [InlineData(16, false)]
    public void Robocopy_exit_codes_follow_official_success_range(int exitCode, bool success)
    {
        Assert.Equal(success, RobocopyExitCodes.IsSuccess(exitCode));
    }

    [Fact]
    public void Lru_suggestions_skip_pinned_running_and_unbacked_save_risks()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe");
        fixture.CreateGameAndIndex();
        fixture.Games.Upsert(new GameRecord
        {
            GameId = "game-pinned",
            DisplayName = "Pinned",
            SourceRoot = fixture.SourceRoot,
            CacheRoot = Path.Combine(fixture.Root, "pinned-cache"),
            ExecutablePath = Path.Combine(fixture.SourceRoot, "Game.exe"),
            WorkingDirectory = fixture.SourceRoot,
            CacheStatus = CacheStatus.Ready,
            CacheSizeBytes = 100,
            IsPinned = true
        });
        fixture.Games.Upsert(fixture.Games.GetById("game-1")! with
        {
            CacheStatus = CacheStatus.Ready,
            CacheSizeBytes = 200,
            LastPlayedUtc = DateTimeOffset.UtcNow.AddDays(-10)
        });
        Directory.CreateDirectory(fixture.CacheRoot);
        Directory.CreateDirectory(Path.Combine(fixture.Root, "pinned-cache"));

        var candidates = fixture.Management.SuggestCleanup(new CacheCleanupOptions(MaxTotalCacheBytes: 50, MinimumFreeSpaceBytes: null));

        Assert.Single(candidates);
        Assert.Equal("game-1", candidates[0].GameId);
    }

    [Fact]
    public async Task Quick_refresh_preserves_extra_cache_files()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe");
        fixture.CreateGameAndIndex();
        await fixture.Cache.PrepareCacheAsync(new CacheRequest(Guid.NewGuid(), "game-1"));
        var extra = Path.Combine(fixture.CacheRoot, "user-extra.txt");
        File.WriteAllText(extra, "keep");

        fixture.CreateSource("patch.dat");
        fixture.IndexAgain();
        var result = await fixture.Management.QuickRefreshAsync("game-1");

        Assert.Equal(CacheResultStatus.Success, result.Status);
        Assert.True(File.Exists(extra));
        Assert.True(File.Exists(Path.Combine(fixture.CacheRoot, "patch.dat")));
    }

    [Fact]
    public void Safe_clear_blocks_possible_save_data_then_quarantines_when_forced()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe");
        fixture.CreateGameAndIndex();
        Directory.CreateDirectory(fixture.CacheRoot);
        Directory.CreateDirectory(Path.Combine(fixture.CacheRoot, "save"));
        File.WriteAllText(Path.Combine(fixture.CacheRoot, "save", "slot1.sav"), "save");

        var blocked = fixture.Management.ClearCache(new CacheClearRequest("game-1"));
        Assert.False(blocked.Cleared);
        Assert.True(blocked.BlockedByPossibleSaveData);

        var cleared = fixture.Management.ClearCache(new CacheClearRequest("game-1", Force: true));
        Assert.True(cleared.Cleared);
        Assert.False(Directory.Exists(fixture.CacheRoot));
        Assert.NotNull(cleared.QuarantineEntry);

        var restored = fixture.Management.RestoreQuarantine(cleared.QuarantineEntry!.QuarantineId);
        Assert.Equal(fixture.CacheRoot, restored.RestoredPath);
        Assert.True(File.Exists(Path.Combine(fixture.CacheRoot, "save", "slot1.sav")));
    }

    [Fact]
    public void Restore_quarantine_refuses_nonempty_target_without_losing_either_copy()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe");
        fixture.CreateGameAndIndex();
        Directory.CreateDirectory(fixture.CacheRoot);
        File.WriteAllText(Path.Combine(fixture.CacheRoot, "old-save.sav"), "old");
        var cleared = fixture.Management.ClearCache(new CacheClearRequest("game-1", Force: true));
        var entry = Assert.IsType<QuarantineEntryRecord>(cleared.QuarantineEntry);
        Directory.CreateDirectory(fixture.CacheRoot);
        File.WriteAllText(Path.Combine(fixture.CacheRoot, "new-save.sav"), "new");

        Assert.Throws<CacheException>(() => fixture.Management.RestoreQuarantine(entry.QuarantineId));
        Assert.Equal("new", File.ReadAllText(Path.Combine(fixture.CacheRoot, "new-save.sav")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(entry.QuarantinePath, "old-save.sav")));
        Assert.Null(new QuarantineRepository(fixture.Factory).GetById(entry.QuarantineId)!.RestoredUtc);
    }

    [Fact]
    public void Safe_clear_blocks_nested_save_data_in_archive_cache()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateGameOnly();
        var workingDirectory = Path.Combine(fixture.CacheRoot, "archive folder");
        var saveDirectory = Path.Combine(workingDirectory, "save");
        Directory.CreateDirectory(saveDirectory);
        File.WriteAllText(Path.Combine(saveDirectory, "slot1.sav"), "save");
        fixture.Games.Update(fixture.Games.GetById("game-1")! with
        {
            ExecutablePath = Path.Combine(workingDirectory, "Game.exe"),
            WorkingDirectory = workingDirectory
        });
        new ArchiveSourceRepository(fixture.Factory).Upsert(new ArchiveSourceRecord
        {
            GameId = "game-1",
            ArchivePath = Path.Combine(fixture.SourceRoot, "game.zip"),
            ExecutableRelativePath = "archive folder/Game.exe",
            FileCount = 1
        });

        var result = fixture.Management.ClearCache(new CacheClearRequest("game-1"));

        Assert.Equal("blocked_possible_save_data", result.Status);
        Assert.False(result.Cleared);
        Assert.Contains(saveDirectory, result.DetectedUserDataPaths);
        Assert.True(File.Exists(Path.Combine(saveDirectory, "slot1.sav")));
    }

    [Fact]
    public void Safe_clear_does_not_block_config_directory_unless_enabled()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe");
        fixture.CreateGameAndIndex();
        Directory.CreateDirectory(fixture.CacheRoot);
        Directory.CreateDirectory(Path.Combine(fixture.CacheRoot, "config"));
        File.WriteAllText(Path.Combine(fixture.CacheRoot, "config", "settings.ini"), "config");

        var defaultClear = fixture.Management.ClearCache(new CacheClearRequest("game-1"));
        Assert.True(defaultClear.Cleared);
        Assert.False(defaultClear.BlockedByPossibleSaveData);

        var restored = fixture.Management.RestoreQuarantine(defaultClear.QuarantineEntry!.QuarantineId);
        Assert.Equal(fixture.CacheRoot, restored.RestoredPath);

        var strictManagement = new CacheManagementService(fixture.Factory, fixture.Cache, protectConfigFiles: true);
        var strictClear = strictManagement.ClearCache(new CacheClearRequest("game-1"));

        Assert.False(strictClear.Cleared);
        Assert.True(strictClear.BlockedByPossibleSaveData);
        Assert.Contains(strictClear.DetectedUserDataPaths, item => item.EndsWith("config", StringComparison.OrdinalIgnoreCase));
    }


    [Fact]
    public void Safe_clear_optional_config_protection_detects_mtool_user_folders()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe");
        fixture.CreateGameAndIndex();
        Directory.CreateDirectory(fixture.CacheRoot);
        Directory.CreateDirectory(Path.Combine(fixture.CacheRoot, "MToolScripts"));
        File.WriteAllText(Path.Combine(fixture.CacheRoot, "MToolScripts", "custom.js"), "script");

        var defaultClear = fixture.Management.ClearCache(new CacheClearRequest("game-1"));
        Assert.True(defaultClear.Cleared);
        Assert.False(defaultClear.BlockedByPossibleSaveData);

        var restored = fixture.Management.RestoreQuarantine(defaultClear.QuarantineEntry!.QuarantineId);
        Assert.Equal(fixture.CacheRoot, restored.RestoredPath);

        var strictManagement = new CacheManagementService(fixture.Factory, fixture.Cache, protectConfigFiles: true);
        var strictClear = strictManagement.ClearCache(new CacheClearRequest("game-1"));

        Assert.False(strictClear.Cleared);
        Assert.True(strictClear.BlockedByPossibleSaveData);
        Assert.Contains(strictClear.DetectedUserDataPaths, item => item.EndsWith("MToolScripts", StringComparison.OrdinalIgnoreCase));
    }
    [Fact]
    public void Safe_clear_blocks_when_wrapper_runtime_lock_is_held()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe");
        fixture.CreateGameAndIndex();
        Directory.CreateDirectory(fixture.CacheRoot);
        fixture.Games.Update(fixture.Games.GetById("game-1")! with
        {
            CacheStatus = CacheStatus.Ready,
            CacheSizeBytes = 100
        });
        using var runtimeLock = RuntimeGameLock.TryAcquire("game-1");
        Assert.NotNull(runtimeLock);

        var result = fixture.Management.ClearCache(new CacheClearRequest("game-1", Force: true));

        Assert.False(result.Cleared);
        Assert.Equal("cache_in_use", result.Status);
        Assert.True(Directory.Exists(fixture.CacheRoot));
    }

    [Fact]
    public void Staging_usage_and_cleanup_include_owned_archive_and_copy_stages()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateGameOnly();
        string CreateStage(string name, int bytes, DateTime directoryTime, DateTime? fileTime = null)
        {
            var path = Path.Combine(fixture.Root, name);
            var nested = Directory.CreateDirectory(Path.Combine(path, "nested"));
            var file = Path.Combine(nested.FullName, "game.bin");
            File.WriteAllBytes(file, new byte[bytes]);
            File.SetLastWriteTimeUtc(file, fileTime ?? directoryTime);
            Directory.SetLastWriteTimeUtc(nested.FullName, directoryTime);
            Directory.SetLastWriteTimeUtc(path, directoryTime);
            return path;
        }

        var old = DateTime.UtcNow.AddHours(-7);
        var fresh = DateTime.UtcNow.AddHours(-5);
        var oldArchive = CreateStage(".vgc-archive-stage-" + Guid.NewGuid().ToString("N"), 100, old);
        var oldCopy = CreateStage(".vgc-stage-" + Guid.NewGuid().ToString("N"), 200, old);
        var newArchive = CreateStage(".vgc-archive-stage-" + Guid.NewGuid().ToString("N"), 300, fresh);
        var recentlyWritten = CreateStage(".vgc-archive-stage-" + Guid.NewGuid().ToString("N"), 400, old, fresh);
        var activeArchive = CreateStage(".vgc-archive-stage-" + Guid.NewGuid().ToString("N"), 500, old);
        var unrelated = CreateStage(".vgc-archive-stage-personal-backup", 600, old);
        var readOnly = Path.Combine(oldArchive, "nested", "game.bin");
        File.SetAttributes(readOnly, File.GetAttributes(readOnly) | FileAttributes.ReadOnly);

        using var lease = CacheStaging.HoldArchiveLease(activeArchive);
        var options = new CacheCleanupOptions(null, null);
        try
        {
            var plan = fixture.Management.PlanCleanup(options);
            Assert.Equal(1500, plan.Usage.StagingBytes);
            Assert.True(Directory.Exists(oldArchive)); // suggestion only
            var result = fixture.Management.ApplyLruCleanup(options);
            Assert.Equal("cleaned", result.Status);
            Assert.Equal(2, result.StagingDirectoriesDeleted);
            Assert.Equal(300, result.StagingBytesDeleted);
            Assert.Equal(1200, result.AfterUsage.StagingBytes);
            Assert.Empty(result.StagingCleanupErrors);
            Assert.False(Directory.Exists(oldArchive));
            Assert.False(Directory.Exists(oldCopy));
            Assert.True(Directory.Exists(newArchive));
            Assert.True(Directory.Exists(recentlyWritten));
            Assert.True(Directory.Exists(activeArchive));
            Assert.True(Directory.Exists(unrelated));
        }
        finally
        {
            if (File.Exists(readOnly)) File.SetAttributes(readOnly, FileAttributes.Normal);
        }
    }

    [Fact]
    public void Staging_cleanup_leaves_a_tree_with_reparse_points_untouched()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateGameOnly();
        var archive = Directory.CreateDirectory(Path.Combine(fixture.Root, ".vgc-archive-stage-" + Guid.NewGuid().ToString("N")));
        var external = Directory.CreateDirectory(Path.Combine(fixture.Root, "external"));
        var externalFile = Path.Combine(external.FullName, "data.bin");
        File.WriteAllText(externalFile, "keep");
        var localFile = Path.Combine(archive.FullName, "local.bin");
        File.WriteAllText(localFile, "keep");

        try
        {
            var link = Path.Combine(archive.FullName, "linked");
            if (OperatingSystem.IsWindows())
            {
                using var junction = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/d /c mklink /J \"{link}\" \"{external.FullName}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                })!;
                junction.WaitForExit();
                Assert.Equal(0, junction.ExitCode);
            }
            else
            {
                Directory.CreateSymbolicLink(link, external.FullName);
            }
            var cutoff = DateTime.UtcNow.AddHours(-7);
            File.SetLastWriteTimeUtc(localFile, cutoff);
            Directory.SetLastWriteTimeUtc(archive.FullName, cutoff);
            File.SetAttributes(localFile, File.GetAttributes(localFile) | FileAttributes.ReadOnly);
            var result = fixture.Management.ApplyLruCleanup(new CacheCleanupOptions(null, null));
            Assert.Equal(0, result.StagingDirectoriesDeleted);
            Assert.True(File.Exists(externalFile));
            Assert.True((File.GetAttributes(localFile) & FileAttributes.ReadOnly) != 0);
        }
        finally
        {
            File.SetAttributes(localFile, FileAttributes.Normal);
        }
    }

    [Fact]
    public void Lru_apply_deletes_recreatable_game_body_instead_of_full_quarantine()
    {
        using var fixture = TestFixture.Create(availableFreeSpaceProvider: _ => 10_000);
        fixture.CreateSource("Game.exe", "data.bin");
        fixture.CreateGameAndIndex();
        fixture.CopyIndexedOriginals();
        fixture.Games.Update(fixture.Games.GetById("game-1")! with
        {
            CacheStatus = CacheStatus.Ready,
            CacheSizeBytes = 8
        });

        var result = fixture.Management.ApplyLruCleanup(new CacheCleanupOptions(MaxTotalCacheBytes: 1, MinimumFreeSpaceBytes: 0), maxItems: 1);

        Assert.Contains(result.Status, new[] { "cleaned", "partial" });
        Assert.Single(result.Deleted);
        Assert.True(result.PermanentlyDeletedBytes > 0);
        Assert.Equal(0, result.MovedToQuarantineBytes);
        Assert.False(Directory.Exists(fixture.CacheRoot));
        Assert.Empty(new QuarantineRepository(fixture.Factory).ListByGame("game-1"));
    }

    [Fact]
    public void Lru_apply_skips_ready_cache_without_file_index()
    {
        using var fixture = TestFixture.Create(availableFreeSpaceProvider: _ => 0);
        fixture.CreateSource("Game.exe", "data.bin");
        fixture.CreateGameOnly();
        Directory.CreateDirectory(fixture.CacheRoot);
        File.WriteAllText(Path.Combine(fixture.CacheRoot, "Game.exe"), "exe");
        File.WriteAllText(Path.Combine(fixture.CacheRoot, "data.bin"), "data");
        fixture.Games.Update(fixture.Games.GetById("game-1")! with
        {
            CacheStatus = CacheStatus.Ready,
            CacheRevision = 1,
            SourceRevision = 1,
            CacheSizeBytes = 7
        });

        var result = fixture.Management.ApplyLruCleanup(new CacheCleanupOptions(MaxTotalCacheBytes: 1, MinimumFreeSpaceBytes: 0), maxItems: 1);

        Assert.Empty(result.Candidates);
        Assert.Empty(result.Deleted);
        Assert.True(Directory.Exists(fixture.CacheRoot));
    }

    [Fact]
    public void Lru_apply_uses_minimum_free_space_and_rereads_available_space()
    {
        var reads = new Queue<long>([0, 0, 40, 120, 120]);
        using var fixture = TestFixture.Create(availableFreeSpaceProvider: _ => reads.Count > 0 ? reads.Dequeue() : 120);
        fixture.CreateSource("Game.exe");
        fixture.CreateGameAndIndex();
        fixture.CopyIndexedOriginals();
        fixture.Games.Update(fixture.Games.GetById("game-1")! with
        {
            CacheStatus = CacheStatus.Ready,
            CacheSizeBytes = 3,
            LastPlayedUtc = DateTimeOffset.UtcNow.AddDays(-10)
        });
        var secondCache = Path.Combine(fixture.Root, "second-cache");
        Directory.CreateDirectory(secondCache);
        File.WriteAllText(Path.Combine(secondCache, "Game.exe"), "exe2");
        fixture.Games.Upsert(new GameRecord
        {
            GameId = "game-2",
            DisplayName = "game-2",
            SourceRoot = fixture.SourceRoot,
            CacheRoot = secondCache,
            ExecutablePath = Path.Combine(fixture.SourceRoot, "Game.exe"),
            WorkingDirectory = fixture.SourceRoot,
            CacheStatus = CacheStatus.Ready,
            CacheSizeBytes = 4,
            LastPlayedUtc = DateTimeOffset.UtcNow.AddDays(-9)
        });

        var result = fixture.Management.ApplyLruCleanup(new CacheCleanupOptions(MaxTotalCacheBytes: 0, MinimumFreeSpaceBytes: 100), maxItems: 5);

        Assert.True(result.Deleted.Count >= 1);
        Assert.True(reads.Count < 5);
        Assert.Equal(120, result.FreeSpaceAfterBytes);
    }

    [Fact]
    public void Lru_apply_preserves_user_data_to_small_quarantine()
    {
        using var fixture = TestFixture.Create(availableFreeSpaceProvider: _ => 0);
        fixture.CreateSource("Game.exe");
        fixture.CreateGameAndIndex();
        fixture.CopyIndexedOriginals();
        Directory.CreateDirectory(Path.Combine(fixture.CacheRoot, "save"));
        File.WriteAllText(Path.Combine(fixture.CacheRoot, "save", "slot1.sav"), "save");
        File.WriteAllText(Path.Combine(fixture.CacheRoot, "user-note.txt"), "note");
        fixture.Games.Update(fixture.Games.GetById("game-1")! with
        {
            CacheStatus = CacheStatus.Ready,
            CacheSizeBytes = 12
        });

        var result = fixture.Management.ApplyLruCleanup(new CacheCleanupOptions(MaxTotalCacheBytes: 1, MinimumFreeSpaceBytes: 0), maxItems: 1);

        Assert.Single(result.Deleted);
        Assert.True(result.ProtectedUserDataBytes > 0);
        Assert.False(Directory.Exists(fixture.CacheRoot));
        var quarantine = Assert.Single(new QuarantineRepository(fixture.Factory).ListByGame("game-1"));
        Assert.True(File.Exists(Path.Combine(quarantine.QuarantinePath, "save", "slot1.sav")));
        Assert.True(File.Exists(Path.Combine(quarantine.QuarantinePath, "user-note.txt")));
        Assert.False(File.Exists(Path.Combine(quarantine.QuarantinePath, "Game.exe")));
    }

    [Fact]
    public void Lru_apply_does_not_follow_reparse_points_when_detecting_user_data()
    {
        using var fixture = TestFixture.Create(availableFreeSpaceProvider: _ => 0);
        fixture.CreateSource("Game.exe");
        fixture.CreateGameAndIndex();
        fixture.CopyIndexedOriginals();
        var externalRoot = Path.Combine(fixture.Root, "external-user-data");
        Directory.CreateDirectory(externalRoot);
        var externalFile = Path.Combine(externalRoot, "outside.sav");
        File.WriteAllText(externalFile, "outside");
        var linkPath = Path.Combine(fixture.CacheRoot, "linked-save");
        try
        {
            Directory.CreateSymbolicLink(linkPath, externalRoot);
        }
        catch
        {
            return;
        }

        fixture.Games.Update(fixture.Games.GetById("game-1")! with
        {
            CacheStatus = CacheStatus.Ready,
            CacheSizeBytes = 1024
        });

        var result = fixture.Management.ApplyLruCleanup(new CacheCleanupOptions(MaxTotalCacheBytes: 1, MinimumFreeSpaceBytes: 0), maxItems: 1);

        Assert.Empty(result.Deleted);
        Assert.True(Directory.Exists(fixture.CacheRoot));
        Assert.Equal(0, result.ProtectedUserDataBytes);
        Assert.Empty(new QuarantineRepository(fixture.Factory).ListByGame("game-1"));
        Assert.True(File.Exists(externalFile));
    }

    [Fact]
    public void Lru_apply_skips_when_source_root_is_unavailable()
    {
        using var fixture = TestFixture.Create(availableFreeSpaceProvider: _ => 0);
        fixture.CreateSource("Game.exe");
        fixture.CreateGameAndIndex();
        Directory.CreateDirectory(fixture.CacheRoot);
        File.WriteAllText(Path.Combine(fixture.CacheRoot, "Game.exe"), "exe");
        Directory.Delete(fixture.SourceRoot, recursive: true);
        fixture.Games.Update(fixture.Games.GetById("game-1")! with
        {
            CacheStatus = CacheStatus.Ready,
            CacheSizeBytes = 3
        });

        var result = fixture.Management.ApplyLruCleanup(new CacheCleanupOptions(MaxTotalCacheBytes: 1, MinimumFreeSpaceBytes: 0), maxItems: 1);

        Assert.Empty(result.Deleted);
        Assert.Empty(result.Candidates);
        Assert.True(Directory.Exists(fixture.CacheRoot));
    }

    [Fact]
    public void Lru_apply_blocks_drive_root_cache_target()
    {
        var deleteCalled = false;
        using var fixture = TestFixture.Create(
            availableFreeSpaceProvider: _ => 0,
            deleteDirectory: _ => deleteCalled = true);
        fixture.CreateSource("Game.exe");
        fixture.CreateGameAndIndex();
        var driveRoot = Path.GetPathRoot(fixture.Root)!;
        fixture.Games.Update(fixture.Games.GetById("game-1")! with
        {
            CacheRoot = driveRoot,
            CacheStatus = CacheStatus.Ready,
            CacheSizeBytes = 1024
        });

        var result = fixture.Management.ApplyLruCleanup(new CacheCleanupOptions(MaxTotalCacheBytes: 1, MinimumFreeSpaceBytes: 0), maxItems: 1);

        Assert.Empty(result.Deleted);
        Assert.Empty(result.Candidates);
        Assert.Empty(result.SkippedOrFailed);
        Assert.False(deleteCalled);
    }

    [Fact]
    public void Expired_quarantine_cleanup_respects_retention_and_retries_failures()
    {
        var failDelete = true;
        using var fixture = TestFixture.Create(
            availableFreeSpaceProvider: _ => 0,
            deleteDirectory: path =>
            {
                if (failDelete)
                {
                    failDelete = false;
                    throw new IOException("locked");
                }

                Directory.Delete(path, recursive: true);
            });
        var quarantineRoot = Path.Combine(fixture.Root, "Quarantine");
        var quarantinePath = Path.Combine(quarantineRoot, "old");
        Directory.CreateDirectory(quarantinePath);
        fixture.CreateSource("Game.exe", "data.bin");
        fixture.CreateGameAndIndex();
        fixture.CopyIndexedOriginals(quarantinePath);
        var repository = new QuarantineRepository(fixture.Factory);
        repository.Create(new QuarantineEntryRecord
        {
            QuarantineId = "q-old",
            GameId = "game-1",
            OriginalCacheRoot = fixture.CacheRoot,
            QuarantinePath = quarantinePath,
            Reason = "manual_clear",
            CreatedUtc = DateTimeOffset.UtcNow.AddDays(-31),
            SizeBytes = 4,
            FileCount = 1,
            ContainsPossibleSaveData = false
        });

        var disabled = fixture.Management.CleanupExpiredQuarantine(0);
        Assert.Equal("disabled", disabled.Status);
        Assert.True(Directory.Exists(quarantinePath));

        var failed = fixture.Management.CleanupExpiredQuarantine(30);
        Assert.Equal(1, failed.FailedCount);
        Assert.NotNull(repository.GetById("q-old"));
        Assert.True(Directory.Exists(quarantinePath));

        var cleaned = fixture.Management.CleanupExpiredQuarantine(30);
        Assert.Equal(1, cleaned.DeletedCount);
        Assert.Null(repository.GetById("q-old"));
        Assert.False(Directory.Exists(quarantinePath));
    }

    [Fact]
    public void Expired_quarantine_cleanup_never_deletes_possible_save_data_or_local_only_translations()
    {
        using var fixture = TestFixture.Create(availableFreeSpaceProvider: _ => 0);
        fixture.CreateSource("Game.exe");
        fixture.CreateGameOnly();
        var repository = new QuarantineRepository(fixture.Factory);
        var quarantineRoot = Path.Combine(fixture.Root, "Quarantine");

        var flaggedSaveDir = Path.Combine(quarantineRoot, "q-flagged-save");
        Directory.CreateDirectory(flaggedSaveDir);
        File.WriteAllText(Path.Combine(flaggedSaveDir, "body.bin"), "body");
        repository.Create(new QuarantineEntryRecord
        {
            QuarantineId = "q-flagged-save",
            GameId = "game-1",
            OriginalCacheRoot = fixture.CacheRoot,
            QuarantinePath = flaggedSaveDir,
            Reason = "manual_clear",
            CreatedUtc = DateTimeOffset.UtcNow.AddDays(-120),
            SizeBytes = 4,
            FileCount = 1,
            ContainsPossibleSaveData = true
        });

        var detectedSaveDir = Path.Combine(quarantineRoot, "q-detected-save");
        Directory.CreateDirectory(Path.Combine(detectedSaveDir, "deep"));
        File.WriteAllText(Path.Combine(detectedSaveDir, "deep", "slot1.rmmzsave"), "save-data");
        repository.Create(new QuarantineEntryRecord
        {
            QuarantineId = "q-detected-save",
            GameId = "game-1",
            OriginalCacheRoot = fixture.CacheRoot,
            QuarantinePath = detectedSaveDir,
            Reason = "manual_clear",
            CreatedUtc = DateTimeOffset.UtcNow.AddDays(-120),
            SizeBytes = 9,
            FileCount = 1,
            ContainsPossibleSaveData = false
        });

        var localTranslationDir = Path.Combine(quarantineRoot, "q-local-trans");
        Directory.CreateDirectory(localTranslationDir);
        File.WriteAllText(Path.Combine(localTranslationDir, "ManualTransFile.json"), "{\"k\":\"v\"}");
        repository.Create(new QuarantineEntryRecord
        {
            QuarantineId = "q-local-trans",
            GameId = "game-1",
            OriginalCacheRoot = fixture.CacheRoot,
            QuarantinePath = localTranslationDir,
            Reason = "manual_clear",
            CreatedUtc = DateTimeOffset.UtcNow.AddDays(-120),
            SizeBytes = 9,
            FileCount = 1,
            ContainsPossibleSaveData = false
        });

        var result = fixture.Management.CleanupExpiredQuarantine(30);
        Assert.Equal("cleaned", result.Status);
        Assert.Equal(0, result.DeletedCount);
        Assert.Equal(0, result.FailedCount);
        Assert.Equal(3, result.ScannedCount);
        Assert.Contains(result.Items, i => i.QuarantineId == "q-flagged-save" && i.Status == "protected_save_data");
        Assert.Contains(result.Items, i => i.QuarantineId == "q-detected-save" && i.Status == "protected_save_data");
        Assert.Contains(result.Items, i => i.QuarantineId == "q-local-trans" && i.Status == "protected_local_translation");
        Assert.True(Directory.Exists(flaggedSaveDir));
        Assert.True(Directory.Exists(detectedSaveDir));
        Assert.True(Directory.Exists(localTranslationDir));
        Assert.NotNull(repository.GetById("q-flagged-save"));
        Assert.NotNull(repository.GetById("q-detected-save"));
        Assert.NotNull(repository.GetById("q-local-trans"));
    }

    [Fact]
    public async Task Launch_restores_latest_quarantine_cache_without_robocopy_when_safe()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe", "data.bin");
        fixture.CreateGameAndIndex();
        await fixture.Cache.PrepareCacheAsync(new CacheRequest(Guid.NewGuid(), "game-1"));

        var cleared = fixture.Management.ClearCache(new CacheClearRequest("game-1", Force: true));
        Assert.True(cleared.Cleared);
        Assert.NotNull(cleared.QuarantineEntry);
        var quarantinePath = cleared.QuarantineEntry!.QuarantinePath;
        Assert.True(Directory.Exists(quarantinePath));
        fixture.Runner.Reset();

        var result = await fixture.Cache.PrepareCacheAsync(new CacheRequest(Guid.NewGuid(), "game-1"));

        Assert.Equal(CacheResultStatus.Success, result.Status);
        Assert.False(result.RobocopyCalled);
        Assert.Equal(0, fixture.Runner.CallCount);
        Assert.True(File.Exists(Path.Combine(fixture.CacheRoot, "Game.exe")));
        Assert.False(Directory.Exists(quarantinePath));
        var entry = new QuarantineRepository(fixture.Factory).GetById(cleared.QuarantineEntry.QuarantineId)!;
        Assert.NotNull(entry.RestoredUtc);
        var game = fixture.Games.GetById("game-1")!;
        Assert.Equal(CacheStatus.Ready, game.CacheStatus);
        Assert.Equal(1, game.CacheRevision);
    }

    [Fact]
    public void Save_profile_can_validate_backup_export_import_and_restore()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe");
        fixture.CreateGameAndIndex();
        var saveRoot = Path.Combine(fixture.CacheRoot, "save 中文");
        Directory.CreateDirectory(saveRoot);
        File.WriteAllText(Path.Combine(saveRoot, "slot1.sav"), "old");
        var service = new SaveProfileService(fixture.Factory);
        var profile = service.AddOrUpdate(new SaveProfileCreateRequest("game-1", "主存档", SaveProfileSourceType.GameRelative, "save 中文", Path.Combine(fixture.Root, "backups")));

        var validation = service.Validate(profile.SaveProfileId);
        Assert.True(validation.Exists);
        Assert.True(validation.CanRead);
        Assert.Equal(1, validation.FileCount);

        var backup = service.Backup(profile.SaveProfileId);
        Assert.True(File.Exists(backup.BackupPath));

        var exportPath = Path.Combine(fixture.Root, "export.zip");
        service.Export(profile.SaveProfileId, exportPath);
        Assert.True(File.Exists(exportPath));

        var importRoot = Path.Combine(fixture.Root, "import");
        Directory.CreateDirectory(importRoot);
        File.WriteAllText(Path.Combine(importRoot, "slot1.sav"), "new");
        var imported = service.Import(profile.SaveProfileId, importRoot);
        Assert.Equal("imported", imported.Status);
        Assert.Equal("new", File.ReadAllText(Path.Combine(saveRoot, "slot1.sav")));

        var restored = service.Restore(backup.BackupId);
        Assert.Equal("restored", restored.Status);
        Assert.Equal("old", File.ReadAllText(Path.Combine(saveRoot, "slot1.sav")));
    }

    [Fact]
    public void Save_profile_uses_shared_settings_backup_root_when_not_explicit()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe");
        fixture.CreateGameAndIndex();
        var settingsPath = Path.Combine(fixture.Root, "settings.json");
        var backupRoot = Path.Combine(fixture.Root, "configured backups");
        File.WriteAllText(settingsPath, $$"""
        {
          "schema_version": 1,
          "default_save_backup_root": "{{backupRoot.Replace("\\", "\\\\")}}"
        }
        """);
        Environment.SetEnvironmentVariable("VGC_SETTINGS_PATH", settingsPath);
        try
        {
            var service = new SaveProfileService(fixture.Factory);

            var profile = service.AddOrUpdate(new SaveProfileCreateRequest("game-1", "主存档", SaveProfileSourceType.GameRelative, "save"));

            Assert.StartsWith(backupRoot, profile.BackupRoot, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("VGC_SETTINGS_PATH", null);
        }
    }

    [Fact]
    public void Save_profile_add_is_idempotent_for_same_resolved_path()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe");
        fixture.CreateGameAndIndex();
        var service = new SaveProfileService(fixture.Factory);

        var first = service.AddOrUpdate(new SaveProfileCreateRequest("game-1", "主存档", SaveProfileSourceType.GameRelative, "save"));
        var second = service.AddOrUpdate(new SaveProfileCreateRequest("game-1", "主存档更新", SaveProfileSourceType.GameRelative, "save"));

        Assert.Equal(first.SaveProfileId, second.SaveProfileId);
        Assert.Single(service.List("game-1"));
        Assert.Equal("主存档更新", service.List("game-1")[0].DisplayName);
    }

    [Fact]
    public void Save_profile_rejects_relative_path_escape()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe");
        fixture.CreateGameAndIndex();
        var service = new SaveProfileService(fixture.Factory);

        var error = Assert.Throws<CacheException>(() =>
            service.AddOrUpdate(new SaveProfileCreateRequest("game-1", "逃逸路径", SaveProfileSourceType.GameRelative, @"..\outside")));

        Assert.Equal("save_profile_path_escape", error.Code);
        Assert.Empty(service.List("game-1"));
    }

    [Fact]
    public void Invalid_shared_settings_are_reported_and_block_database_fallback()
    {
        var root = Path.Combine(Path.GetTempPath(), "vgc-settings-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var settingsPath = Path.Combine(root, "settings.json");
        File.WriteAllText(settingsPath, "{ invalid json");
        Environment.SetEnvironmentVariable("VGC_SETTINGS_PATH", settingsPath);
        Environment.SetEnvironmentVariable("VGC_DB_PATH", null);
        try
        {
            var health = VgcSettingsStore.LoadWithDiagnostics();
            Assert.Equal(VgcSettingsHealthStatus.InvalidJson, health.Status);
            Assert.Throws<VgcSettingsException>(() => VgcSettingsStore.ResolveDatabasePath());
        }
        finally
        {
            Environment.SetEnvironmentVariable("VGC_SETTINGS_PATH", null);
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }

    private sealed class FakeRobocopyRunner : IRobocopyRunner
    {
        public int CallCount { get; private set; }
        public int NextExitCode { get; set; }
        public bool CancelNext { get; set; }
        public bool CopyBeforeReturningFailure { get; set; }

        public Task<RobocopyResult> RunAsync(
            RobocopyCommand command,
            CancellationToken cancellationToken,
            Action<RobocopyProgress>? progress = null)
        {
            CallCount++;
            if (CancelNext)
            {
                CancelNext = false;
                Directory.CreateDirectory(command.CacheRoot);
                File.WriteAllText(Path.Combine(command.CacheRoot, "Game.exe"), "par");
                return Task.FromResult(new RobocopyResult(16, Cancelled: true, []));
            }

            if (NextExitCode <= 7 || CopyBeforeReturningFailure)
            {
                CopyDirectory(command.SourceRoot, command.CacheRoot);
                var files = Directory.EnumerateFiles(command.SourceRoot, "*", SearchOption.AllDirectories).ToList();
                progress?.Invoke(new RobocopyProgress(
                    files.Sum(file => new FileInfo(file).Length),
                    files.Count,
                    files.LastOrDefault(),
                    files.Sum(file => new FileInfo(file).Length),
                    TimeSpan.FromSeconds(1)));
            }

            var exitCode = NextExitCode;
            NextExitCode = 0;
            CopyBeforeReturningFailure = false;
            return Task.FromResult(new RobocopyResult(exitCode, Cancelled: false, []));
        }

        public void Reset()
        {
            CallCount = 0;
            NextExitCode = 0;
            CancelNext = false;
            CopyBeforeReturningFailure = false;
        }

        private static void CopyDirectory(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            {
                Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, directory)));
            }
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var destination = Path.Combine(target, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }
        }
    }

    [Theory]
    [InlineData("lru")]
    [InlineData("clear")]
    [InlineData("rebuild")]
    public async Task Cleanup_protects_local_translation_before_cache_removal(string action)
    {
        using var fixture = TestFixture.Create(availableFreeSpaceProvider: _ => 0);
        fixture.CreateSource("Game.exe", "MTool挂载翻译.txt");
        fixture.CreateGameAndIndex();
        Assert.Equal(CacheResultStatus.Success, (await fixture.Cache.PrepareCacheAsync(new(Guid.NewGuid(), "game-1"))).Status);
        var translation = Path.Combine(fixture.CacheRoot, "ManualTransFile.json");
        File.WriteAllText(translation, "local translation");
        if (action == "lru")
            Assert.Single(fixture.Management.ApplyLruCleanup(new CacheCleanupOptions(MaxTotalCacheBytes: 1, MinimumFreeSpaceBytes: 0), 1).Deleted);
        else if (action == "rebuild")
        {
            var rebuild = await fixture.Management.CleanRebuildAsync("game-1");
            Assert.True(rebuild.Cleared);
            Assert.Contains("已恢复译文资产", rebuild.TranslationNotice);
        }
        else
            Assert.True(fixture.Management.ClearCache(new CacheClearRequest("game-1", Force: true)).Cleared);
        var manifest = Assert.Single(Directory.GetFiles(Path.Combine(fixture.Root, "translations"), "assets.json", SearchOption.AllDirectories));
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifest));
        Assert.Equal("ManualTransFile.json", Assert.Single(document.RootElement.GetProperty("assets").EnumerateArray())
            .GetProperty("relative_path").GetString());
        var rebuilt = await fixture.Cache.PrepareCacheAsync(new(Guid.NewGuid(), "game-1"));
        Assert.Equal(action == "rebuild" ? CacheResultStatus.CacheAlreadyReady : CacheResultStatus.Success, rebuilt.Status);
        Assert.Equal("local translation", File.ReadAllText(translation));
        if (action == "lru") Assert.Contains("已恢复译文资产", rebuilt.TranslationNotice);
    }

    [Fact]
    public async Task Translation_protection_handles_readonly_and_refuses_version_or_target_conflicts()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("Game.exe", "ManualTransFile.json");
        fixture.CreateGameAndIndex();
        Assert.Equal(CacheResultStatus.Success, (await fixture.Cache.PrepareCacheAsync(new(Guid.NewGuid(), "game-1"))).Status);
        var game = fixture.Games.GetById("game-1")!;
        var store = new CacheStore(fixture.Factory, new TranslationAssets(Path.Combine(fixture.Root, "translations")));
        var cacheFile = Path.Combine(fixture.CacheRoot, "ManualTransFile.json");
        var sourceFile = Path.Combine(fixture.SourceRoot, "ManualTransFile.json");
        store.ProtectTranslations(game);
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "translations")));
        File.WriteAllText(cacheFile, "edited");
        File.SetAttributes(cacheFile, FileAttributes.ReadOnly);
        try
        {
            store.ProtectTranslations(game);
            Assert.True(File.GetAttributes(cacheFile).HasFlag(FileAttributes.ReadOnly));
        }
        finally { File.SetAttributes(cacheFile, FileAttributes.Normal); }
        var side = Directory.CreateDirectory(Path.Combine(fixture.Root, "side-assets")).FullName;
        File.WriteAllText(Path.Combine(side, ".vgc-translation-backup-root"), "");
        store.Translations.Protect(game, store.GetFiles(game.GameId), sideRoot: side);
        Assert.Single(Directory.GetFiles(side, "assets.json", SearchOption.AllDirectories));
        Assert.Throws<IOException>(() =>
            store.Translations.Protect(game, store.GetFiles(game.GameId), sideRoot: fixture.SourceRoot));
        File.Copy(sourceFile, cacheFile, overwrite: true);
        Assert.Contains("目标冲突", store.Translations.Restore(game, store.GetFiles(game.GameId)));
        Assert.Equal(File.ReadAllText(sourceFile), File.ReadAllText(cacheFile));
        File.Delete(cacheFile);
        File.AppendAllText(Path.Combine(fixture.SourceRoot, "Game.exe"), "version change");
        Assert.Contains("来源版本未通过复核", store.RestoreTranslations(game, store.GetFiles(game.GameId)));
        fixture.IndexAgain();
        Assert.Contains("版本冲突", store.Translations.Restore(fixture.Games.GetById(game.GameId)!, store.GetFiles(game.GameId)));
        Assert.False(File.Exists(cacheFile));
        Assert.Single(Directory.GetFiles(Path.Combine(fixture.Root, "translations"), "assets.json", SearchOption.AllDirectories));
    }

    [Fact]
    public void Translation_protection_does_not_follow_linked_working_directory()
    {
        using var fixture = TestFixture.Create();
        fixture.CreateSource("bin/Game.exe");
        fixture.CreateGameAndIndex("bin/Game.exe", "bin");
        var external = Directory.CreateDirectory(Path.Combine(fixture.Root, "external")).FullName;
        File.WriteAllText(Path.Combine(external, "ManualTransFile.json"), "outside");
        Directory.CreateDirectory(fixture.CacheRoot);
        var link = Path.Combine(fixture.CacheRoot, "bin");
        if (OperatingSystem.IsWindows())
        {
            var info = new System.Diagnostics.ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
            info.ArgumentList.Add("-NoProfile");
            info.ArgumentList.Add("-Command");
            info.ArgumentList.Add("New-Item -ItemType Junction -Path $env:VGC_ASSET_TEST_LINK -Target $env:VGC_ASSET_TEST_TARGET -ErrorAction Stop | Out-Null");
            info.Environment["VGC_ASSET_TEST_LINK"] = link;
            info.Environment["VGC_ASSET_TEST_TARGET"] = external;
            using var command = System.Diagnostics.Process.Start(info)!;
            Assert.True(command.WaitForExit(5000));
            Assert.Equal(0, command.ExitCode);
        }
        else Directory.CreateSymbolicLink(link, external);
        try
        {
            var store = new CacheStore(fixture.Factory, new TranslationAssets(Path.Combine(fixture.Root, "translations")));
            store.ProtectTranslations(fixture.Games.GetById("game-1")!);
            Assert.False(Directory.Exists(Path.Combine(fixture.Root, "translations")));
            Assert.True(File.Exists(Path.Combine(external, "ManualTransFile.json")));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void Lru_keeps_locked_items_out_and_orders_cold_warm_hot()
    {
        using var fixture = TestFixture.Create();
        var now = DateTimeOffset.UtcNow;
        AddTemperatureGame(fixture, "pinned", now.AddYears(-3), 8L << 30, pinned: true);
        AddTemperatureGame(fixture, "running", now.AddYears(-3), 8L << 30, status: CacheStatus.Running);
        AddTemperatureGame(fixture, "protected", now.AddYears(-3), 8L << 30, saveBlocked: true);
        AddTemperatureGame(fixture, "active", now.AddYears(-3), 8L << 30);
        new TaskRepository(fixture.Factory).Create(new TaskRecord
        {
            GameId = "active", TaskId = "active-task", TaskType = "PrepareCache", State = TaskState.Copying
        });
        var changed = AddTemperatureGame(fixture, "translation", now.AddYears(-3), 8L << 30);
        fixture.Games.Update(changed with { CacheRevision = 0 });
        File.WriteAllText(Path.Combine(changed.CacheRoot, "ManualTransFile.json"), "local only");
        AddTemperatureGame(fixture, "hot", now.AddDays(-2), 1);
        AddTemperatureGame(fixture, "warm", now.AddDays(-14), 32);
        AddTemperatureGame(fixture, "cold", now.AddDays(-40), 100L << 30);
        var moreRecent = AddTemperatureGame(fixture, "recently-prepared", now.AddDays(-40), 120L << 30);
        fixture.Games.Update(moreRecent with { LastCacheRefreshUtc = now.AddDays(-2) });

        var plan = fixture.Management.PlanCleanup(new(1, null));
        Assert.Equal(new[] { "cold", "warm", "hot", "recently-prepared" }, plan.NewOrder);
        Assert.Equal(new[] { CacheTemperature.Cold, CacheTemperature.Warm, CacheTemperature.Hot, CacheTemperature.Hot },
            plan.Candidates.Select(candidate => candidate.Temperature));
        Assert.Equal(new[] { "active", "pinned", "protected", "running", "translation" }, plan.Locked.Select(item => item.GameId).Order());
        Assert.All(plan.Locked, item => Assert.Equal(CacheTemperature.Locked, item.Temperature));
        Assert.Contains(plan.Locked, item => item.GameId == "translation" && item.Reason.StartsWith("translation_protection_blocked:"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Lru_preview_and_apply_prefer_same_temperature_low_cost_and_preview_is_read_only(bool measured)
    {
        using var fixture = TestFixture.Create();
        var now = DateTimeOffset.UtcNow;
        AddTemperatureGame(fixture, "large-cost", now.AddDays(-50), 40L << 30, measured ? 130000 : null);
        AddTemperatureGame(fixture, "small-cost", now.AddDays(-40), 2L << 20, measured ? 2000 : null);
        if (!measured)
        {
            // Equal bytes, different file counts also contribute to the estimate.
            AddTemperatureGame(fixture, "many-files", now.AddDays(-45), 2L << 20);
            new FileEntryRepository(fixture.Factory).UpsertMany(Enumerable.Range(0, 1400).Select(number => new FileEntryRecord
            {
                GameId = "many-files", RelativePath = $"piece-{number}.dat", ModifiedUtc = now, SourceRevision = 1
            }));
        }
        var options = new CacheCleanupOptions(1, null);
        var readOnly = new SqliteConnectionFactory(new DatabaseOptions(fixture.Factory.DatabasePath, ReadOnly: true));
        var preview = new CacheManagementService(readOnly, fixture.Cache, translationAssets: new TranslationAssets(Path.Combine(fixture.Root, "translations")));
        var before = FileFingerprint(fixture.Root);
        var plan = preview.PlanCleanup(options);
        Assert.Equal(before, FileFingerprint(fixture.Root));
        var expected = measured ? new[] { "small-cost", "large-cost" } : new[] { "small-cost", "many-files", "large-cost" };
        Assert.Equal(expected, plan.NewOrder);
        Assert.Equal(expected.Reverse(), plan.PreviousOrder);
        Assert.Equal(1, plan.Candidates[0].NewRank);
        Assert.Equal(expected.Length, plan.Candidates[0].PreviousRank);
        Assert.All(plan.Candidates, item => Assert.Equal(measured ? RebuildCostBasis.Measured : RebuildCostBasis.Estimated, item.RebuildCostBasis));
        Assert.Equal("small-cost", Assert.Single(fixture.Management.ApplyLruCleanup(options, maxItems: 1).Deleted).GameId);
    }

    [Fact]
    public void Lru_does_not_offer_a_cache_with_a_live_staging_lease_in_its_parent()
    {
        using var fixture = TestFixture.Create();
        var game = AddTemperatureGame(fixture, "leased", DateTimeOffset.UtcNow.AddYears(-4), 1L << 30);
        var stage = Path.Combine(Path.GetDirectoryName(game.CacheRoot)!, CacheStaging.ArchivePrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        using var lease = CacheStaging.HoldArchiveLease(stage);
        var plan = fixture.Management.PlanCleanup(new(1, null));
        Assert.Empty(plan.Candidates);
        Assert.Equal("active_stage_lease", Assert.Single(plan.Locked).Reason);
        Assert.Empty(fixture.Management.ApplyLruCleanup(new(1, null)).Deleted);
        Assert.True(Directory.Exists(stage));
    }

    private static string[] FileFingerprint(string path) =>
        Directory.GetFiles(path, "*", SearchOption.AllDirectories)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(file =>
            {
                // WAL readers can update SQLite shared-memory read marks without changing durable data.
                if (file.EndsWith("-shm", StringComparison.Ordinal)) return file;
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return $"{file}:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream))}";
            }).ToArray();

    private static GameRecord AddTemperatureGame(TestFixture fixture, string id, DateTimeOffset activity,
        long indexedBytes, long? measured = null, bool pinned = false, bool saveBlocked = false, CacheStatus status = CacheStatus.Ready)
    {
        var source = Directory.CreateDirectory(Path.Combine(fixture.Root, "temperature-source", id)).FullName;
        var cache = Directory.CreateDirectory(Path.Combine(fixture.Root, "temperature-cache", id)).FullName;
        File.WriteAllText(Path.Combine(source, "Game.exe"), "fixture");
        File.WriteAllText(Path.Combine(cache, "Game.exe"), "fixture");
        var game = new GameRecord
        {
            GameId = id, DisplayName = id, SourceRoot = source, CacheRoot = cache, WorkingDirectory = source,
            ExecutablePath = Path.Combine(source, "Game.exe"), CacheSizeBytes = indexedBytes,
            CacheStatus = status, SourceRevision = 1, CacheRevision = 1, LastPlayedUtc = activity,
            IsPinned = pinned, PendingManualSaveBackup = saveBlocked
        };
        fixture.Games.Create(game);
        new FileEntryRepository(fixture.Factory).UpsertMany([new FileEntryRecord
        {
            GameId = id, RelativePath = "Game.exe", SizeBytes = indexedBytes, ModifiedUtc = activity,
            SourceRevision = 1, FileRole = FileRole.Executable
        }]);
        if (measured.HasValue)
            new CacheVerifier().WriteReadyMarker(new CopyPlan(id, source, cache, 1, 1, true, "fixture", 1,
                indexedBytes, "Game.exe", VerificationPolicy.Fast), measured);
        return game;
    }

    private sealed class TestFixture : IDisposable
    {
        private readonly string root;
        public string Root => root;
        public string SourceRoot { get; }
        public string CacheRoot { get; }
        public GameRepository Games { get; }
        public CacheService Cache { get; }
        public CacheManagementService Management { get; }
        public SqliteConnectionFactory Factory { get; }
        public FakeRobocopyRunner Runner { get; } = new();
        private readonly IndexingService indexing;

        private TestFixture(string root, Func<string, long>? availableFreeSpaceProvider = null, Action<string>? deleteDirectory = null)
        {
            this.root = root;
            SourceRoot = Path.Combine(root, "source 中文 空格");
            CacheRoot = Path.Combine(root, "cache 中文 空格");
            Directory.CreateDirectory(SourceRoot);
            Factory = new SqliteConnectionFactory(new DatabaseOptions(Path.Combine(root, "index.db")));
            new MigrationRunner(Factory).Initialize();
            Games = new GameRepository(Factory);
            indexing = new IndexingService(
                new IndexingStore(Factory),
                new FileSystemScanner(),
                new ManifestBuilder(),
                new IndexingOptions(Path.Combine(root, "manifests")));
            Cache = new CacheService(
                new CacheStore(Factory, new TranslationAssets(Path.Combine(root, "translations"))),
                new CopyPlanner(),
                new RobocopyCommandBuilder(Path.Combine(root, "logs")),
                Runner,
                new CacheVerifier(),
                minimumFreeSpaceBytes: 0);
            Management = new CacheManagementService(Factory, Cache, availableFreeSpaceProvider: availableFreeSpaceProvider,
                deleteDirectory: deleteDirectory, translationAssets: new TranslationAssets(Path.Combine(root, "translations")));
        }

        public static TestFixture Create(Func<string, long>? availableFreeSpaceProvider = null, Action<string>? deleteDirectory = null) =>
            new(Path.Combine(Path.GetTempPath(), "vgc-cache-tests", Guid.NewGuid().ToString("N")), availableFreeSpaceProvider, deleteDirectory);

        public void CreateSource(params string[] files)
        {
            foreach (var file in files)
            {
                var path = Path.Combine(SourceRoot, file);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, file);
            }
        }

        public void CopyIndexedOriginals(string? destination = null, bool withHash = false)
        {
            var entries = new FileEntryRepository(Factory);
            foreach (var row in entries.ListByGame("game-1"))
            {
                var original = Path.Combine(SourceRoot, row.RelativePath);
                var target = Path.Combine(destination ?? CacheRoot, row.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(original, target);
                Assert.Null(row.FullHash);
                Assert.Null(row.QuickHash);
                if (withHash)
                {
                    var hash = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(original));
                    entries.UpsertMany([row with { FullHash = Convert.ToHexString(hash) }]);
                }
            }
            var game = Games.GetById("game-1")!;
            Games.Update(game with { CacheRevision = game.SourceRevision });
        }

        public void CreateGameAndIndex(string executableRelativePath = "Game.exe", string? workingRelativePath = null)
        {
            CreateGameOnly(executableRelativePath, workingRelativePath);
            var result = indexing.IndexGame("game-1");
            Assert.True(result.Status is ManifestStatus.Complete or ManifestStatus.CompleteWithWarnings);
        }

        public void CreateGameOnly(string executableRelativePath = "Game.exe", string? workingRelativePath = null)
        {
            Games.Create(new GameRecord
            {
                GameId = "game-1",
                DisplayName = "game-1",
                SourceRoot = SourceRoot,
                CacheRoot = CacheRoot,
                ExecutablePath = Path.Combine(SourceRoot, executableRelativePath),
                WorkingDirectory = workingRelativePath is null ? SourceRoot : Path.Combine(SourceRoot, workingRelativePath)
            });
        }

        public void IndexAgain()
        {
            var result = indexing.IndexGame("game-1");
            Assert.True(result.Status is ManifestStatus.Complete or ManifestStatus.CompleteWithWarnings);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }
}


