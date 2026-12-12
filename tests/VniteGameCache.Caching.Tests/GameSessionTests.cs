using VniteGameCache.Caching;
using VniteGameCache.Persistence;

namespace VniteGameCache.Caching.Tests;

public sealed class GameSessionTests
{
    [Fact]
    public void Delayed_stop_never_signals_replacement_session()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "session.db");
        var factory = new SqliteConnectionFactory(new DatabaseOptions(path));
        new MigrationRunner(factory).Initialize();
        new GameRepository(factory).Create(new GameRecord
        {
            GameId = "fixture", DisplayName = "Fixture", SourceRoot = "source", CacheRoot = "cache",
            WorkingDirectory = "source", ExecutablePath = "test.exe"
        });
        var repo = new WrapperRuntimeRepository(factory);
        var session = new WrapperRuntimeSession("fixture", Guid.NewGuid().ToString(), 123, DateTimeOffset.UtcNow);
        var service = new GameSessions(factory);
        Assert.True(repo.Start(session));
        var old = service.GetSessionStatus("fixture")!;
        Assert.True(repo.Start(session with { SessionId = Guid.NewGuid().ToString() }));
        Assert.False(service.StopSession(old));
        Assert.NotEqual(old.SessionId, service.GetSessionStatus("fixture")!.SessionId);
        Assert.Null(service.GetLaunchReceipt("fixture"));
    }
}
