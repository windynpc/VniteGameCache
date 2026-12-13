namespace VniteGameCache.ControlPanel.Tests;

public sealed class SaveRadarAndImportTests
{
    [Fact]
    public void RadarId_always_prefers_internal_game_id_over_vnite_id()
    {
        var internalId = Guid.NewGuid().ToString("D");
        var vniteId = Guid.NewGuid().ToString("D");

        Assert.Equal(internalId, MainForm.RadarId(vniteId, internalId));
        Assert.Equal(internalId, MainForm.RadarId(string.Empty, internalId));
        Assert.Equal(vniteId, MainForm.RadarId(vniteId, string.Empty));
    }

    [Fact]
    public void SaveManagement_requests_vnite_save_path_only_after_confirmation_and_import()
    {
        var repoRoot = FindRepoRoot();
        var source = File.ReadAllText(Path.Combine(repoRoot, "src", "VniteGameCache.ControlPanel", "MainForm.SaveManagement.cs"));
        var confirmIndex = source.IndexOf("if (confirm != DialogResult.Yes) return;", StringComparison.Ordinal);
        var importIndex = source.IndexOf("service.Import(", StringComparison.Ordinal);
        var requestIndex = source.IndexOf("RequestAppendVniteSavePath(", StringComparison.Ordinal);

        Assert.True(confirmIndex > 0);
        Assert.True(importIndex > confirmIndex);
        Assert.True(requestIndex > importIndex);
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "VniteGameCache.sln"))) return directory.FullName;
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate VniteGameCache.sln");
    }
}
