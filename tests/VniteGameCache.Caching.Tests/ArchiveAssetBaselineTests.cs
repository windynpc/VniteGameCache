using VniteGameCache.Caching;
using VniteGameCache.Persistence;

namespace VniteGameCache.Caching.Tests;

public sealed class ArchiveAssetBaselineTests
{
    [Theory]
    [InlineData("baseline")]
    [InlineData("missing")]
    [InlineData("edited")]
    [InlineData("version")]
    public void Archive_translation_protection_restores_only_safe_targets(string target)
    {
        var root = Path.Combine(Path.GetTempPath(), "vgc-assets-" + Guid.NewGuid().ToString("N"));
        var cache = Path.Combine(root, "cache");
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(cache);
        var game = new GameRecord { GameId = "test", DisplayName = "test", SourceRoot = source, CacheRoot = cache,
            ExecutablePath = Path.Combine(cache, "Game.exe"), WorkingDirectory = cache, SourceRevision = 1 };
        var archive = new ArchiveSourceRecord { GameId = game.GameId, ArchivePath = Path.Combine(source, "a.zip"),
            ExecutableRelativePath = "Game.exe", FileCount = 1 };
        var store = Path.Combine(root, "assets");
        var service = new TranslationAssets(store);
        var file = Path.Combine(cache, "ManualTransFile.json");
        var added = Path.Combine(cache, "TrsData.bin");
        void Capture(ArchiveSourceRecord version)
        {
            File.WriteAllText(file, "original");
            var info = new FileInfo(file);
            TranslationAssets.CaptureArchiveBaseline(game, version, [new(info.Name, info.Length, info.LastWriteTimeUtc)], default);
        }

        try
        {
            File.WriteAllText(file, "legacy");
            Assert.Throws<IOException>(() => service.Protect(game, [], archiveSource: true, archive: archive));
            Capture(archive);
            service.Protect(game, [], archiveSource: true, archive: archive);
            Assert.False(Directory.Exists(store));
            File.WriteAllText(file, "local translation");
            File.WriteAllText(added, "local addition");
            service.Protect(game, [], archiveSource: true, archive: archive);
            Directory.Delete(cache, recursive: true);
            Directory.CreateDirectory(cache);
            var newArchive = target == "version" ? archive with { ArchiveSizeBytes = 42 } : archive;
            Capture(newArchive);
            if (target == "missing") File.Delete(file);
            if (target == "edited") File.WriteAllText(file, "new edit");

            var notice = service.Restore(game, [], sourceArchive: newArchive);
            if (target is "edited" or "version")
            {
                Assert.Contains("冲突", notice);
                Assert.Equal(target == "edited" ? "new edit" : "original", File.ReadAllText(file));
                Assert.False(File.Exists(added));
            }
            else
            {
                Assert.Contains("已恢复译文资产 2", notice);
                Assert.Equal("local translation", File.ReadAllText(file));
                Assert.Equal("local addition", File.ReadAllText(added));
            }
            Assert.Single(Directory.EnumerateFiles(store, "assets.json", SearchOption.AllDirectories));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
