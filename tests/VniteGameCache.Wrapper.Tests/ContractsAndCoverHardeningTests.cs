using System.Drawing;
using System.Drawing.Imaging;
using VniteGameCache.Contracts;
using VniteGameCache.Launching;
using VniteGameCache.Persistence;

namespace VniteGameCache.Wrapper.Tests;

public sealed class ContractsAndCoverHardeningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vgc-contracts-cover-" + Guid.NewGuid().ToString("N"));

    public ContractsAndCoverHardeningTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void VgcPaths_and_VgcSettingsStore_honor_VGC_DATA_ROOT_for_all_subpaths()
    {
        var prevDataRoot = Environment.GetEnvironmentVariable("VGC_DATA_ROOT");
        var prevSettings = Environment.GetEnvironmentVariable("VGC_SETTINGS_PATH");
        var prevDb = Environment.GetEnvironmentVariable("VGC_DB_PATH");
        try
        {
            var customRoot = Path.Combine(_root, "sandbox-data");
            Environment.SetEnvironmentVariable("VGC_DATA_ROOT", customRoot);
            Environment.SetEnvironmentVariable("VGC_SETTINGS_PATH", null);
            Environment.SetEnvironmentVariable("VGC_DB_PATH", null);

            Assert.Equal(Path.GetFullPath(customRoot), VgcPaths.DataRoot);
            Assert.Equal(Path.GetFullPath(customRoot), VgcSettingsStore.LocalAppDataRoot);
            Assert.StartsWith(Path.GetFullPath(customRoot), VgcSettingsStore.ResolveLogRoot(), StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(Path.GetFullPath(customRoot), VgcSettingsStore.ResolveDatabasePath(), StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(Path.GetFullPath(customRoot), DatabaseOptions.Default().DatabasePath, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("VGC_DATA_ROOT", prevDataRoot);
            Environment.SetEnvironmentVariable("VGC_SETTINGS_PATH", prevSettings);
            Environment.SetEnvironmentVariable("VGC_DB_PATH", prevDb);
        }
    }

    [Fact]
    public void Oversized_cover_over_256KiB_is_scaled_in_memory_instead_of_dropped()
    {
        var coverPath = Path.Combine(_root, "large-cover.bmp");
        using (var bitmap = new Bitmap(600, 800, PixelFormat.Format24bppRgb))
        {
            using (var g = Graphics.FromImage(bitmap))
            {
                g.Clear(Color.CornflowerBlue);
            }
            bitmap.Save(coverPath, ImageFormat.Bmp);
        }

        Assert.True(new FileInfo(coverPath).Length > 262144, "Test cover must exceed 256 KiB");

        var scaledBytes = PreparationArtwork.LoadAndScaleCover(coverPath);
        Assert.NotNull(scaledBytes);
        Assert.True(scaledBytes!.Length > 0);
        using var stream = new MemoryStream(scaledBytes);
        using var decoded = Image.FromStream(stream);
        Assert.True(decoded.Width <= 144);
        Assert.True(decoded.Height <= 192);
    }

    [Fact]
    public void LaunchFeedback_sets_structured_SessionExitStatus_for_all_outcomes()
    {
        var feedback = new LaunchFeedback
        {
            Preparation = "CacheAlreadyReady",
            PreferredMode = VgcLaunchMode.Direct,
            Plan = new ResolvedLaunchPlan(VgcLaunchMode.Direct, new LaunchProcessSpec("Game.exe", ".", []), [], "Game.exe", false, false, false, [], "ok")
        };

        Assert.Equal(SessionExitStatus.Running, feedback.Create(null).ExitStatus);
        Assert.Equal(SessionExitStatus.NormalExit, feedback.Create(new LaunchResult { RequestId = Guid.NewGuid(), GameId = "g", Success = true, ExitCode = 0 }).ExitStatus);
        Assert.Equal(SessionExitStatus.Cancelled, feedback.Create(new LaunchResult { RequestId = Guid.NewGuid(), GameId = "g", Success = false, ExitCode = 50 }).ExitStatus);
        Assert.Equal(SessionExitStatus.LaunchFailed, feedback.Create(new LaunchResult { RequestId = Guid.NewGuid(), GameId = "g", Success = false, ExitCode = 22 }).ExitStatus);

        feedback.UserStopped = true;
        var stoppedReceipt = feedback.Create(new LaunchResult { RequestId = Guid.NewGuid(), GameId = "g", Success = true, ExitCode = 0 });
        Assert.Equal(SessionExitStatus.UserStopped, stoppedReceipt.ExitStatus);
        Assert.Contains("已停止并恢复 Ready", stoppedReceipt.Line);
    }
}
