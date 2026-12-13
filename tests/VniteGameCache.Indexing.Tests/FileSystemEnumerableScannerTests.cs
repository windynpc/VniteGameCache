using System.Diagnostics;
using VniteGameCache.Indexing;
using VniteGameCache.Persistence;

namespace VniteGameCache.Indexing.Tests;

public sealed class FileSystemEnumerableScannerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vgc-enum-scan-{Guid.NewGuid():N}");

    [Fact]
    public void Scanner_handles_hidden_files_exclusions_and_directory_reparse_points()
    {
        var source = Path.Combine(_root, "game");
        var sub = Path.Combine(source, "data");
        var externalTarget = Path.Combine(_root, "external");
        Directory.CreateDirectory(sub);
        Directory.CreateDirectory(externalTarget);

        File.WriteAllText(Path.Combine(source, "Game.exe"), "exe");
        var hiddenPath = Path.Combine(sub, ".hidden.dat");
        File.WriteAllText(hiddenPath, "hidden-data");
        File.SetAttributes(hiddenPath, FileAttributes.Hidden);
        File.WriteAllText(Path.Combine(sub, "debug.log"), "excluded-log");
        File.WriteAllText(Path.Combine(externalTarget, "outside.bin"), "should-not-scan");

        var junctionPath = Path.Combine(source, "linked-dir");
        var createdJunction = TryCreateJunction(junctionPath, externalTarget);

        var scanner = new FileSystemScanner();
        var options = IndexingOptions.Default() with { FollowReparsePoints = false };
        var result = scanner.Scan(source, Path.Combine(source, "Game.exe"), options, null, CancellationToken.None);

        Assert.Contains(result.Files, f => f.RelativePath == "Game.exe");
        Assert.Contains(result.Files, f => f.RelativePath == "data/.hidden.dat");
        Assert.DoesNotContain(result.Files, f => f.RelativePath.Contains("outside.bin", StringComparison.OrdinalIgnoreCase));
        if (createdJunction)
        {
            Assert.Contains(result.Warnings, w => w.Code == IndexingErrorCode.ReparsePointSkipped && w.RelativePath == "linked-dir");
        }

        var (fileCount, dirCount) = SourceQuickProbe.CountDirectEntries(sub);
        Assert.Equal(2, fileCount);
        Assert.Equal(0, dirCount);
    }

    [Fact]
    public void SourceQuickProbe_parallel_single_pass_detects_unchanged_and_directory_shape_change()
    {
        var source = Path.Combine(_root, "probe-game");
        Directory.CreateDirectory(Path.Combine(source, "assets"));
        File.WriteAllText(Path.Combine(source, "Game.exe"), "exe");
        File.WriteAllText(Path.Combine(source, "assets", "pack.bin"), "12345");

        var scanner = new FileSystemScanner();
        var scan = scanner.Scan(source, Path.Combine(source, "Game.exe"), IndexingOptions.Default(), null, CancellationToken.None);
        var game = new GameRecord
        {
            GameId = "probe-1",
            DisplayName = "Probe",
            SourceRoot = source,
            CacheRoot = Path.Combine(_root, "cache"),
            ExecutablePath = Path.Combine(source, "Game.exe"),
            WorkingDirectory = source
        };
        var files = scan.Files.Select(f => new FileEntryRecord
        {
            GameId = game.GameId,
            RelativePath = f.RelativePath,
            SizeBytes = f.SizeBytes,
            ModifiedUtc = f.ModifiedUtc,
            FileRole = f.FileRole
        }).ToList();
        var dirs = scan.Directories.Select(d => new DirectoryFingerprintRecord
        {
            GameId = game.GameId,
            RelativePath = d.RelativePath,
            DirectFileCount = d.DirectFileCount,
            DirectDirectoryCount = d.DirectDirectoryCount,
            AggregateSizeBytes = d.AggregateSizeBytes,
            LatestKnownModifiedUtc = d.LatestKnownModifiedUtc
        }).ToList();

        var probe = new SourceQuickProbe();
        Assert.Equal(SourceQuickProbeStatus.Unchanged, probe.Probe(game, files, dirs).Status);

        File.WriteAllText(Path.Combine(source, "assets", "extra.bin"), "new");
        var changed = probe.Probe(game, files, dirs);
        Assert.Equal(SourceQuickProbeStatus.Changed, changed.Status);
        Assert.Equal("source_directory_shape_changed", changed.Reason);
    }

    private static bool TryCreateJunction(string junctionPath, string targetPath)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{targetPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            proc?.WaitForExit(5000);
            return proc?.ExitCode == 0 && Directory.Exists(junctionPath);
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            var junction = Path.Combine(_root, "game", "linked-dir");
            if (Directory.Exists(junction))
            {
                try { Directory.Delete(junction); } catch { }
            }
            Directory.Delete(_root, recursive: true);
        }
    }
}
