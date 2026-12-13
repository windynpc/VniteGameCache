namespace VniteGameCache.Wrapper.Tests;

public sealed class ArchitectureDecouplingTests
{
    [Fact]
    public void Wrapper_does_not_reference_Agent_and_ControlPanel_does_not_reference_Wrapper()
    {
        var repoRoot = FindRepoRoot();
        var wrapperProject = File.ReadAllText(Path.Combine(repoRoot, "src", "VniteGameCache.Wrapper", "VniteGameCache.Wrapper.csproj"));
        var controlPanelProject = File.ReadAllText(Path.Combine(repoRoot, "src", "VniteGameCache.ControlPanel", "VniteGameCache.ControlPanel.csproj"));
        var launchingProject = File.ReadAllText(Path.Combine(repoRoot, "src", "VniteGameCache.Launching", "VniteGameCache.Launching.csproj"));

        Assert.DoesNotContain("VniteGameCache.Agent.csproj", wrapperProject, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("VniteGameCache.Launching.csproj", wrapperProject, StringComparison.OrdinalIgnoreCase);

        Assert.DoesNotContain("VniteGameCache.Wrapper.csproj", controlPanelProject, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("VniteGameCache.Launching.csproj", controlPanelProject, StringComparison.OrdinalIgnoreCase);

        Assert.DoesNotContain("UseWindowsForms", launchingProject, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("VniteGameCache.Agent.csproj", launchingProject, StringComparison.OrdinalIgnoreCase);
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "VniteGameCache.sln")))
            {
                return directory.FullName;
            }
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate VniteGameCache.sln");
    }
}
