using Microsoft.Data.Sqlite;
using VniteGameCache.Caching;
using VniteGameCache.Persistence;

namespace VniteGameCache.Caching.Tests;

public sealed class PinRetentionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vgc-pin-retention-{Guid.NewGuid():N}");

    [Fact]
    public void Temporary_pin_protects_game_before_expiry_and_releases_after_expiry()
    {
        var source = Path.Combine(_root, "src");
        var cache = Path.Combine(_root, "cache");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(cache);
        File.WriteAllText(Path.Combine(source, "Game.exe"), "exe");
        File.WriteAllText(Path.Combine(cache, "Game.exe"), "exe");

        var dbPath = Path.Combine(_root, "vgc.db");
        var pinStorePath = Path.Combine(_root, "config", "pin-retention.json");
        var factory = new SqliteConnectionFactory(new DatabaseOptions(dbPath));
        new MigrationRunner(factory).Initialize();
        var repo = new GameRepository(factory);
        var now = new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

        var game = new GameRecord
        {
            GameId = "pin-game-1",
            DisplayName = "Pin Game",
            SourceRoot = source,
            CacheRoot = cache,
            ExecutablePath = Path.Combine(source, "Game.exe"),
            WorkingDirectory = source,
            CacheStatus = CacheStatus.Ready,
            SourceRevision = 1,
            CacheRevision = 1,
            CacheSizeBytes = 1024,
            LastPlayedUtc = now.AddDays(-40)
        };
        repo.Create(game);
        new FileEntryRepository(factory).ReplaceForGame(game.GameId,
        [
            new FileEntryRecord
            {
                GameId = game.GameId,
                RelativePath = "Game.exe",
                SizeBytes = 3,
                ModifiedUtc = now,
                FileRole = FileRole.Executable,
                SourceRevision = 1,
                CacheRevision = 1
            }
        ]);

        // 7-day temporary pin
        var expires7 = PinRetentionStore.SetTemporary(repo, game.GameId, TimeSpan.FromDays(7), now, pinStorePath);
        Assert.Equal(now.AddDays(7), expires7);
        Assert.False(repo.GetById(game.GameId)!.IsPinned);

        var statusBefore = PinRetentionStore.GetStatus(repo.GetById(game.GameId)!, now.AddDays(6), storePath: pinStorePath);
        Assert.True(statusBefore.IsProtected);
        Assert.False(statusBefore.IsPermanent);
        Assert.StartsWith("保留至 ", statusBefore.DisplayLabel);

        // Before expiry: locked out of LRU candidates
        var beforeService = CreateManagementService(factory, pinStorePath, () => now.AddDays(6));
        var beforePlan = beforeService.PlanCleanup(new CacheCleanupOptions(MaxTotalCacheBytes: 1, MinimumFreeSpaceBytes: 0));
        Assert.Empty(beforePlan.Candidates);
        Assert.Contains(beforePlan.Locked, item => item.GameId == game.GameId && item.Reason == "pinned_temporary");

        // After expiry (7d + 1m): automatically released into LRU candidates
        var afterService = CreateManagementService(factory, pinStorePath, () => now.AddDays(7).AddMinutes(1));
        var afterPlan = afterService.PlanCleanup(new CacheCleanupOptions(MaxTotalCacheBytes: 1, MinimumFreeSpaceBytes: 0));
        Assert.Contains(afterPlan.Candidates, item => item.GameId == game.GameId);
        Assert.DoesNotContain(afterPlan.Locked, item => item.GameId == game.GameId);

        // 30-day temporary pin -> permanent pin -> unpin transitions
        PinRetentionStore.SetTemporary(repo, game.GameId, TimeSpan.FromDays(30), now, pinStorePath);
        Assert.True(PinRetentionStore.IsTemporarilyPinned(pinStorePath, game.GameId, now.AddDays(29)));
        Assert.False(PinRetentionStore.IsTemporarilyPinned(pinStorePath, game.GameId, now.AddDays(31)));

        PinRetentionStore.SetPermanent(repo, game.GameId, now, pinStorePath);
        var permanentGame = repo.GetById(game.GameId)!;
        Assert.True(permanentGame.IsPinned);
        Assert.Equal("永久固定", PinRetentionStore.GetStatus(permanentGame, now.AddYears(5), storePath: pinStorePath).DisplayLabel);

        var permanentService = CreateManagementService(factory, pinStorePath, () => now.AddYears(5));
        var permanentPlan = permanentService.PlanCleanup(new CacheCleanupOptions(MaxTotalCacheBytes: 1, MinimumFreeSpaceBytes: 0));
        Assert.Empty(permanentPlan.Candidates);
        Assert.Contains(permanentPlan.Locked, item => item.GameId == game.GameId && item.Reason == "pinned");

        PinRetentionStore.Unpin(repo, game.GameId, now, pinStorePath);
        var unpinnedGame = repo.GetById(game.GameId)!;
        Assert.False(unpinnedGame.IsPinned);
        Assert.False(PinRetentionStore.GetStatus(unpinnedGame, now, storePath: pinStorePath).IsProtected);
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("{}")]
    [InlineData("{\"expirations\":null}")]
    public void Invalid_pin_store_blocks_cleanup_and_all_mutations(string invalid)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "pin-retention.json");
        var factory = new SqliteConnectionFactory(new DatabaseOptions(Path.Combine(_root, "test.db")));
        new MigrationRunner(factory).Initialize();
        var repo = new GameRepository(factory);
        var now = DateTimeOffset.UtcNow;
        repo.Create(new GameRecord
        {
            GameId = "test", DisplayName = "Test", CacheStatus = CacheStatus.Ready,
            SourceRoot = _root, CacheRoot = _root, WorkingDirectory = _root, ExecutablePath = "Test.exe"
        });
        Assert.Empty(PinRetentionStore.ReadActiveExpirations(now, path));
        File.WriteAllText(path, invalid);
        var plan = CreateManagementService(factory, path, () => now).PlanCleanup(new CacheCleanupOptions(1, 0));
        Assert.Empty(plan.Candidates);
        Assert.Equal("pin_retention_unreadable", Assert.Single(plan.Locked).Reason);
        Assert.Throws<IOException>(() => PinRetentionStore.SetPermanent(repo, "test", now, path));
        Assert.False(repo.GetById("test")!.IsPinned);
        repo.UpdatePinned("test", true, now);
        Assert.Throws<IOException>(() => PinRetentionStore.SetTemporary(repo, "test", TimeSpan.FromDays(7), now, path));
        Assert.Throws<IOException>(() => PinRetentionStore.Unpin(repo, "test", now, path));
        Assert.Throws<IOException>(() => PinRetentionStore.PruneExpired(now, path));
        Assert.True(repo.GetById("test")!.IsPinned);
        Assert.Equal(invalid, File.ReadAllText(path));
    }

    private CacheManagementService CreateManagementService(SqliteConnectionFactory factory, string pinStorePath, Func<DateTimeOffset> clock)
    {
        var cacheService = new CacheService(
            new CacheStore(factory),
            new CopyPlanner(),
            new RobocopyCommandBuilder(Path.Combine(_root, "logs")),
            new RobocopyRunner(),
            new CacheVerifier(),
            0);
        return new CacheManagementService(
            factory,
            cacheService,
            protectConfigFiles: false,
            availableFreeSpaceProvider: _ => 1024L * 1024 * 1024,
            pinRetentionPath: pinStorePath,
            clock: clock);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
