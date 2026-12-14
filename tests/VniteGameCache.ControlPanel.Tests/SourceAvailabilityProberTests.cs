using System.Collections.Concurrent;
using VniteGameCache.ControlPanel;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel.Tests;

public sealed class SourceAvailabilityProberTests
{
    [Fact]
    public void One_refresh_probes_each_directory_and_file_once_even_for_parallel_rows()
    {
        var calls = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        bool Probe(string path) => calls.AddOrUpdate(path, 1, (_, n) => n + 1) > 0;
        var prober = new SourceAvailabilityProber(Probe, Probe);
        Parallel.For(0, 266, _ =>
        {
            prober.ProbeDirectorySource(@"\\test\share\game", @"\\test\share\game\app.exe");
            prober.ProbeArchiveSource(@"\\test\share\game.zip");
        });
        Assert.Equal(4, calls.Count);
        Assert.All(calls.Values, count => Assert.Equal(1, count));
        Assert.Equal((1, 0), prober.GetRootSummary());
    }

    [Theory]
    [InlineData(@"\\nas-server\games\Folder\GameA", @"\\nas-server\games")]
    [InlineData(@"\\nas-server\games", @"\\nas-server\games")]
    [InlineData(@"G:\Games\Title\Game.exe", @"G:\")]
    [InlineData(@"c:/work/game", @"C:\")]
    public void ExtractShareOrDriveRoot_normalizes_unc_and_drive_roots(string input, string expected)
    {
        Assert.Equal(expected, SourceAvailabilityProber.ExtractShareOrDriveRoot(input));
    }

    [Fact]
    public void Unreachable_root_is_probed_once_across_266_parallel_games()
    {
        var dirCalls = new ConcurrentBag<string>();
        var fileCalls = new ConcurrentBag<string>();
        var prober = new SourceAvailabilityProber(
            directoryExists: path =>
            {
                dirCalls.Add(path);
                return false;
            },
            fileExists: path =>
            {
                fileCalls.Add(path);
                return false;
            });

        var games = Enumerable.Range(1, 266)
            .Select(i => new GameRecord
            {
                GameId = $"game-{i:D3}",
                VniteGameId = $"vnite-{i:D3}",
                DisplayName = $"Game {i}",
                SourceRoot = $@"\\offline-nas\games\Game{i}",
                CacheRoot = $@"C:\VgcCache\Game{i}",
                ExecutablePath = $@"\\offline-nas\games\Game{i}\Game.exe",
                WorkingDirectory = $@"\\offline-nas\games\Game{i}"
            })
            .ToArray();

        Parallel.ForEach(games, new ParallelOptions { MaxDegreeOfParallelism = 8 }, game =>
        {
            var result = prober.ProbeDirectorySource(game.SourceRoot, game.ExecutablePath);
            Assert.True(result.Probed);
            Assert.False(result.RootReachable);
            Assert.False(result.SourceExists);
            Assert.False(result.ExecutableExists);
        });

        Assert.Single(dirCalls);
        Assert.Equal(@"\\offline-nas\games", dirCalls.First(), ignoreCase: true);
        Assert.Empty(fileCalls);
        Assert.Equal((0, 1), prober.GetRootSummary());
    }

    [Fact]
    public void Local_first_BuildRowsCore_does_not_probe_nas_and_does_not_falsely_flag_missing()
    {
        var tempDataRoot = Path.Combine(Path.GetTempPath(), $"vgc-local-first-{Guid.NewGuid():N}");
        var prevDataRoot = Environment.GetEnvironmentVariable("VGC_DATA_ROOT");
        Environment.SetEnvironmentVariable("VGC_DATA_ROOT", tempDataRoot);
        try
        {
            var gameId = Guid.NewGuid().ToString("D");
            var thinExe = Path.Combine(tempDataRoot, "launchers-v2", gameId, "VGC.Launcher.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(thinExe)!);
            File.WriteAllText(thinExe, "stub");

            var dirProbes = 0;
            var fileProbes = 0;
            var prober = new SourceAvailabilityProber(
                directoryExists: _ => { Interlocked.Increment(ref dirProbes); return false; },
                fileExists: _ => { Interlocked.Increment(ref fileProbes); return false; });

            var game = new GameRecord
            {
                GameId = gameId,
                VniteGameId = gameId,
                DisplayName = "Offline NAS Game",
                SourceRoot = @"\\nonexistent-nas-host-vgc-test\games\Sample",
                CacheRoot = Path.Combine(tempDataRoot, "cache", "Sample"),
                ExecutablePath = @"\\nonexistent-nas-host-vgc-test\games\Sample\Game.exe",
                WorkingDirectory = @"\\nonexistent-nas-host-vgc-test\games\Sample"
            };

            var rows = MainForm.BuildRowsCore(
                [game],
                new Dictionary<string, ArchiveSourceRecord>(),
                null,
                null,
                new Dictionary<string, string>(),
                new Dictionary<string, string>(),
                probeSources: false,
                prober: prober);

            var row = Assert.Single(rows);
            Assert.Equal(0, dirProbes);
            Assert.Equal(0, fileProbes);
            Assert.Equal("已接管", row.ManagedStatus);
            Assert.Equal("", row.Issue);

            var probedRows = MainForm.BuildRowsCore(
                [game],
                new Dictionary<string, ArchiveSourceRecord>(),
                null,
                null,
                new Dictionary<string, string>(),
                new Dictionary<string, string>(),
                probeSources: true,
                prober: prober);

            var probedRow = Assert.Single(probedRows);
            Assert.Equal(1, dirProbes);
            Assert.Equal(0, fileProbes);
            Assert.Contains("根目录不可达", probedRow.Issue);
        }
        finally
        {
            Environment.SetEnvironmentVariable("VGC_DATA_ROOT", prevDataRoot);
            if (Directory.Exists(tempDataRoot))
            {
                Directory.Delete(tempDataRoot, recursive: true);
            }
        }
    }
}
