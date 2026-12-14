using VniteGameCache.Caching;
using VniteGameCache.Persistence;

namespace VniteGameCache.Caching.Tests;

public sealed class SaveRadarTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("vgc-radar-");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    [Fact]
    public void Multiple_frontends_require_complete_non_overlapping_reports()
    {
        var now = DateTimeOffset.UtcNow;
        var path = Path.GetTempPath();
        NativeSaveCoverage clear = new(now, [], true);
        NativeSaveCoverage busy = new(now, [path], true);
        Assert.Equal(SaveCoverage.Unknown, SaveRadar.AggregateCoverage(path, [busy, null], now, now));
        Assert.Equal(SaveCoverage.Covered, SaveRadar.AggregateCoverage(path, [clear, busy], now, now));
        Assert.Equal(SaveCoverage.NotCovered, SaveRadar.AggregateCoverage(path, [clear, clear], now, now));
    }

    [Fact]
    public void Captures_changes_in_session_and_ignores_logs_temporary_files_and_old_changes()
    {
        var save = Directory.CreateDirectory(Path.Combine(root.FullName, "www", "save")).FullName;
        var fixture = Assert.Single(SaveRadar.Roots(root.FullName, ["RPG Maker MV"], [], []),
            item => item.Path == save);
        var now = DateTime.UtcNow;
        Write(save, "existing.rpgsave", "before", now.AddMinutes(-1));
        var baseline = SaveRadar.Scan(save, Timeout);
        Write(save, "existing.rpgsave", "after", now.AddSeconds(1));
        Write(save, "new.rpgsave", "new", now.AddSeconds(2));
        Write(save, "debug.log", "log", now.AddSeconds(2));
        Write(save, "partial.tmp", "tmp", now.AddSeconds(2));
        Write(save, "too-late.sav", "new", now.AddSeconds(20));
        var after = SaveRadar.Scan(save, Timeout);
        Assert.Equal(3, after.Count);
        var candidate = Assert.Single(SaveRadar.Changes(fixture, baseline, after, now, now.AddSeconds(3)));
        Assert.Equal(save, candidate.Path);
        Assert.Equal(now.AddSeconds(2), candidate.ModifiedUtc);
        Assert.True(candidate.EngineMatch);
        Assert.Contains("RPG Maker MV", candidate.Reason);
    }

    [Fact]
    public void Skips_unattributed_user_areas_and_does_not_follow_links()
    {
        var user = Directory.CreateDirectory(Path.Combine(root.FullName, "user")).FullName;
        var unrelated = Directory.CreateDirectory(Path.Combine(user, "unrelated")).FullName;
        var attributed = Directory.CreateDirectory(Path.Combine(user, "attributed")).FullName;
        var cache = Directory.CreateDirectory(Path.Combine(root.FullName, "cache")).FullName;
        var roots = SaveRadar.Roots(cache, [], [attributed, user], [user]);
        Assert.Contains(roots, item => item.Path == attributed);
        Assert.DoesNotContain(roots, item => item.Path == unrelated || item.Path == user);
        var now = DateTime.UtcNow;
        Write(user, "only-this-game.sav", "data", now);
        var file = Path.Combine(user, "only-this-game.sav");
        var fileRoot = new RadarRoot(file, "fixture", false);
        Assert.Equal(file, Assert.Single(SaveRadar.Changes(fileRoot, [], SaveRadar.Scan(file, Timeout),
            now.AddSeconds(-1), now.AddSeconds(1))).Path);
        Write(unrelated, "other.sav", "private", DateTime.UtcNow);
        var link = Path.Combine(cache, "link");
        if (OperatingSystem.IsWindows())
        {
            var command = new System.Diagnostics.ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false, CreateNoWindow = true
            };
            command.ArgumentList.Add("-NoProfile");
            command.ArgumentList.Add("-Command");
            command.ArgumentList.Add("New-Item -ItemType Junction -Path $env:VGC_TEST_RADAR_LINK -Target $env:VGC_TEST_RADAR_TARGET -ErrorAction Stop | Out-Null");
            command.Environment["VGC_TEST_RADAR_LINK"] = link;
            command.Environment["VGC_TEST_RADAR_TARGET"] = unrelated;
            using var process = System.Diagnostics.Process.Start(command)!;
            Assert.True(process.WaitForExit(5000));
            Assert.Equal(0, process.ExitCode);
        }
        else Directory.CreateSymbolicLink(link, unrelated);
        try
        {
            Assert.Empty(SaveRadar.Scan(cache, Timeout));
            Assert.Null(SaveRadar.TryScan(Path.Combine(link, "nested"), Timeout, out _));
            var game = new GameRecord
            {
                GameId = Guid.NewGuid().ToString(), DisplayName = "Fixture", SourceRoot = unrelated,
                CacheRoot = link, WorkingDirectory = cache, ExecutablePath = Path.Combine(cache, "test.exe")
            };
            var target = Directory.CreateDirectory(Path.Combine(unrelated, "save")).FullName;
            Write(target, "slot", "data", now);
            Assert.Empty(SaveRadar.ScanExisting(game, [], []));
            Assert.Empty(SaveRadar.ScanExisting(game with { CacheRoot = cache, WorkingDirectoryRelativePath = "link" }, [], []));
            Assert.Null(SaveRadar.TryScan(link, Timeout, out var diagnostic));
            Assert.NotNull(diagnostic);
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void Confirm_is_idempotent_for_normalized_paths()
    {
        var data = Directory.CreateDirectory(Path.Combine(root.FullName, "saves")).FullName;
        Write(data, "game.sav", "data", DateTime.UtcNow);
        var factory = new SqliteConnectionFactory(new DatabaseOptions(Path.Combine(root.FullName, "fixture.db")));
        new MigrationRunner(factory).Initialize();
        new GameRepository(factory).Create(new GameRecord
        {
            GameId = "fixture", DisplayName = "Fixture", SourceRoot = root.FullName, CacheRoot = root.FullName,
            WorkingDirectory = root.FullName, ExecutablePath = Path.Combine(root.FullName, "game.exe")
        });
        var first = SaveRadar.Confirm(factory, "fixture", data);
        var second = SaveRadar.Confirm(factory, "fixture", Path.Combine(data, "."));
        Assert.Equal(first.SaveProfileId, second.SaveProfileId);
        Assert.Single(new SaveProfileRepository(factory).ListByGame("fixture"));
    }

    [Fact]
    public void Snapshot_requires_fresh_complete_disjoint_native_coverage()
    {
        var now = DateTimeOffset.UtcNow;
        var source = Path.Combine(root.FullName, "save");
        Assert.False(SaveRadar.CanSnapshot(source, null, now.AddSeconds(-5), now));
        Assert.False(SaveRadar.CanSnapshot(source, new(now, null, true), now.AddSeconds(-5), now));
        Assert.False(SaveRadar.CanSnapshot(source, new(now, []), now.AddSeconds(-5), now));
        Assert.False(SaveRadar.CanSnapshot(source, new(now, ["relative"], true), now.AddSeconds(-5), now));
        Assert.False(SaveRadar.CanSnapshot(source, new(now, [root.FullName], true), now.AddSeconds(-5), now));
        Assert.False(SaveRadar.CanSnapshot(source, new(now, [Path.Combine(source, "slot")], true), now.AddSeconds(-5), now));
        Assert.False(SaveRadar.CanSnapshot(source, new(now.AddMinutes(-2), [], true), now.AddSeconds(-5), now));
        Assert.True(SaveRadar.CanSnapshot(source, new(now, [Path.Combine(root.FullName, "another")], true), now.AddSeconds(-5), now));
    }

    [Fact]
    public void Snapshots_skip_same_content_retain_n_and_leave_manual_files_alone()
    {
        var source = Directory.CreateDirectory(Path.Combine(root.FullName, "save")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(root.FullName, "snapshots")).FullName;
        Write(destination, "manual.zip", "manual", DateTime.UtcNow);
        Write(source, "game.sav", "first", DateTime.UtcNow);
        Assert.True(SaveRadar.Snapshot(source, destination, 2, Timeout));
        Write(source, "game.sav", "first", DateTime.UtcNow.AddMinutes(1));
        Assert.False(SaveRadar.Snapshot(source, destination, 2, Timeout));
        Write(source, "game.sav", "second", DateTime.UtcNow);
        Assert.True(SaveRadar.Snapshot(source, destination, 2, Timeout));
        Write(source, "game.sav", "third", DateTime.UtcNow);
        Assert.True(SaveRadar.Snapshot(source, destination, 2, Timeout));
        Assert.Equal(2, Directory.GetFiles(destination, "auto-*.zip").Length);
        Assert.False(SaveRadar.Snapshot(source, destination, 1, Timeout));
        Assert.Single(Directory.GetFiles(destination, "auto-*.zip"));
        Assert.True(File.Exists(Path.Combine(destination, "manual.zip")));
        Assert.Empty(Directory.GetFiles(destination, "*.tmp"));
    }

    [Fact]
    public void An_exhausted_or_unreadable_scope_does_not_prevent_other_scans()
    {
        Write(root.FullName, "game.sav", "data", DateTime.UtcNow);
        Assert.Null(SaveRadar.TryScan(root.FullName, TimeSpan.Zero, out var diagnostic));
        Assert.NotNull(diagnostic);
        Assert.Single(SaveRadar.TryScan(root.FullName, Timeout, out diagnostic)!);
        Assert.Null(diagnostic);
    }

    [Fact]
    public void A_new_session_or_locked_source_does_not_publish_a_snapshot()
    {
        var save = Directory.CreateDirectory(Path.Combine(root.FullName, "source")).FullName;
        var destination = Path.Combine(root.FullName, "snapshots");
        Write(save, "game.sav", "data", DateTime.UtcNow);
        Assert.Throws<IOException>(() => SaveRadar.Snapshot(save, destination, 2, Timeout, () => false));
        Assert.Empty(Directory.GetFiles(destination));
        using var held = new FileStream(Path.Combine(save, "game.sav"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.ThrowsAny<IOException>(() => SaveRadar.Snapshot(save, destination, 2, Timeout));
        Assert.Empty(Directory.GetFiles(destination));
    }

    private static void Write(string folder, string name, string content, DateTime modified)
    {
        var file = Path.Combine(folder, name);
        File.WriteAllText(file, content);
        File.SetLastWriteTimeUtc(file, modified);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        root.Delete(recursive: true);
    }
}
