using VniteGameCache.ControlPanel;

namespace VniteGameCache.ControlPanel.Tests;

public sealed class UiFeatureRegistryTests
{
    [Fact]
    public void RegistryContainsRequiredPhase72Entrypoints()
    {
        var requiredIds = new[]
        {
            "launch",
            "diagnose",
            "auto_repair",
            "manual_repair",
            "prepare_cache",
            "verify_cache",
            "refresh_cache",
            "clear_cache",
            "delete_plugin_record",
            "clear_takeover_properties",
            "clear_takeover_and_readopt",
            "takeover_consistency_check",
            "safe_takeover_repair",
            "batch_readopt",
            "unmanage",
            "readopt",
            "suspend",
            "ignore",
            "unignore",
            "delete_from_vnite",
            "change_source_root",
            "change_cache_root",
            "change_executable",
            "change_launch_mode",
            "rebuild_shortcut",
            "open_logs",
            "launch_session",
            "scan_obsolete",
            "scan_duplicates",
            "operation",
            "snapshot",
            "rollback",
            "backup",
            "restore",
            "self_check",
            "adopt_diagnostics",
            "maintenance"
        };

        var actualIds = UiFeatureRegistry.Features.Where(feature => feature.MustExist).Select(feature => feature.Id).ToHashSet();

        foreach (var requiredId in requiredIds)
        {
            Assert.Contains(requiredId, actualIds);
        }
    }

    [Fact]
    public void CleanupDeleteAndIgnoreAreSeparateFeatures()
    {
        var delete = UiFeatureRegistry.Features.Single(feature => feature.Id == "delete_plugin_record");
        var ignore = UiFeatureRegistry.Features.Single(feature => feature.Id == "ignore");

        Assert.NotEqual(delete.Id, ignore.Id);
        Assert.Equal("仅删孤立 VGC 记录（高级）", delete.Name);
        Assert.Equal("永久忽略", ignore.Name);
        Assert.DoesNotContain("忽略", delete.PrimaryEntry);
        Assert.NotEqual(delete.PrimaryEntry, ignore.PrimaryEntry);
    }

    [Fact]
    public void ProgramExposesFixedCleanupDeleteButtonAndMenuEntries()
    {
        var source = ReadControlPanelSource();

        foreach (var label in new[]
                 {
                     "清理 / 删除 ▼",
                     "清除缓存",
                     "删除插件记录",
                     "清除 VGC 启动设置（保留记录）",
                     "清除后重新检测并接管",
                     "检查接管一致性",
                     "一键安全修复",
                     "批量重新接管",
                     "仅删孤立 VGC 记录（高级）",
                     "解除 VGC 接管并删记录（保留缓存）",
                     "解除接管",
                     "永久忽略",
                     "取消忽略",
                     "从 Vnite 删除（高级危险操作）"
                 })
        {
            Assert.Contains(label, source);
        }
        Assert.DoesNotContain("完全重置当前游戏", source);
    }

    [Fact]
    public void ProgramExposesBatchCleanupDeleteEntries()
    {
        var source = ReadControlPanelSource();

        foreach (var label in new[]
                 {
                     "批量清除缓存",
                     "批量扫描接管残留",
                     "批量清除接管属性",
                     "批量清除后重新接管",
                     "批量解除 VGC 接管并删记录",
                     "批量仅删孤立 VGC 记录",
                     "批量解除接管",
                     "批量永久忽略",
                 })
        {
            Assert.Contains(label, source);
        }
    }

    private static string ReadControlPanelSource()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "VniteGameCache.ControlPanel", "Program.cs");
            if (File.Exists(candidate))
            {
                var root = Path.GetDirectoryName(candidate)!;
                var parts = Directory.EnumerateFiles(root, "MainForm.*.cs").Prepend(candidate);
                return string.Join(Environment.NewLine, parts.Select(File.ReadAllText));
            }
            directory = directory.Parent;
        }

        throw new FileNotFoundException("Could not locate src/VniteGameCache.ControlPanel/Program.cs from test output.");
    }
}
