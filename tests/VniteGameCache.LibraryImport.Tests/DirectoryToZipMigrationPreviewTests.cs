using Microsoft.Data.Sqlite;
using VniteGameCache.LibraryImport;
using VniteGameCache.Persistence;

namespace VniteGameCache.LibraryImport.Tests;

public sealed class DirectoryToZipMigrationPreviewTests
{
    [Fact]
    public void Preview_is_read_only_and_calculates_capacity_and_stable_ids()
    {
        var root = CreateTempRoot("preview-ready");
        try
        {
            var sourceRoot = Path.Combine(root, "nas");
            var gameDir = Path.Combine(sourceRoot, "测试游戏A");
            var outputRoot = Path.Combine(root, "zip-output");
            Directory.CreateDirectory(gameDir);
            File.WriteAllBytes(Path.Combine(gameDir, "Game.exe"), new byte[1024]);
            File.WriteAllBytes(Path.Combine(gameDir, "data.bin"), new byte[2048]);

            var service = new DirectoryToZipMigrationPreviewService();
            var result = service.Preview(new DirectoryToZipMigrationOptions([sourceRoot], outputRoot));

            Assert.False(Directory.Exists(outputRoot));
            Assert.False(result.OutputRootExists);
            Assert.False(result.OutputRootOverlapsSource);
            Assert.Equal(3072, result.TotalSourceBytes);
            Assert.Equal(1, result.ReadyCount);
            Assert.Equal(0, result.NeedsReviewCount);
            Assert.Equal(0, result.BlockedCount);

            var candidate = Assert.Single(result.Candidates);
            Assert.Equal(DirectoryToZipCandidateStatus.Ready, candidate.Status);
            Assert.Equal(2, candidate.FileCount);
            Assert.Equal(3072, candidate.SourceBytes);
            Assert.Equal(Path.Combine(outputRoot, "测试游戏A.zip"), candidate.ProposedArchivePath);
            Assert.Equal(CandidateIds.GameIdFromSourceRoot(candidate.ProposedArchivePath), candidate.ProposedGameId);
            Assert.Empty(candidate.Conflicts);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Preview_flags_existing_zip_and_cross_root_name_conflicts()
    {
        var root = CreateTempRoot("preview-conflicts");
        try
        {
            var rootA = Path.Combine(root, "nas-a");
            var rootB = Path.Combine(root, "nas-b");
            var outputRoot = Path.Combine(root, "zip-output");
            Directory.CreateDirectory(Path.Combine(rootA, "DupGame"));
            Directory.CreateDirectory(Path.Combine(rootB, "dupgame"));
            Directory.CreateDirectory(Path.Combine(rootA, "AlreadyExists"));
            Directory.CreateDirectory(outputRoot);
            File.WriteAllText(Path.Combine(rootA, "DupGame", "Game.exe"), "a");
            File.WriteAllText(Path.Combine(rootB, "dupgame", "Game.exe"), "b");
            File.WriteAllText(Path.Combine(rootA, "AlreadyExists", "Game.exe"), "c");
            File.WriteAllText(Path.Combine(outputRoot, "AlreadyExists.zip"), "existing");

            var result = new DirectoryToZipMigrationPreviewService().Preview(
                new DirectoryToZipMigrationOptions([rootA, rootB], outputRoot));

            Assert.Equal(3, result.BlockedCount);
            Assert.All(result.Candidates, candidate => Assert.Equal(DirectoryToZipCandidateStatus.Blocked, candidate.Status));
            Assert.Contains(result.Candidates, item =>
                item.FolderName == "AlreadyExists" &&
                item.Conflicts.Any(c => c.Contains("already exists", StringComparison.OrdinalIgnoreCase)));
            Assert.Equal(2, result.Candidates.Count(item =>
                item.Conflicts.Any(c => c.Contains("same archive path", StringComparison.OrdinalIgnoreCase))));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Preview_blocks_overlapping_output_root_and_flags_mutable_data_and_nonempty_cache()
    {
        var root = CreateTempRoot("preview-review");
        var dbPath = Path.Combine(root, "index.db");
        try
        {
            var sourceRoot = Path.Combine(root, "nas");
            var gameDir = Path.Combine(sourceRoot, "SaveGame");
            var cacheDir = Path.Combine(root, "cache", "SaveGame");
            var outputRoot = Path.Combine(root, "zip-out");
            Directory.CreateDirectory(Path.Combine(gameDir, "save"));
            Directory.CreateDirectory(cacheDir);
            File.WriteAllText(Path.Combine(gameDir, "Game.exe"), "exe");
            File.WriteAllText(Path.Combine(gameDir, "save", "slot1.sav"), "save");
            File.WriteAllText(Path.Combine(cacheDir, "Game.exe"), "cached");

            var factory = new SqliteConnectionFactory(new DatabaseOptions(dbPath));
            new MigrationRunner(factory).Initialize();
            var games = new GameRepository(factory);
            var existingId = CandidateIds.GameIdFromSourceRoot(gameDir);
            games.Create(new GameRecord
            {
                GameId = existingId,
                DisplayName = "SaveGame",
                SourceRoot = gameDir,
                CacheRoot = cacheDir,
                ExecutablePath = Path.Combine(cacheDir, "Game.exe"),
                WorkingDirectory = cacheDir
            });

            var service = new DirectoryToZipMigrationPreviewService(games, new ArchiveSourceRepository(factory));
            var reviewResult = service.Preview(new DirectoryToZipMigrationOptions([sourceRoot], outputRoot));
            var candidate = Assert.Single(reviewResult.Candidates);
            Assert.Equal(DirectoryToZipCandidateStatus.NeedsReview, candidate.Status);
            Assert.Equal(existingId, candidate.ExistingGameId);
            Assert.True(candidate.HasDetectedMutableData);
            Assert.True(candidate.ExistingCacheNonEmpty);

            var overlapResult = service.Preview(new DirectoryToZipMigrationOptions([sourceRoot], Path.Combine(sourceRoot, "_zips")));
            Assert.True(overlapResult.OutputRootOverlapsSource);
            Assert.Equal(1, overlapResult.BlockedCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Preview_reports_insufficient_space_when_reserve_exceeds_drive_capacity()
    {
        var root = CreateTempRoot("preview-space");
        try
        {
            var sourceRoot = Path.Combine(root, "nas");
            var gameDir = Path.Combine(sourceRoot, "SpaceGame");
            var outputRoot = Path.Combine(root, "zip-out");
            Directory.CreateDirectory(gameDir);
            File.WriteAllText(Path.Combine(gameDir, "Game.exe"), "exe");

            var result = new DirectoryToZipMigrationPreviewService().Preview(
                new DirectoryToZipMigrationOptions([sourceRoot], outputRoot, MinimumFreeSpaceBytes: long.MaxValue / 2));

            Assert.Equal(false, result.OutputSpaceSufficient);
            Assert.Contains(result.GlobalWarnings, warning => warning.Contains("Insufficient free space", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateTempRoot(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"vgc-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }
}
