using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using VniteGameCache.Persistence;

namespace VniteGameCache.Agent.Tests;

public sealed class ReadOnlyCommandsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vgc-readonly-cli-" + Guid.NewGuid().ToString("N"));

    public ReadOnlyCommandsTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                var attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                }
            }
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Read_only_cli_commands_succeed_on_readonly_db_without_modifying_file_or_creating_wal()
    {
        var dbPath = Path.Combine(_root, "readonly.db");
        var libRoot = Path.Combine(_root, "library");
        var cacheRoot = Path.Combine(_root, "cache");
        Directory.CreateDirectory(libRoot);
        Directory.CreateDirectory(cacheRoot);

        var factory = new SqliteConnectionFactory(new DatabaseOptions(dbPath));
        new MigrationRunner(factory).Initialize();
        var gameId = Guid.NewGuid().ToString("D");
        var gameCache = Path.Combine(cacheRoot, gameId);
        Directory.CreateDirectory(gameCache);
        new GameRepository(factory).Create(new GameRecord
        {
            GameId = gameId,
            DisplayName = "ReadOnly Test",
            SourceRoot = Path.Combine(libRoot, "Sample"),
            CacheRoot = gameCache,
            ExecutablePath = Path.Combine(libRoot, "Sample", "Game.exe"),
            WorkingDirectory = Path.Combine(libRoot, "Sample"),
            CacheStatus = CacheStatus.Running
        });
        new TaskRepository(factory).Create(new TaskRecord
        {
            TaskId = "stale-task-1",
            GameId = gameId,
            TaskType = "PrepareCache",
            State = TaskState.Copying,
            StartedUtc = DateTimeOffset.UtcNow.AddDays(-2)
        });
        using (var cleanupConn = factory.OpenConnection())
        using (var cmd = cleanupConn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode = DELETE;";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        Assert.False(File.Exists(dbPath + "-wal"));
        Assert.False(File.Exists(dbPath + "-shm"));

        var hashBefore = Sha256(dbPath);
        File.SetAttributes(dbPath, File.GetAttributes(dbPath) | FileAttributes.ReadOnly);

        Assert.Equal(0, await RunAgentCliAsync("game-list", "--db-path", dbPath));
        Assert.Equal(0, await RunAgentCliAsync("library-dry-run", "--library-root", libRoot, "--cache-root", cacheRoot, "--db-path", dbPath));
        Assert.Equal(0, await RunAgentCliAsync("save-profile-list", "--game-id", gameId, "--db-path", dbPath));
        Assert.Equal(0, await RunAgentCliAsync("runtime-sessions", "--db-path", dbPath));
        Assert.Equal(0, await RunAgentCliAsync("cache-lru-suggest", "--db-path", dbPath, "--max-cache-mb", "1"));

        Assert.Equal(hashBefore, Sha256(dbPath));
        Assert.False(File.Exists(dbPath + "-wal"));
        Assert.False(File.Exists(dbPath + "-shm"));

        // Verify stale task was not mutated to Interrupted by any read-only command.
        var readFactory = new SqliteConnectionFactory(new DatabaseOptions(dbPath, ReadOnly: true));
        var task = new TaskRepository(readFactory).GetById("stale-task-1");
        Assert.NotNull(task);
        Assert.Equal(TaskState.Copying, task.State);
    }

    [Fact]
    public async Task BackgroundPrepareHonorsWrapperMutexBeforeOpeningDatabase()
    {
        var id = Guid.NewGuid().ToString("D");
        var path = Path.Combine(_root, "must-not-exist.db");
        using var lease = VniteGameCache.Contracts.RuntimeGameLock.TryAcquire(id);
        Assert.NotNull(lease);
        Assert.Equal(20, await RunAgentCliAsync("prepare-cache","--game-id",id,"--db-path",path));
        Assert.False(File.Exists(path));
    }

    private static async Task<int> RunAgentCliAsync(params string[] args)
    {
        var agentDll = typeof(AgentProgram).Assembly.Location;
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(agentDll);
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dotnet agent");
        _ = await process.StandardOutput.ReadToEndAsync();
        _ = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    private static string Sha256(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}
