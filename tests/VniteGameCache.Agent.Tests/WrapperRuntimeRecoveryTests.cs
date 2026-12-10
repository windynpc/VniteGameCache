using Microsoft.Data.Sqlite;
using VniteGameCache.Agent;
using VniteGameCache.Persistence;

namespace VniteGameCache.Agent.Tests;

public sealed class WrapperRuntimeRecoveryTests : IDisposable
{
    private readonly string databasePath = Path.Combine(Path.GetTempPath(), $"vgc-runtime-{Guid.NewGuid():N}.db");

    [Fact]
    public void Recover_only_completes_a_stopped_current_session_and_is_idempotent()
    {
        var factory = new SqliteConnectionFactory(new DatabaseOptions(databasePath));
        new MigrationRunner(factory).Initialize();
        var games = new GameRepository(factory);
        games.Create(new GameRecord
        {
            GameId = "game", DisplayName = "Fixture", SourceRoot = "source", CacheRoot = "cache",
            ExecutablePath = "game.exe", WorkingDirectory = "cache", CacheStatus = CacheStatus.Ready
        });
        var sessions = new WrapperRuntimeRepository(factory);
        var old = new WrapperRuntimeSession("game", Guid.NewGuid().ToString(), 101, DateTimeOffset.UtcNow);
        var replacement = new WrapperRuntimeSession("game", Guid.NewGuid().ToString(), 102, old.WrapperStartedUtc.AddSeconds(1));
        Assert.True(sessions.Start(old));
        Assert.False(WrapperRuntimeRecovery.TryRecover(sessions, old, _ => WrapperProcessState.Running));
        Assert.False(WrapperRuntimeRecovery.TryRecover(sessions, old, _ => WrapperProcessState.Unknown));
        Assert.Equal(CacheStatus.Running, games.GetById("game")!.CacheStatus);

        Assert.False(WrapperRuntimeRecovery.TryRecover(sessions, old, _ =>
        {
            Assert.True(sessions.Start(replacement)); // new launch between the probe and the CAS
            return WrapperProcessState.Stopped;
        }));
        Assert.False(sessions.Complete(old)); // delayed normal exit from the previous Wrapper
        Assert.Equal(replacement, Assert.Single(sessions.ListRunning("game")));
        Assert.Equal(CacheStatus.Running, games.GetById("game")!.CacheStatus);
        Assert.True(WrapperRuntimeRecovery.TryRecover(sessions, replacement, _ => WrapperProcessState.Stopped));
        Assert.False(WrapperRuntimeRecovery.TryRecover(sessions, replacement, _ => WrapperProcessState.Stopped));
        Assert.Equal(CacheStatus.Ready, games.GetById("game")!.CacheStatus);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var filename in new[] { databasePath, databasePath + "-wal", databasePath + "-shm" })
        {
            File.Delete(filename);
        }
    }
}
