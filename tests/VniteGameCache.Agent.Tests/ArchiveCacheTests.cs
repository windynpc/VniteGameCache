using System.IO.Compression;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using VniteGameCache.Agent;
using VniteGameCache.Caching;
using VniteGameCache.LibraryImport;
using VniteGameCache.Persistence;

namespace VniteGameCache.Agent.Tests;

public sealed class ArchiveCacheTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Archive_replacement_rolls_back_and_recovers_interrupted_rename(bool cancel)
    {
        var root = Path.Combine(Path.GetTempPath(), "vgc-replace-" + Guid.NewGuid().ToString("N"));
        var cache = Path.Combine(root, "cache", "game");
        Directory.CreateDirectory(Path.Combine(root, "source"));
        var archive = Path.Combine(root, "source", "sample.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        using (var output = new StreamWriter(zip.CreateEntry("Game.exe").Open())) output.Write("body");
        var game = new GameRecord { GameId = Guid.NewGuid().ToString(), CacheRoot = cache,
            SourceRoot = Path.GetDirectoryName(archive)!, DisplayName = "test", WorkingDirectory = cache,
            ExecutablePath = Path.Combine(cache, "Game.exe") };
        var info = new FileInfo(archive);
        var source = new ArchiveSourceRecord { GameId = game.GameId, ArchivePath = archive, ExecutableRelativePath = "Game.exe",
            ArchiveSizeBytes = info.Length, ArchiveLastWriteUtc = info.LastWriteTimeUtc, FileCount = 1, ExpandedBytes = 4 };
        using var cancellation = new CancellationTokenSource();
        Task Extract(ProcessStartInfo start, Action<int?> report, CancellationToken token)
        {
            var destination = start.ArgumentList.Single(arg => arg.StartsWith("-o", StringComparison.Ordinal))[2..];
            File.WriteAllText(Path.Combine(destination, "Game.exe"), "body");
            return Task.CompletedTask;
        }

        try
        {
            Assert.Equal(CacheResultStatus.Success,
                (await ArchiveCachePreparer.PrepareWithProgressAsync(game, source, 0, null, Extract, default)).Status);
            var marker = File.ReadAllText(Path.Combine(cache, ".vgc-archive-ready.json"));
            var previous = cache + ".vgc-archive-previous";
            var result = await ArchiveCachePreparer.PrepareWithProgressAsync(game, source, 0, null, Extract,
                cancellation.Token, rebuild: true, move: (from, to) =>
                {
                    if (to == cache) throw new IOException("injected final rename failure");
                    Directory.Move(from, to);
                    if (cancel) cancellation.Cancel();
                });
            Assert.Equal(cancel ? CacheResultStatus.Cancelled : CacheResultStatus.VerificationFailed, result.Status);
            Assert.Equal(marker, File.ReadAllText(Path.Combine(cache, ".vgc-archive-ready.json")));
            Assert.False(Directory.Exists(previous));

            Directory.Move(cache, previous);
            Assert.Equal(CacheResultStatus.CacheAlreadyReady,
                (await ArchiveCachePreparer.PrepareWithProgressAsync(game, source, 0, null, Extract, default)).Status);
            Assert.False(Directory.Exists(previous));
            Assert.Equal(marker, File.ReadAllText(Path.Combine(cache, ".vgc-archive-ready.json")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Archive_update_requires_empty_cache_and_reuses_game_id()
    {
        const string sevenZip = @"C:\Program Files\7-Zip\7z.exe";
        if (!File.Exists(sevenZip)) return;
        var root = Path.Combine(Path.GetTempPath(), "vgc-archive-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var archivePath = Path.Combine(root, "游戏.zip");
        var cacheBase = Path.Combine(root, "cache");
        var databasePath = Path.Combine(root, "index.db");
        async Task WriteArchive(string executable)
        {
            if (File.Exists(archivePath)) File.Delete(archivePath);
            using var zip = ZipFile.Open(archivePath, ZipArchiveMode.Create);
            await using var writer = new StreamWriter(zip.CreateEntry(executable).Open());
            await writer.WriteAsync("game body");
        }
        string[] Args(string executable) => ["archive-import", "--archive-path", archivePath,
            "--executable-relative-path", executable, "--cache-root", cacheBase, "--db-path", databasePath];
        try
        {
            await WriteArchive("Game.exe");
            Assert.Equal(0, await AgentProgram.MainAsync(Args("Game.exe")));
            var factory = new SqliteConnectionFactory(new DatabaseOptions(databasePath));
            var gameId = CandidateIds.GameIdFromSourceRoot(archivePath);
            var game = new GameRepository(factory).GetById(gameId)!;
            var savePath = Path.Combine(game.CacheRoot, "save.dat");
            await File.WriteAllTextAsync(savePath, "keep this save");

            await WriteArchive("Game_CN.exe");
            File.SetLastWriteTimeUtc(archivePath, DateTime.UtcNow.AddMinutes(1));
            Assert.Equal(20, await AgentProgram.MainAsync(Args("Game_CN.exe")));
            Assert.Equal("keep this save", await File.ReadAllTextAsync(savePath));
            Assert.Equal("Game.exe", new ArchiveSourceRepository(factory).GetByGameId(gameId)!.ExecutableRelativePath);

            File.Delete(savePath);
            Assert.Equal(0, await AgentProgram.MainAsync(Args("Game_CN.exe")));
            Assert.Equal("Game_CN.exe", new ArchiveSourceRepository(factory).GetByGameId(gameId)!.ExecutableRelativePath);
            Assert.EndsWith("Game_CN.exe", new GameRepository(factory).GetById(gameId)!.ExecutablePath);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Zip_archive_extracts_once_and_reuses_ready_cache()
    {
        const string sevenZip = @"C:\Program Files\7-Zip\7z.exe";
        if (!File.Exists(sevenZip)) return;
        var root = Path.Combine(Path.GetTempPath(), "vgc-archive-test-" + Guid.NewGuid().ToString("N"));
        var sourceDirectory = Path.Combine(root, "source");
        var cacheRoot = Path.Combine(root, "cache", "game");
        Directory.CreateDirectory(sourceDirectory);
        var archivePath = Path.Combine(sourceDirectory, "中文 游戏.zip");
        try
        {
            using (var zip = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("游戏/Game.exe");
                await using var writer = new StreamWriter(entry.Open());
                await writer.WriteAsync("fake executable");
            }
            var info = new FileInfo(archivePath);
            var game = new GameRecord
            {
                GameId = Guid.NewGuid().ToString("D"),
                DisplayName = "Test",
                SourceRoot = sourceDirectory,
                CacheRoot = cacheRoot,
                ExecutablePath = Path.Combine(cacheRoot, "游戏", "Game.exe"),
                WorkingDirectory = cacheRoot
            };
            var source = new ArchiveSourceRecord
            {
                GameId = game.GameId,
                ArchivePath = archivePath,
                ExecutableRelativePath = "游戏/Game.exe",
                ExpandedBytes = 15,
                FileCount = 1,
                ArchiveSizeBytes = info.Length,
                ArchiveLastWriteUtc = info.LastWriteTimeUtc
            };

            var first = await ArchiveCachePreparer.PrepareAsync(game, source, 0);
            var preview = await ArchivePreview.ReadAsync(archivePath, sevenZip);
            Assert.True(first.Status == CacheResultStatus.Success,
                $"{first.ErrorCode}: {first.ErrorMessage}; preview={preview.Supported}/{preview.ExpandedBytes}/{preview.FileCount}/{string.Join(',', preview.ExecutableCandidates)}/{string.Join(',', preview.Warnings)}");
            Assert.True(File.Exists(first.LaunchExecutablePath));
            var second = await ArchiveCachePreparer.PrepareAsync(game, source, 0);
            Assert.Equal(CacheResultStatus.CacheAlreadyReady, second.Status);
            Assert.Equal(first.LaunchExecutablePath, second.LaunchExecutablePath);

            await File.AppendAllTextAsync(archivePath, "changed");
            var changed = await ArchiveCachePreparer.PrepareAsync(game, source, 0);
            Assert.Equal("archive_cache_requires_review", changed.ErrorCode);
            Assert.True(File.Exists(first.LaunchExecutablePath));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Archive_migration_dry_run_cli_returns_zero_without_creating_output()
    {
        var root = Path.Combine(Path.GetTempPath(), "vgc-archive-migrate-cli-" + Guid.NewGuid().ToString("N"));
        var libraryRoot = Path.Combine(root, "nas");
        var gameDir = Path.Combine(libraryRoot, "SampleGame");
        var outputRoot = Path.Combine(root, "zip-out");
        Directory.CreateDirectory(gameDir);
        await File.WriteAllTextAsync(Path.Combine(gameDir, "Game.exe"), "body");
        try
        {
            var exitCode = await AgentProgram.MainAsync(
            [
                "archive-migration-dry-run",
                "--library-root", libraryRoot,
                "--output-root", outputRoot
            ]);
            Assert.Equal(0, exitCode);
            Assert.False(Directory.Exists(outputRoot));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Archive_migration_dry_run_with_db_path_is_strictly_read_only_and_skips_task_recovery()
    {
        var root = Path.Combine(Path.GetTempPath(), "vgc-archive-migrate-ro-" + Guid.NewGuid().ToString("N"));
        var libraryRoot = Path.Combine(root, "nas");
        var gameDir = Path.Combine(libraryRoot, "RegisteredGame");
        var cacheDir = Path.Combine(root, "cache", "RegisteredGame");
        var outputRoot = Path.Combine(root, "zip-out");
        var dbPath = Path.Combine(root, "index.db");
        Directory.CreateDirectory(gameDir);
        Directory.CreateDirectory(cacheDir);
        await File.WriteAllTextAsync(Path.Combine(gameDir, "Game.exe"), "body");
        await File.WriteAllTextAsync(Path.Combine(cacheDir, "Game.exe"), "cached");

        try
        {
            var rwFactory = new SqliteConnectionFactory(new DatabaseOptions(dbPath));
            new MigrationRunner(rwFactory).Initialize();
            var gameId = CandidateIds.GameIdFromSourceRoot(gameDir);
            new GameRepository(rwFactory).Create(new GameRecord
            {
                GameId = gameId,
                DisplayName = "RegisteredGame",
                SourceRoot = gameDir,
                CacheRoot = cacheDir,
                ExecutablePath = Path.Combine(cacheDir, "Game.exe"),
                WorkingDirectory = cacheDir
            });

            var staleTaskId = "stale-task-" + Guid.NewGuid().ToString("N");
            new TaskRepository(rwFactory).Create(new TaskRecord
            {
                TaskId = staleTaskId,
                GameId = gameId,
                TaskType = "PrepareLaunch",
                State = TaskState.Copying,
                StartedUtc = DateTimeOffset.UtcNow.AddDays(-2)
            });

            // Checkpoint WAL into main database file and switch to DELETE journal mode so we can lock the file ReadOnly.
            using (var conn = rwFactory.OpenConnection())
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode = DELETE;";
                cmd.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();

            var bytesBefore = await File.ReadAllBytesAsync(dbPath);
            var hashBefore = System.Security.Cryptography.SHA256.HashData(bytesBefore);
            File.SetAttributes(dbPath, File.GetAttributes(dbPath) | FileAttributes.ReadOnly);

            var exitCode = await AgentProgram.MainAsync(
            [
                "archive-migration-dry-run",
                "--library-root", libraryRoot,
                "--output-root", outputRoot,
                "--db-path", dbPath,
                "--registered-only"
            ]);

            Assert.Equal(0, exitCode);
            Assert.False(Directory.Exists(outputRoot));
            Assert.False(File.Exists(dbPath + "-wal"));
            Assert.False(File.Exists(dbPath + "-shm"));

            var bytesAfter = await File.ReadAllBytesAsync(dbPath);
            var hashAfter = System.Security.Cryptography.SHA256.HashData(bytesAfter);
            Assert.Equal(hashBefore, hashAfter);

            // Verify the stale active task was NOT mutated to Interrupted.
            var readOnlyFactory = new SqliteConnectionFactory(new DatabaseOptions(dbPath, ReadOnly: true));
            var taskAfter = new TaskRepository(readOnlyFactory).GetById(staleTaskId);
            Assert.NotNull(taskAfter);
            Assert.Equal(TaskState.Copying, taskAfter!.State);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
            {
                File.SetAttributes(dbPath, FileAttributes.Normal);
            }
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
