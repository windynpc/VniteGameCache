using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.Agent.Tests;

public sealed class PlayniteProtocolTests
{
    [Fact]
    public async Task Bindings_share_game_and_stop_targets_only_current_session()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "vgc-playnite-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var db = Path.Combine(root, "test.db");
            var factory = new SqliteConnectionFactory(new DatabaseOptions(db));
            new MigrationRunner(factory).Initialize();
            var games = new GameRepository(factory);
            var id = Guid.NewGuid().ToString();
            var vniteId = Guid.NewGuid().ToString();
            var instance = Guid.NewGuid().ToString();
            var external = Guid.NewGuid().ToString();
            var cache = Path.Combine(root, "cache");
            games.Create(new GameRecord
            {
                GameId = id, VniteGameId = vniteId, DisplayName = "Test game",
                CacheRoot = cache, SourceRoot = root, WorkingDirectory = root,
                ExecutablePath = Path.Combine(root, "Game.exe"), ArgumentsJson = "[]"
            });
            Task<int> Call(string action, params string[] options) => AgentProgram.MainAsync(
                ["playnite", action, "--db-path", db, "--instance", instance, "--external", external, .. options]);

            Assert.Equal(0, await Call("bind", "--internal", id));
            Assert.Equal(cache, WrapperGameResolver.Resolve(games, external,
                new(Frontend: "playnite", Instance: instance)).CacheRoot);
            Assert.Equal(id, WrapperGameResolver.Resolve(games, vniteId, new(Frontend: "vnite")).GameId);
            Assert.Equal(0, await Call("mode", "--mode", "MTool"));
            Assert.Equal(GameLaunchModeOverride.MTool, games.GetById(id)!.LaunchModeOverride);
            var sessions = new WrapperRuntimeRepository(factory);
            var old = Guid.NewGuid();
            var current = Guid.NewGuid();
            using var oldSignal = new EventWaitHandle(false, EventResetMode.AutoReset, SessionSignal.Name(old));
            using var signal = new EventWaitHandle(false, EventResetMode.AutoReset, SessionSignal.Name(current));
            var original = new WrapperRuntimeSession(id, old.ToString(), 123, DateTimeOffset.UtcNow);
            var next = original with { SessionId = current.ToString(), WrapperPid = 456 };
            Assert.True(sessions.Start(original));
            Assert.True(sessions.Complete(original));
            Assert.True(sessions.Start(next));
            Assert.Equal(3, await Call("status", "--internal", id, "--pid", "123"));
            Assert.Equal(3, await Call("stop", "--internal", id, "--session", old.ToString()));
            Assert.False(oldSignal.WaitOne(0));
            Assert.False(signal.WaitOne(0));
            Assert.Equal(0, await Call("stop", "--internal", id, "--session", current.ToString()));
            Assert.True(signal.WaitOne(0));
            Assert.True(sessions.Complete(next));
            Assert.Equal(0, await Call("unbind"));
            Assert.Null(games.FindBinding("playnite", instance, external));
            Assert.Equal(vniteId, games.GetById(id)!.VniteGameId);
            Assert.Equal(cache, WrapperGameResolver.Resolve(games, id, new(Frontend: "standalone")).CacheRoot);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }
}
