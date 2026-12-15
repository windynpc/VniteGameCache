using Microsoft.Data.Sqlite;
using VniteGameCache.Persistence;

namespace VniteGameCache.Caching.Tests;

[Collection("Patch vault")]
public sealed class TimelineMetaTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("vgc-timeline-");
    private readonly string? previous = Environment.GetEnvironmentVariable("VGC_DATA_ROOT");
    private readonly SaveTimeline timeline;
    private readonly SaveProfileService service;
    private readonly string id;
    private readonly string source;
    private string Folder => SaveRadar.SnapshotRoot(id);
    private string Meta => SaveRadar.TimelineMetaPath(id);

    public TimelineMetaTests()
    {
        Environment.SetEnvironmentVariable("VGC_DATA_ROOT", root.FullName);
        var factory = new SqliteConnectionFactory(new DatabaseOptions(Path.Combine(root.FullName, "fixture.db")));
        new MigrationRunner(factory).Initialize();
        source = root.CreateSubdirectory("save").FullName;
        var game = Guid.NewGuid().ToString();
        new GameRepository(factory).Create(new GameRecord
        {
            GameId = game, DisplayName = "Fixture", SourceRoot = Path.Combine(root.FullName, "source"),
            CacheRoot = root.FullName, WorkingDirectory = root.FullName, ExecutablePath = Path.Combine(root.FullName, "Game.exe")
        });
        service = new(factory);
        id = service.AddOrUpdate(new(game, "Save", SaveProfileSourceType.Absolute, source,
            Path.Combine(root.FullName, "manual"))).SaveProfileId;
        timeline = new(factory);
    }

    private bool Capture(string value, int keep = 2)
    {
        File.WriteAllText(Path.Combine(source, "slot"), value);
        return SaveRadar.Snapshot(source, Folder, keep, TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void ManualEditsPreserveOtherFieldAndRemoveEmptyEntry()
    {
        File.WriteAllText(Path.Combine(source, "slot"), "test");
        var path = service.SnapshotNow(id).BackupPath;
        timeline.Update(id, path, "  test  ", true);
        Assert.Equal("test", Assert.Single(timeline.List(id)).Note);
        timeline.Update(id, path, " ");
        Assert.True(Assert.Single(timeline.List(id)).IsPinned);
        Assert.Throws<ArgumentException>(() => timeline.Update(id, path, new string('x', 121)));
        Assert.Throws<IOException>(() => timeline.Update(id, Path.Combine(root.FullName, Path.GetFileName(path)), "bad"));
        timeline.Update(id, path, pinned: false);
        Assert.Contains("\"entries\":{}", File.ReadAllText(Meta));
    }

    [Fact]
    public void PinsAreOutsideRetentionEvenOnDuplicate()
    {
        foreach (var value in new[] { "one", "two" })
        {
            Assert.True(Capture(value));
            timeline.Update(id, timeline.List(id)[0].ArchivePath, pinned: true);
        }
        foreach (var value in new[] { "three", "four", "five" }) Assert.True(Capture(value));
        Assert.Equal(4, timeline.List(id).Count);
        timeline.Update(id, timeline.List(id)[0].ArchivePath, pinned: true);
        Assert.False(Capture("five", 1));
        Assert.Equal(4, timeline.List(id).Count);
        Assert.True(Capture("six", 1));
        Assert.Equal(3, timeline.List(id).Count(p => p.IsPinned));
        Assert.Equal(4, timeline.List(id).Count);
    }

    [Theory]
    [InlineData("broken")]
    [InlineData("null")]
    [InlineData("{\"schema_version\":1,\"entries\":null}")]
    [InlineData("locked")]
    [InlineData("directory")]
    public void UntrustedMetadataNeverPrunesOrOverwrites(string mode)
    {
        Capture("a");
        Capture("b");
        if (mode == "directory") Directory.CreateDirectory(Meta);
        else File.WriteAllText(Meta, mode);
        using var locked = mode == "locked" ? File.Open(Meta, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        Assert.False(Capture("b", 1));
        Assert.True(Capture("c", 1));
        var points = timeline.List(id, out var warning);
        Assert.NotNull(warning);
        Assert.Equal(3, points.Count);
        Assert.ThrowsAny<IOException>(() => timeline.Update(id, points[0].ArchivePath, pinned: true));
        locked?.Dispose();
        if (mode != "directory") Assert.Equal(mode, File.ReadAllText(Meta));
    }

    [Fact]
    public void LinkedMetadataIsRejectedEvenWhenDestinationIsEmpty()
    {
        Capture("a");
        var target = root.CreateSubdirectory("unrelated").FullName;
        var start = new System.Diagnostics.ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("New-Item -ItemType Junction -Path $env:LINK_PATH -Target $env:LINK_TARGET -ErrorAction Stop | Out-Null");
        start.Environment["LINK_PATH"] = Meta;
        start.Environment["LINK_TARGET"] = target;
        using var process = System.Diagnostics.Process.Start(start)!;
        Assert.True(process.WaitForExit(10000));
        Assert.Equal(0, process.ExitCode);
        try
        {
            Capture("b", 1);
            var points = timeline.List(id, out var warning);
            Assert.Equal(2, points.Count);
            Assert.NotNull(warning);
            Assert.ThrowsAny<IOException>(() => timeline.Update(id, points[0].ArchivePath, pinned: true));
            Assert.Empty(Directory.GetFileSystemEntries(target));
        }
        finally { Directory.Delete(Meta); }
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("VGC_DATA_ROOT", previous);
        SqliteConnection.ClearAllPools();
        root.Delete(true);
    }
}
