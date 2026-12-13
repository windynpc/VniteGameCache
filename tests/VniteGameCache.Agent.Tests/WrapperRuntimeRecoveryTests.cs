using Microsoft.Data.Sqlite;
using VniteGameCache.Agent;
using VniteGameCache.Caching;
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
        var history = new LaunchHistoryRepository(factory);
        var pending = new LaunchReceipt("SSD 缓存命中 → 降级为直接启动 → 等待退出 → 译文已恢复",
            "测试降级原因", null);
        history.Record("game", Guid.Parse(replacement.SessionId), replacement.WrapperStartedUtc,
            "Direct", null, null, pending);
        var readable = new GameSessions(new SqliteConnectionFactory(new DatabaseOptions(databasePath, ReadOnly: true)));
        Assert.Equal(pending, readable.GetLaunchReceipt("game"));

        Assert.True(WrapperRuntimeRecovery.TryRecover(sessions, replacement, _ => WrapperProcessState.Stopped));
        Assert.False(WrapperRuntimeRecovery.TryRecover(sessions, replacement, _ => WrapperProcessState.Stopped));
        Assert.Equal(CacheStatus.Ready, games.GetById("game")!.CacheStatus);
        var final = pending with
        {
            Line = "SSD 缓存命中 → 降级为直接启动 → 已停止并恢复 Ready → 译文已恢复",
            ExitStatus = VniteGameCache.Contracts.SessionExitStatus.ExternallyStopped
        };
        Assert.Equal(final, readable.GetLaunchReceipt("game"));
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT completed_utc, exit_code, json_extract(agent_result_json, '$.launchReceipt.Line')
            FROM launch_sessions WHERE launch_session_id = $id;
            """;
        command.Parameters.AddWithValue("$id", replacement.SessionId);
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.False(reader.IsDBNull(0));
        Assert.True(reader.IsDBNull(1));
        Assert.Equal(final.Line, reader.GetString(2));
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
