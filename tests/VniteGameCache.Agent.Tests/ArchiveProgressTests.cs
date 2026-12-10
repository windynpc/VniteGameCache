using System.IO.Compression;
using System.Text.Json;
using VniteGameCache.Agent;
using VniteGameCache.Caching;
using VniteGameCache.Persistence;

namespace VniteGameCache.Agent.Tests;

public sealed class ArchiveProgressTests
{
    [Fact]
    public async Task Parses_carriage_return_delimited_percentage_frames()
    {
        var frames = new List<int?>();
        using var reader = new StringReader("  0M Scan fixture\r         \r  0%\r 37% 3 - Game.exe\r\n100%\r");
        await SevenZipProgress.ReadAsync(reader, frames.Add);
        Assert.Equal(new int?[] { null, 0, 37, 100 }, frames);
    }

    [Theory]
    [InlineData("  20")]
    [InlineData("  20%")]
    [InlineData(" 999%\r")]
    [InlineData("File name includes 13%\r")]
    public async Task Unrecognized_or_unterminated_output_becomes_indeterminate(string output)
    {
        var frames = new List<int?>();
        using var reader = new StringReader(" 12%\r" + output);
        await SevenZipProgress.ReadAsync(reader, frames.Add);
        Assert.Equal(new int?[] { 12, null }, frames);
    }

    [Fact]
    public async Task Concurrent_requests_publish_independent_snapshots()
    {
        using var fixture = new ArchiveFixture();
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var first = new ArchiveProgressSnapshot(fixture.LogRoot, firstId);
        var second = new ArchiveProgressSnapshot(fixture.LogRoot, secondId);
        var firstPath = ArchiveProgressSnapshot.GetPath(fixture.LogRoot, firstId);
        var secondPath = ArchiveProgressSnapshot.GetPath(fixture.LogRoot, secondId);

        await Task.WhenAll(
            Task.Run(() => first.Report("extracting", 37)),
            Task.Run(() => second.Report("extracting")));

        using var firstJson = JsonDocument.Parse(File.ReadAllText(firstPath));
        using var secondJson = JsonDocument.Parse(File.ReadAllText(secondPath));
        Assert.Equal(firstId, firstJson.RootElement.GetProperty("request_id").GetGuid());
        Assert.Equal(37, firstJson.RootElement.GetProperty("percent").GetInt32());
        Assert.False(firstJson.RootElement.GetProperty("is_indeterminate").GetBoolean());
        Assert.Equal(secondId, secondJson.RootElement.GetProperty("request_id").GetGuid());
        Assert.Equal(JsonValueKind.Null, secondJson.RootElement.GetProperty("percent").ValueKind);
        Assert.True(secondJson.RootElement.GetProperty("is_indeterminate").GetBoolean());
        Assert.False(secondJson.RootElement.TryGetProperty("bytes_per_second", out _));
        Assert.False(secondJson.RootElement.TryGetProperty("eta_seconds", out _));
        first.Report("verifying");
        using var verifying = JsonDocument.Parse(File.ReadAllText(firstPath));
        Assert.Equal("verifying", verifying.RootElement.GetProperty("phase").GetString());
        Assert.True(verifying.RootElement.GetProperty("is_indeterminate").GetBoolean());
        Assert.Equal(2, Directory.GetFiles(fixture.LogRoot).Length);
    }

    [Fact]
    public async Task Cancelled_extraction_removes_read_only_stage_and_records_terminal_phase()
    {
        const string defaultSevenZip = @"C:\Program Files\7-Zip\7z.exe";
        if (!File.Exists(Environment.GetEnvironmentVariable("VGC_7ZIP_PATH") ?? defaultSevenZip)) return;

        using var fixture = new ArchiveFixture();
        using var cancellation = new CancellationTokenSource();
        var requestId = Guid.NewGuid();
        string? readOnlyFile = null;
        try
        {
            var result = await ArchiveCachePreparer.PrepareWithProgressAsync(fixture.Game, fixture.Source, 0,
                new ArchiveProgressSnapshot(fixture.LogRoot, requestId), (start, report, token) =>
                {
                    Assert.Contains("-bsp1", start.ArgumentList);
                    var stage = start.ArgumentList.Single(argument => argument.StartsWith("-o", StringComparison.Ordinal))[2..];
                    readOnlyFile = Path.Combine(Directory.CreateDirectory(Path.Combine(stage, "nested")).FullName, "Game.exe");
                    File.WriteAllText(readOnlyFile, "partial extract");
                    File.SetAttributes(readOnlyFile, File.GetAttributes(readOnlyFile) | FileAttributes.ReadOnly);
                    report(17);
                    cancellation.Cancel();
                    return Task.FromCanceled(token);
                }, cancellation.Token);

            Assert.NotNull(readOnlyFile);
            Assert.Equal(CacheResultStatus.Cancelled, result.Status);
            Assert.False(File.Exists(readOnlyFile));
            Assert.False(Directory.Exists(fixture.Game.CacheRoot));
            Assert.Empty(Directory.GetFileSystemEntries(fixture.Root, ".vgc-archive-stage-*"));
            using var receipt = JsonDocument.Parse(File.ReadAllText(ArchiveProgressSnapshot.GetPath(fixture.LogRoot, requestId)));
            Assert.Equal("cancelled", receipt.RootElement.GetProperty("phase").GetString());
            Assert.False(receipt.RootElement.GetProperty("is_indeterminate").GetBoolean());
        }
        finally
        {
            if (File.Exists(readOnlyFile)) File.SetAttributes(readOnlyFile, FileAttributes.Normal);
        }
    }

    private sealed class ArchiveFixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("vgc-sevenzip-progress-").FullName;
        public string LogRoot => Path.Combine(Root, "logs");
        public GameRecord Game { get; }
        public ArchiveSourceRecord Source { get; }

        public ArchiveFixture()
        {
            var id = Guid.NewGuid().ToString();
            var archive = Path.Combine(Root, "fixture.zip");
            using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            using (var payload = zip.CreateEntry("nested/Game.exe").Open())
            {
                payload.WriteByte(42);
            }

            var cache = Path.Combine(Root, "cache");
            Game = new GameRecord
            {
                GameId = id, DisplayName = "Fixture", SourceRoot = archive, CacheRoot = cache,
                ExecutablePath = Path.Combine(cache, "nested", "Game.exe"), WorkingDirectory = cache
            };
            var info = new FileInfo(archive);
            Source = new ArchiveSourceRecord
            {
                GameId = id, ArchivePath = archive, ExecutableRelativePath = "nested/Game.exe",
                ExpandedBytes = 1, FileCount = 1, ArchiveSizeBytes = info.Length,
                ArchiveLastWriteUtc = info.LastWriteTimeUtc
            };
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
