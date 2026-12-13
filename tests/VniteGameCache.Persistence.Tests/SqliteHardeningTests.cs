using Microsoft.Data.Sqlite;
using VniteGameCache.Persistence;

namespace VniteGameCache.Persistence.Tests;

public sealed class SqliteHardeningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vgc-sqlite-hardening-" + Guid.NewGuid().ToString("N"));

    public SqliteHardeningTests()
    {
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public void CachePreparationCannotClobberRunning()
    {
        var factory = new SqliteConnectionFactory(new DatabaseOptions(Path.Combine(_root,"race.db")));
        new MigrationRunner(factory).Initialize();
        var games = new GameRepository(factory);
        games.Create(SampleGame("race","Test") with { CacheStatus = CacheStatus.Running });
        Assert.Throws<PersistenceException>(() => games.UpdateCacheState("race",CacheStatus.Ready,null,null,null,null,null,null,DateTimeOffset.UtcNow));
        Assert.Equal(CacheStatus.Running, games.GetById("race")!.CacheStatus);
    }

    [Fact]
    public void ActiveWriterAndWalOnlyCommitSurviveFailedRestore()
    {
        var path = Path.Combine(_root,"active.db");
        var snapshot = Path.Combine(_root,"before.db");
        var factory = new SqliteConnectionFactory(new DatabaseOptions(path));
        new MigrationRunner(factory).Initialize();
        var games = new GameRepository(factory);
        games.Create(SampleGame("first","First"));
        SqliteMaintenance.BackupOnline(path,snapshot);
        using var writer = factory.OpenConnection();
        using var command = writer.CreateCommand();
        command.CommandText = "PRAGMA wal_autocheckpoint=0; UPDATE games SET display_name='Committed'; BEGIN IMMEDIATE;";
        command.ExecuteNonQuery();
        Assert.True(new FileInfo(path+"-wal").Length > 32);
        Assert.Throws<SqliteException>(() => SqliteMaintenance.RestoreAtomic(snapshot,path));
        command.CommandText = "ROLLBACK";
        command.ExecuteNonQuery();
        Assert.Equal("Committed",games.GetById("first")!.DisplayName);
    }

    [Fact]
    public void UnrelatedDatabaseCannotReplaceVgc()
    {
        var path = Path.Combine(_root, "real.db");
        var wrong = Path.Combine(_root, "other.db");
        var factory = new SqliteConnectionFactory(new DatabaseOptions(path));
        new MigrationRunner(factory).Initialize();
        var games = new GameRepository(factory);
        games.Create(SampleGame("stay","Keep"));
        using (var other = new SqliteConnection($"Data Source={wrong};Pooling=False"))
        {
            other.Open();
            using var command = other.CreateCommand();
            command.CommandText = "CREATE TABLE unrelated(x)";
            command.ExecuteNonQuery();
        }
        Assert.Throws<SqliteException>(() => SqliteMaintenance.RestoreAtomic(wrong,path));
        Assert.Equal("Keep",games.GetById("stay")!.DisplayName);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void ReadWrite_connection_uses_private_cache_mode()
    {
        var dbPath = Path.Combine(_root, "private-cache.db");
        var factory = new SqliteConnectionFactory(new DatabaseOptions(dbPath, BusyTimeoutMilliseconds: 1500));
        using var connection = factory.OpenConnection();
        var builder = new SqliteConnectionStringBuilder(connection.ConnectionString);
        Assert.Equal(SqliteCacheMode.Private, builder.Cache);
        Assert.Equal(2, connection.DefaultTimeout);
    }

    [Fact]
    public void BackupOnline_captures_uncheckpointed_wal_transactions_into_standalone_db()
    {
        var dbPath = Path.Combine(_root, "live.db");
        var backupPath = Path.Combine(_root, "backup.db");
        var factory = new SqliteConnectionFactory(new DatabaseOptions(dbPath));
        new MigrationRunner(factory).Initialize();

        var games = new GameRepository(factory);
        games.Create(SampleGame("g-1", "Initial Title"));

        // Hold an open reader connection so WAL stays uncheckpointed while writing another row.
        using (var readerConn = factory.OpenConnection())
        using (var readCmd = readerConn.CreateCommand())
        {
            readCmd.CommandText = "BEGIN DEFERRED; SELECT COUNT(*) FROM games;";
            _ = readCmd.ExecuteScalar();

            games.Create(SampleGame("g-2", "WAL Only Title"));
            SqliteMaintenance.BackupOnline(dbPath, backupPath);

            readCmd.CommandText = "COMMIT;";
            readCmd.ExecuteNonQuery();
        }

        // Verify backup is standalone (no -wal/-shm needed) and contains both rows.
        Assert.False(File.Exists(backupPath + "-wal"));
        Assert.False(File.Exists(backupPath + "-shm"));
        var backupFactory = new SqliteConnectionFactory(new DatabaseOptions(backupPath, ReadOnly: true));
        var restoredGames = new GameRepository(backupFactory).List();
        Assert.Equal(2, restoredGames.Count);
        Assert.Contains(restoredGames, g => g.GameId == "g-2" && g.DisplayName == "WAL Only Title");
    }

    [Fact]
    public void RestoreAtomic_clears_pools_removes_stale_wal_and_restores_clean_state()
    {
        var dbPath = Path.Combine(_root, "target.db");
        var backupPath = Path.Combine(_root, "snapshot.db");
        var factory = new SqliteConnectionFactory(new DatabaseOptions(dbPath));
        new MigrationRunner(factory).Initialize();

        var games = new GameRepository(factory);
        games.Create(SampleGame("g-1", "Before"));
        SqliteMaintenance.BackupOnline(dbPath, backupPath);

        games.Create(SampleGame("g-2", "After"));
        Assert.Equal(2, games.List().Count);

        var rolledBack = false;
        Assert.Throws<IOException>(() => SqliteMaintenance.RestoreAtomic(backupPath, dbPath,
            () => throw new IOException("config failure"), () => rolledBack = true));
        Assert.True(rolledBack);
        Assert.Equal(2, games.List().Count);
        SqliteMaintenance.RestoreAtomic(backupPath, dbPath);

        Assert.False(File.Exists(dbPath + "-wal"));
        var afterRestore = new GameRepository(new SqliteConnectionFactory(new DatabaseOptions(dbPath, ReadOnly: true))).List();
        var only = Assert.Single(afterRestore);
        Assert.Equal("g-1", only.GameId);
    }

    [Fact]
    public void Partial_updates_do_not_clobber_unrelated_columns()
    {
        var dbPath = Path.Combine(_root, "partial.db");
        var factory = new SqliteConnectionFactory(new DatabaseOptions(dbPath));
        new MigrationRunner(factory).Initialize();
        var games = new GameRepository(factory);
        games.Create(SampleGame("g-1", "Game One"));

        var now = DateTimeOffset.UtcNow;
        games.UpdateManagementIntent("g-1", ManagementIntent.Suspended, now);
        games.UpdateLaunchModeOverride("g-1", GameLaunchModeOverride.MTool, now.AddSeconds(1));
        games.UpdateCacheState(
            "g-1",
            CacheStatus.Ready,
            cacheRevision: 3,
            cacheSizeBytes: 123456,
            lastCacheRefreshUtc: now.AddSeconds(2),
            lastPlayedUtc: now.AddSeconds(3),
            containsPossibleSaveData: true,
            pendingManualSaveBackup: null,
            updatedUtc: now.AddSeconds(3));

        var loaded = games.GetById("g-1");
        Assert.NotNull(loaded);
        Assert.Equal(ManagementIntent.Suspended, loaded.ManagementIntent);
        Assert.Equal(GameLaunchModeOverride.MTool, loaded.LaunchModeOverride);
        Assert.Equal(CacheStatus.Ready, loaded.CacheStatus);
        Assert.Equal(3, loaded.CacheRevision);
        Assert.Equal(123456, loaded.CacheSizeBytes);
        Assert.True(loaded.ContainsPossibleSaveData);
        Assert.NotNull(loaded.LastPlayedUtc);
    }

    [Fact]
    public async Task Concurrent_connection_opens_and_writes_do_not_hit_busy_on_wal_pragma()
    {
        var dbPath = Path.Combine(_root, "concurrent-open.db");
        var factory = new SqliteConnectionFactory(new DatabaseOptions(dbPath, BusyTimeoutMilliseconds: 5000));
        new MigrationRunner(factory).Initialize();

        var tasks = Enumerable.Range(0, 16).Select(i => Task.Run(() =>
        {
            var localFactory = new SqliteConnectionFactory(new DatabaseOptions(dbPath, BusyTimeoutMilliseconds: 5000));
            var repo = new GameRepository(localFactory);
            repo.Create(SampleGame($"concurrent-{i}", $"Game {i}"));
        })).ToArray();

        await Task.WhenAll(tasks);
        Assert.Equal(16, new GameRepository(factory).List().Count);
    }

    private static GameRecord SampleGame(string id, string title) => new()
    {
        GameId = id,
        DisplayName = title,
        SourceRoot = @"G:\Games\" + id,
        CacheRoot = @"E:\Cache\" + id,
        ExecutablePath = @"G:\Games\" + id + @"\Game.exe",
        WorkingDirectory = @"G:\Games\" + id
    };
}
