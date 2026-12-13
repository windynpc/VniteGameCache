using VniteGameCache.Contracts;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private string BuildTaskPageText()
    {
        var lines = new List<string>
        {
            "缓存任务",
            "",
            "当前复制进度：",
            ReadLatestCopyProgress(),
            "",
            "说明：",
            "- “立即缓存”只对选中的已接管游戏执行 Agent prepare-cache。",
            "- “清除选中缓存”会走安全清除路径，默认移动到 Quarantine。",
            "- Quarantine 与缓存位于同一磁盘时，不会立即释放空间。",
            "",
            "最近活动：",
            ReadLatestActivity()
        };
        return string.Join(Environment.NewLine, lines);
    }

    private string BuildRepairPageText()
    {
        var diagnostics = ReadAdoptDiagnostics();
        var lines = new List<string>
        {
            "修复中心",
            "",
            "推荐顺序：",
            "1. 先在“游戏管理”搜索并选中问题游戏。",
            "2. 双击“问题”或右键“手动修复”，选择正确游戏根目录或启动程序。",
            "3. 点击“自动修复”让 Vnite 启动字段重新接管到 Wrapper 快捷方式。",
            "4. 点击“立即缓存”验证缓存链路。",
            "",
            "接管诊断：",
            diagnostics is null
                ? "暂无接管诊断。"
                : $"{TranslateAdoptStatus(diagnostics.Status)}；候选 {diagnostics.CandidateCount}，已接管 {diagnostics.AdoptedCount}，剩余 {diagnostics.RemainingCount}，跳过 {diagnostics.Skipped.Count}。",
            "",
            "删除语义：",
            "- “清除缓存”：只处理本地缓存。",
            "- “解除 VGC 接管并删记录”：先清除 Vnite 启动引用，再删除 VGC SQLite 记录；保留缓存、Manifest 和备份 ZIP。",
            "- “仅删孤立 VGC 记录”：仅适用于未关联 Vnite、没有 Save Profile 的记录。",
            "- “扫描过期记录/扫描重复游戏”：只生成报告，不自动删除。"
        };
        return string.Join(Environment.NewLine, lines);
    }

    private string BuildOperationPageText()
    {
        var latestLog = LatestFile(_logRoot, "*.jsonl");
        var lines = new List<string>
        {
            "操作记录",
            "",
            $"日志目录：{_logRoot}",
            $"最近日志：{latestLog ?? "无"}",
            ""
        };
        if (latestLog is null)
        {
            lines.Add("暂无日志。");
        }
        else
        {
            lines.AddRange(TailLines(latestLog, 60).Select(FormatLaunchLogLine));
        }

        return string.Join(Environment.NewLine, lines);
    }

    private string BuildSettingsPageText()
    {
        var settingsHealth = VgcSettingsStore.LoadWithDiagnostics();
        var lines = new List<string>
        {
            "设置与诊断",
            "",
            $"共享配置状态：{settingsHealth.Status}",
            $"共享配置路径：{settingsHealth.SettingsPath}",
            $"默认启动策略：{TranslateLaunchPolicyName(settingsHealth.Settings.DefaultLaunchPolicy)}",
            $"数据库路径：{SafeResolve(VgcSettingsStore.ResolveDatabasePath)}",
            $"日志目录：{_logRoot}",
            $"命令目录：{_commandsRoot}",
            $"诊断目录：{_diagnosticsRoot}",
            $"项目目录：{_projectRoot}",
            $"维护模式：{(IsMaintenanceModeEnabled() ? "已开启" : "关闭")}",
            "",
            "说明：",
            "- 控制台、Agent、Wrapper 优先读取同一份共享 settings.json。",
            "- 自检报告不会启动游戏、不会复制缓存、不会删除文件。"
        };
        if (!string.IsNullOrWhiteSpace(settingsHealth.ErrorMessage))
        {
            lines.Add("");
            lines.Add($"配置错误：{settingsHealth.ErrorMessage}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string SanitizeReportFileName(string value)
    {
        var sanitized = string.Join("_", value.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries)).Trim();
        return string.IsNullOrWhiteSpace(sanitized) ? "game" : sanitized[..Math.Min(48, sanitized.Length)];
    }
}
