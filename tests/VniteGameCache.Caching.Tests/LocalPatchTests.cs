using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.Caching.Tests;

[CollectionDefinition("Patch vault", DisableParallelization = true)]
public sealed class PatchCollection { }

[Collection("Patch vault")]
public sealed class LocalPatchTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("vgc-patch-");
    private readonly string? previous = Environment.GetEnvironmentVariable("VGC_DATA_ROOT");
    private readonly SqliteConnectionFactory factory;
    private readonly GameRecord game;
    private readonly LocalPatchVault vault;
    private readonly LocalCacheDiff diff;

    public LocalPatchTests()
    {
        Environment.SetEnvironmentVariable("VGC_DATA_ROOT", root.FullName);
        factory = new(new DatabaseOptions(Path.Combine(root.FullName, "fixture.db")));
        new MigrationRunner(factory).Initialize();
        var cache = Directory.CreateDirectory(Path.Combine(root.FullName, "cache")).FullName;
        game = new GameRecord
        {
            GameId = Guid.NewGuid().ToString(), DisplayName = "Fixture", SourceRoot = @"\\invalid\offline",
            CacheRoot = cache, ExecutablePath = Path.Combine(cache, "Game.exe"), WorkingDirectory = cache,
            CacheStatus = CacheStatus.Ready, SourceRevision = 1, CacheRevision = 1
        };
        new GameRepository(factory).Create(game);
        vault = new(factory);
        diff = new(factory);
    }

    private string Write(string name, string text)
    {
        var path = Path.Combine(game.CacheRoot, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void SelectedFilesRoundTripAfterRebuildAndDefaultStillOnlySavesMods()
    {
        Original("base");
        var mod = Write("mods/a", "one");
        var other = Write("notes.txt", "two");
        var translation = Write("A翻译.json", "three");
        var ignored = Write("mods/b", "four");
        Assert.Equal(2, vault.Backup(game.GameId).Files);
        var bundle = vault.Backup(game.GameId, ["MODS\\A", "mods/a", "notes.txt", "A翻译.json"]);
        Assert.Equal(3, bundle.Files);
        Assert.False(File.Exists(Path.Combine(bundle.Path, "files", "mods", "b")));
        Assert.Throws<IOException>(() => vault.Restore(game.GameId, bundle.Path));
        foreach (var file in new[] { mod, other, translation, ignored }) File.Delete(file);
        Assert.Equal(bundle.Path, vault.Restorable(game.GameId));
        Assert.Equal(3, vault.Restore(game.GameId, bundle.Path).Files);
        Assert.Equal("one", File.ReadAllText(mod));
        Assert.Equal("two", File.ReadAllText(other));
        Assert.Equal("three", File.ReadAllText(translation));
        Assert.False(File.Exists(ignored));
    }

    [Theory]
    [InlineData("save/slot")]
    [InlineData("mods/unknown")]
    [InlineData("unknown")]
    [InlineData("missing")]
    [InlineData("../outside")]
    [InlineData("mods/.vgc-test")]
    [InlineData("mods/a~1")]
    [InlineData("mods/a.log")]
    [InlineData("")]
    [InlineData(null)]
    public void SelectionRejectsEntireInvalidRequest(string? path)
    {
        Original("base");
        Original("mods/unknown", unknown: true);
        Original("unknown", unknown: true);
        foreach (var item in new[] { "mods/valid", "save/slot", "mods/.vgc-test", "mods/a~1", "mods/a.log" })
            Write(item, "test");
        Assert.Throws<IOException>(() => vault.Backup(game.GameId, path == null ? [] : ["mods/valid", path]));
        Assert.False(Directory.Exists(Path.Combine(root.FullName, "local-patches")));
    }

    private void Original(string name, bool quick = false, bool unknown = false)
    {
        var file = new FileInfo(Write(name, "old"));
        var hash = Convert.ToHexString(SHA256.HashData("old"u8));
        new FileEntryRepository(factory).UpsertMany([new FileEntryRecord
        {
            GameId = game.GameId, RelativePath = name, SizeBytes = file.Length, ModifiedUtc = file.LastWriteTimeUtc,
            FullHash = quick || unknown ? null : hash, QuickHash = quick ? hash : unknown ? "invalid" : null, SourceRevision = 1
        }]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MatchingDigestIsRequiredEvenInsideTimestampTolerance(bool quick)
    {
        Original("data", quick);
        var patch = Write("data", "new");
        var vaultEntry = vault.Backup(game.GameId);
        Write("data", "bad");
        var original = new FileEntryRepository(factory).Get(game.GameId, "data")!;
        File.SetLastWriteTimeUtc(patch, original.ModifiedUtc.UtcDateTime);
        Assert.Null(vault.Restorable(game.GameId));
        Assert.Throws<IOException>(() => vault.Restore(game.GameId, vaultEntry.Path));
        Write("data", "old");
        File.SetLastWriteTimeUtc(patch, original.ModifiedUtc.UtcDateTime.AddDays(-1));
        Assert.Equal(vaultEntry.Path, vault.Restorable(game.GameId));
        vault.Restore(game.GameId, vaultEntry.Path);
        Assert.Equal("new", File.ReadAllText(patch));
    }

    [Fact]
    public void UnhashedMatchingStampCannotDistinguishEditedBytes()
    {
        Original("data");
        var rows = new FileEntryRepository(factory);
        var original = rows.Get(game.GameId, "data")!;
        rows.UpsertMany([original with { FullHash = null }]);
        var path = Write("data", "new");
        File.SetLastWriteTimeUtc(path, original.ModifiedUtc.UtcDateTime);
        Assert.Empty(diff.Scan(game.GameId).Items);
        rows.UpsertMany([original with { FullHash = new string('z', 64) }]);
        Assert.Equal("Unknown", Assert.Single(diff.Scan(game.GameId).Items).Change);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FindsSameTimestampSameSizeAndClassifies(bool quick)
    {
        Original("data.bin", quick);
        Original("unknown", unknown: true);
        var path = Path.Combine(game.CacheRoot, "data.bin");
        var stamp = File.GetLastWriteTimeUtc(path);
        Write("data.bin", "new");
        File.SetLastWriteTimeUtc(path, stamp);
        foreach (var name in new[] { "save/a", "logs/a", "tmp/z", "a.tmp", "mods/x", "patches/x", "notes.txt",
            "ManualTransFile.json", "TrsData.bin", "MTool挂载翻译.txt", "A翻译.json", "翻译文件.json", "output/test.json" })
            Write(name, "text");
        var report = diff.Scan(game.GameId);
        Assert.True(report.HasUnverified);
        Assert.Equal(12, report.Items.Count);
        Assert.Equal(6, report.Items.Count(i => i.Kind == "Translation"));
        Assert.Single(report.Items, i => i.Kind == "Save");
        Assert.Single(report.Items, i => i.Kind == "OtherAdded");
        Assert.Equal(3, report.Items.Count(i => i.Kind == "LocalPatchOrMod"));
        Assert.Contains(report.Items, i => i.Change == "Modified" && i.RelativePath == "data.bin");
    }

    [Fact]
    public void ArchiveUsesStagedBaselineWithoutAccessingSource()
    {
        var file = new FileInfo(Write("mods/data", "old"));
        var archive = new ArchiveSourceRecord { GameId = game.GameId, ArchivePath = @"\\invalid\offline\a.zip",
            ExecutableRelativePath = "Game.exe", FileCount = 1 };
        new ArchiveSourceRepository(factory).Upsert(archive);
        Assert.True(diff.Scan(game.GameId).HasUnverified);
        TranslationAssets.CaptureArchiveBaseline(game, archive, [new("mods/data", 3, file.LastWriteTimeUtc)], default);
        Assert.Empty(diff.Scan(game.GameId).Items);
        Write("mods/data", "new");
        Assert.Equal("Modified", Assert.Single(diff.Scan(game.GameId).Items).Change);
        var saved = vault.Backup(game.GameId);
        Write("mods/data", "old");
        vault.Restore(game.GameId, saved.Path);
        Assert.Equal("new", File.ReadAllText(file.FullName));
    }

    [Fact]
    public void RoundTripChecksLockAndCurrentContentsAndVersion()
    {
        Original("data");
        var slot = Write("data", "new");
        var added = Write("mods/add", "extra");
        var saved = vault.Backup(game.GameId);
        Assert.Equal(2, saved.Files);
        Assert.Null(vault.Restorable(game.GameId));
        File.Delete(added);
        Write("data", "zzz");
        Assert.Throws<IOException>(() => vault.Restore(game.GameId, saved.Path));
        Assert.Equal("zzz", File.ReadAllText(slot));
        Write("data", "old");
        using (RuntimeGameLock.TryAcquire(game.GameId))
            Assert.Throws<IOException>(() => vault.Restore(game.GameId, saved.Path));
        Assert.Equal(saved.Path, vault.Restorable(game.GameId));
        var restored = vault.Restore(game.GameId);
        Assert.Equal("old", File.ReadAllText(Path.Combine(restored.BeforeRestore, "files", "data")));
        Assert.Equal("new", File.ReadAllText(slot));
        Assert.Equal("extra", File.ReadAllText(added));
        Write("data", "old");
        File.Delete(added);
        new GameRepository(factory).Update(game with { SourceRevision = 2 });
        Assert.Null(vault.Restorable(game.GameId));
        Assert.Throws<IOException>(() => vault.Restore(game.GameId, saved.Path));
        Assert.Equal("old", File.ReadAllText(slot));
    }

    [Fact]
    public void LockedSecondTargetRollsBackFirst()
    {
        Original("a");
        Original("z");
        Write("a", "new");
        Write("z", "new");
        var saved = vault.Backup(game.GameId);
        var a = Write("a", "old");
        var z = Write("z", "old");
        using var locked = File.OpenRead(z);
        Assert.Throws<IOException>(() => vault.Restore(game.GameId, saved.Path));
        Assert.Equal("old", File.ReadAllText(a));
        Assert.Equal("old", File.ReadAllText(z));
        Assert.Single(Directory.GetDirectories(Path.GetDirectoryName(saved.Path)!, "before-*"));
    }

    [Theory]
    [InlineData("manifest.json")]
    [InlineData("files/data")]
    public void CorruptBundleCannotReplaceOriginal(string name)
    {
        Original("data");
        Write("data", "new");
        var saved = vault.Backup(game.GameId);
        var slot = Write("data", "old");
        File.WriteAllText(Path.Combine(saved.Path, name), "bad");
        Assert.Throws<IOException>(() => vault.Restore(game.GameId, saved.Path));
        Assert.Equal("old", File.ReadAllText(slot));
    }

    [Theory]
    [InlineData(@"\\invalid\cache")]
    [InlineData("//invalid/cache")]
    public void RejectsRemote(string remote)
    {
        new GameRepository(factory).Update(game with { CacheRoot = remote });
        Assert.Throws<IOException>(() => diff.Scan(game.GameId));
    }

    [Fact]
    public void RejectsTraversalAndMissingEvidence()
    {
        Original("data", unknown: true);
        Write("data", "longer");
        var saved = vault.Backup(game.GameId);
        Write("data", "old");
        Assert.Null(vault.Restorable(game.GameId));
        Assert.Throws<IOException>(() => vault.Restore(game.GameId, Path.Combine(saved.Path, "..", Path.GetFileName(saved.Path))));
        var rows = new FileEntryRepository(factory);
        rows.UpsertMany([rows.Get(game.GameId, "data")! with { RelativePath = "../outside" }]);
        Assert.Throws<IOException>(() => diff.Scan(game.GameId));
    }

    [Fact]
    public void BackupFailureBeforeSwapDoesNotChangeTargets()
    {
        Original("slot");
        var slot = Write("slot", "new");
        var saved = vault.Backup(game.GameId);
        Write("slot", "old");
        using var locked = File.Open(slot, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<IOException>(() => vault.Restore(game.GameId, saved.Path));
        locked.Dispose();
        Assert.Equal("old", File.ReadAllText(slot));
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(saved.Path)!, "before-*"));
    }

    [Fact]
    public void JunctionInPayloadOrCacheCannotBeFollowed()
    {
        Original("data");
        var slot = Write("data", "new");
        var saved = vault.Backup(game.GameId);
        Write("data", "old");
        var payload = Path.Combine(saved.Path, "files");
        var outside = Path.Combine(root.FullName, "external");
        Directory.Move(payload, outside);
        var link = Path.Combine(game.CacheRoot, "mods");
        var command = new System.Diagnostics.ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true
        };
        command.ArgumentList.Add("-NoProfile");
        command.ArgumentList.Add("-Command");
        command.ArgumentList.Add("foreach ($p in @($env:VGC_LINK_A,$env:VGC_LINK_B)) { New-Item -ItemType Junction -Path $p -Target $env:VGC_EXTERNAL -ErrorAction Stop | Out-Null }");
        command.Environment["VGC_LINK_A"] = payload;
        command.Environment["VGC_LINK_B"] = link;
        command.Environment["VGC_EXTERNAL"] = outside;
        using var process = System.Diagnostics.Process.Start(command)!;
        Assert.True(process.WaitForExit(10000));
        Assert.Equal(0, process.ExitCode);
        try
        {
            var report = diff.Scan(game.GameId);
            Assert.True(report.SkippedLinks);
            Assert.Throws<IOException>(() => vault.Backup(game.GameId, ["mods/external"]));
            Assert.Empty(report.Items);
            Assert.Throws<IOException>(() => vault.Restore(game.GameId, saved.Path));
            Assert.Equal("old", File.ReadAllText(slot));
            Assert.Equal("new", File.ReadAllText(Path.Combine(outside, "data")));
        }
        finally { Directory.Delete(payload); Directory.Delete(link); }
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("VGC_DATA_ROOT", previous);
        SqliteConnection.ClearAllPools();
        root.Delete(true);
    }
}
