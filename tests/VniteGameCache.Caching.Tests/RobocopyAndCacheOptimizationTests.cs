using Microsoft.Data.Sqlite;
using VniteGameCache.Caching;
using VniteGameCache.Persistence;

namespace VniteGameCache.Caching.Tests;

public sealed class RobocopyAndCacheOptimizationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vgc-cache-opt-{Guid.NewGuid():N}");

    [Fact]
    public void RobocopyRunner_caps_in_memory_output_to_tail_lines()
    {
        var buffer = new Queue<string>();
        for (var i = 1; i <= 2500; i++)
        {
            RobocopyRunner.AppendBoundedLine(buffer, $"line-{i}", 2000);
        }

        Assert.Equal(2000, buffer.Count);
        Assert.Equal("line-501", buffer.Peek());
        Assert.Equal("line-2500", buffer.Last());
    }

    [Fact]
    public void RobocopyCommandBuilder_keeps_Z_by_default_and_omits_Z_when_env_set()
    {
        var builder = new RobocopyCommandBuilder(Path.Combine(_root, "logs"));
        var plan = new CopyPlan("g1", Path.Combine(_root, "src"), Path.Combine(_root, "cache"), 1, 0, true, "test", 1, 10, "Game.exe", VerificationPolicy.Fast);
        var previous = Environment.GetEnvironmentVariable("VGC_ROBOCOPY_NO_Z");
        try
        {
            Environment.SetEnvironmentVariable("VGC_ROBOCOPY_NO_Z", null);
            var defaultCmd = builder.Build(plan, Guid.NewGuid());
            Assert.Contains("/Z", defaultCmd.Arguments);

            Environment.SetEnvironmentVariable("VGC_ROBOCOPY_NO_Z", "1");
            var noZCmd = builder.Build(plan, Guid.NewGuid());
            Assert.DoesNotContain("/Z", noZCmd.Arguments);
        }
        finally
        {
            Environment.SetEnvironmentVariable("VGC_ROBOCOPY_NO_Z", previous);
        }
    }

    [Fact]
    public async Task CacheService_reuses_preloaded_file_entries_without_second_db_query()
    {
        var source = Path.Combine(_root, "src");
        var cache = Path.Combine(_root, "cache");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(cache);
        File.WriteAllText(Path.Combine(cache, "Game.exe"), "exe");

        var dbPath = Path.Combine(_root, "vgc.db");
        var factory = new SqliteConnectionFactory(new DatabaseOptions(dbPath));
        new MigrationRunner(factory).Initialize();
        var game = new GameRecord
        {
            GameId = "preload-test",
            DisplayName = "Preload",
            SourceRoot = source,
            CacheRoot = cache,
            ExecutablePath = Path.Combine(source, "Game.exe"),
            WorkingDirectory = source,
            CacheStatus = CacheStatus.Ready,
            SourceRevision = 1,
            CacheRevision = 1
        };
        new GameRepository(factory).Create(game);

        // Intentionally leave file_entries table EMPTY in SQLite, but pass PreloadedFiles in CacheRequest.
        var preloaded = new[]
        {
            new FileEntryRecord
            {
                GameId = game.GameId,
                RelativePath = "Game.exe",
                SizeBytes = 3,
                ModifiedUtc = DateTimeOffset.UtcNow,
                FileRole = FileRole.Executable,
                SourceRevision = 1,
                CacheRevision = 1
            }
        };

        var service = new CacheService(
            new CacheStore(factory),
            new CopyPlanner(),
            new RobocopyCommandBuilder(Path.Combine(_root, "logs")),
            new RobocopyRunner(),
            new CacheVerifier(),
            0);

        var result = await service.PrepareCacheAsync(
            new CacheRequest(Guid.NewGuid(), game.GameId, PreloadedFiles: preloaded));

        Assert.Equal(CacheResultStatus.CacheAlreadyReady, result.Status);
        Assert.Equal(1, result.Plan!.EstimatedFileCount);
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
