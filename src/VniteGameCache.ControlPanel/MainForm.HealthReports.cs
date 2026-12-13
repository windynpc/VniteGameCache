using System.Diagnostics;
using System.Text;
using VniteGameCache.Contracts;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private void OpenAdoptDiagnosticsReport()
    {
        var diagnostics = ReadAdoptDiagnostics();
        if (diagnostics is null)
        {
            MessageBox.Show(this, "暂无接管诊断。请先点击“一键修复接管”，或重启一次 Vnite。", "接管诊断", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        Directory.CreateDirectory(_diagnosticsRoot);
        var reportPath = Path.Combine(_diagnosticsRoot, "adopt-existing-readable.txt");
        var lines = new List<string>
        {
            $"VGC 接管诊断 - {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}",
            "",
            $"状态：{TranslateAdoptStatus(diagnostics.Status)}",
            $"原因：{diagnostics.Reason}",
            $"信息：{diagnostics.Message}",
            $"错误：{diagnostics.Error}",
            $"更新时间：{diagnostics.TimestampUtc}",
            $"接管根目录：{diagnostics.Roots.Count} 个",
        };
        lines.AddRange(diagnostics.Roots.Select(root => $"- {root}"));
        lines.Add("");
        lines.Add($"可接管候选：{diagnostics.CandidateCount}，本次已接管：{diagnostics.AdoptedCount}，剩余：{diagnostics.RemainingCount}");
        if (diagnostics.Candidates.Count > 0)
        {
            lines.Add("");
            lines.Add("候选：");
            lines.AddRange(diagnostics.Candidates.Take(200).Select(item =>
                $"- {item.Name} | {item.GameId} | {item.Status} | {item.SourceRoot} | {item.ExecutablePath}"));
        }

        if (diagnostics.Skipped.Count > 0)
        {
            lines.Add("");
            lines.Add("跳过/需人工确认：");
            lines.AddRange(diagnostics.Skipped.Take(300).Select(item =>
                $"- {item.Name} | {TranslateSkipReason(item.Reason, item.Candidates.Count)} | {item.SourceRoot} | 候选：{string.Join("; ", item.Candidates.Take(8))}"));
        }

        lines.Add("");
        lines.Add("处理建议：");
        lines.Add("- 如果显示“不在接管根目录内”，把游戏根目录或分类根目录加入“接管已有 Vnite 游戏根目录”。");
        lines.Add("- 如果显示“多个启动程序不明确”，需要先在 Vnite 原游戏属性里选对真实 exe，再点“一键修复接管”。");
        lines.Add("- 如果显示“Vnite 没有记录游戏本体目录”，该条目缺少可定位的根目录，插件不能安全接管。");
        File.WriteAllLines(reportPath, lines);
        Process.Start(new ProcessStartInfo { FileName = reportPath, UseShellExecute = true });
    }

    private void OpenTakeoverResidueDiagnosticsReport()
    {
        var diagnostics = ReadTakeoverResidueDiagnostics();
        if (diagnostics is null)
        {
            MessageBox.Show(this, "暂无接管残留诊断。请先执行“扫描接管残留（Dry Run）”或“清除 VGC 启动设置（保留记录）”。", "接管残留诊断", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        Directory.CreateDirectory(_diagnosticsRoot);
        var reportPath = Path.Combine(_diagnosticsRoot, "takeover-residue-readable.txt");
        var lines = new List<string>
        {
            $"VGC 接管残留诊断 - {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}",
            "",
            $"状态：{TranslateAdoptStatus(diagnostics.Status)}",
            $"原因：{diagnostics.Reason}",
            $"错误：{diagnostics.Error}",
            $"更新时间：{diagnostics.TimestampUtc}",
            $"接管残留：{diagnostics.ResidueCount} 个",
            "",
            "语义：接管残留表示 Vnite 游戏属性仍有 VGC Wrapper/.lnk/--game-id/追踪字段，但 VGC SQLite、PluginDB 或快捷方式链路不完整。",
            ""
        };
        if (diagnostics.Residues.Count == 0)
        {
            lines.Add("- 未发现接管残留。");
        }
        else
        {
            foreach (var item in diagnostics.Residues.Take(500))
            {
                lines.Add($"- {item.Name} | {item.GameId}");
                lines.Add($"  SourceRoot: {item.SourceRoot}");
                lines.Add($"  Launcher: {item.LauncherPath}");
                lines.Add($"  Shortcut: {item.ShortcutPath}");
                lines.Add($"  Evidence: {string.Join("; ", item.Evidence.Take(8))}");
            }
        }

        lines.Add("");
        lines.Add("建议操作：");
        lines.Add("- 先对少量游戏执行“清除 VGC 启动设置（保留记录）”。");
        lines.Add("- 清除后状态会回到待检测；再执行“清除后重新检测并接管”或“一键修复接管”。");
        lines.Add("- 多启动程序游戏不会自动选第一个，需要在手动修复里确认。");
        File.WriteAllLines(reportPath, lines);
        Process.Start(new ProcessStartInfo { FileName = reportPath, UseShellExecute = true });
    }

    private void OpenTakeoverConsistencyDiagnosticsReport()
    {
        var latestPath = Path.Combine(_diagnosticsRoot, "takeover-consistency-latest.json");
        var actionablePath = Path.Combine(_diagnosticsRoot, "takeover-consistency-actionable.json");
        var sourcePath = File.Exists(actionablePath) ? actionablePath : latestPath;
        if (!File.Exists(sourcePath))
        {
            MessageBox.Show(this, "暂无接管一致性诊断。请先点击“检查接管一致性”。", "接管一致性诊断", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        Directory.CreateDirectory(_diagnosticsRoot);
        var reportPath = Path.Combine(_diagnosticsRoot, "takeover-consistency-readable.txt");
        var lines = new List<string>
        {
            $"VGC 接管一致性诊断 - {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}",
            "",
            "说明：此报告来自插件统一 TakeoverConsistencyService。它不会删除源游戏、封面、标签或存档。",
            "",
            File.ReadAllText(sourcePath)
        };
        File.WriteAllLines(reportPath, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        Process.Start(new ProcessStartInfo { FileName = reportPath, UseShellExecute = true });
    }

    private void OpenHealthCheckReport()
    {
        Directory.CreateDirectory(_diagnosticsRoot);
        var reportPath = Path.Combine(_diagnosticsRoot, "health-check.txt");
        File.WriteAllLines(reportPath, BuildHealthCheckReport());
        Process.Start(new ProcessStartInfo { FileName = reportPath, UseShellExecute = true });
    }

    private List<string> BuildHealthCheckReport()
    {
        var lines = new List<string>
        {
            $"VGC 自检报告 - {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}",
            "",
            "结论：此报告只做配置与文件存在性检查，不会启动游戏、不会复制缓存、不会删除文件。",
            ""
        };
        var settingsHealth = VgcSettingsStore.LoadWithDiagnostics();
        lines.Add($"共享配置：{settingsHealth.Status}");
        lines.Add($"共享配置路径：{settingsHealth.SettingsPath}");
        if (!string.IsNullOrWhiteSpace(settingsHealth.ErrorMessage)) lines.Add($"共享配置错误：{settingsHealth.ErrorMessage}");
        var launchMode = VgcSettingsStore.ParseLaunchMode(settingsHealth.Settings.DefaultLaunchMode);
        lines.Add($"默认启动模式：{launchMode switch
        {
            VgcLaunchMode.TranslationPreferred => "翻译 EXE 优先",
            VgcLaunchMode.MTool => "MTool 启动优先",
            _ => "直接启动"
        }}");
        if (launchMode == VgcLaunchMode.MTool)
        {
            var mtoolPath = settingsHealth.Settings.MToolExecutablePath;
            lines.Add($"MTool 路径：{mtoolPath ?? "未配置"} | {(!string.IsNullOrWhiteSpace(mtoolPath) && File.Exists(mtoolPath) ? "存在" : "不可用")}");
        }
        lines.Add($"数据库路径：{SafeResolve(VgcSettingsStore.ResolveDatabasePath)}");
        lines.Add($"日志目录：{_logRoot} | {(Directory.Exists(_logRoot) ? "存在" : "不存在")}");
        lines.Add($"命令目录：{_commandsRoot} | {(Directory.Exists(_commandsRoot) ? "存在" : "不存在")}");
        lines.Add($"诊断目录：{_diagnosticsRoot} | {(Directory.Exists(_diagnosticsRoot) ? "存在" : "不存在")}");
        lines.Add("");

        var binRoot = AppContext.BaseDirectory;
        lines.Add($"控制台目录：{binRoot}");
        AddFileCheck(lines, "Agent", Path.Combine(binRoot, "VniteGameCache.Agent.exe"));
        AddFileCheck(lines, "Wrapper", Path.Combine(binRoot, "VniteGameCache.Wrapper.exe"));
        AddFileCheck(lines, "ControlPanel", Path.Combine(binRoot, "VniteGameCache.ControlPanel.exe"));
        lines.Add("");

        var distBinRoot = Path.Combine(_projectRoot, "dist", "current", "bin");
        lines.Add("本地构建输出与 dist/current（须先完成正式构建）：");
        foreach (var component in new[] { "Agent", "Wrapper", "ControlPanel" })
        {
            var targetFramework = component is "ControlPanel" or "Wrapper" ? "net10.0-windows" : "net10.0";
            var fileName = $"VniteGameCache.{component}.dll";
            AddFileComparison(lines, component,
                Path.Combine(_projectRoot, "src", $"VniteGameCache.{component}", "bin", "Release", targetFramework, fileName),
                Path.Combine(distBinRoot, fileName));
        }
        lines.Add($"当前控制台来自 dist/current：{Path.GetFullPath(binRoot).TrimEnd(Path.DirectorySeparatorChar).Equals(Path.GetFullPath(distBinRoot).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)}");
        lines.Add("");

        var installedManifest = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "vnite",
            "app",
            "plugins",
            "vnite-game-cache",
            "package.json");
        if (!File.Exists(installedManifest))
        {
            installedManifest = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "vnite",
                "app",
                "plugins",
                "vnite-game-cache",
                "manifest.json");
        }
        lines.Add($"已安装插件：{ReadInstalledPluginVersion() ?? "未发现"}");
        lines.Add($"已安装插件清单：{installedManifest} | {(File.Exists(installedManifest) ? "存在" : "不存在")}");
        var installedPluginRoot = Path.GetDirectoryName(installedManifest)!;
        var distPluginRoot = Path.Combine(_projectRoot, "dist", "current", "plugin");
        foreach (var fileName in new[] { "index.js", "manifest.json", "package.json" })
            AddFileComparison(lines, $"插件 {fileName}", Path.Combine(distPluginRoot, fileName), Path.Combine(installedPluginRoot, fileName));
        lines.Add(Process.GetProcessesByName("Vnite").Length > 0
            ? "Vnite 运行中：磁盘文件比对不能证明当前进程已重新加载插件。"
            : "Vnite 未运行：下次启动后才可验证进程实际加载状态。");
        lines.Add("");

        var latestAdopt = Path.Combine(_diagnosticsRoot, "adopt-existing-latest.json");
        var actionableAdopt = Path.Combine(_diagnosticsRoot, "adopt-existing-actionable.json");
        AddFileCheck(lines, "最近接管诊断", latestAdopt);
        AddFileCheck(lines, "待处理接管诊断", actionableAdopt);
        lines.Add("");
        lines.Add("最近活动：");
        lines.Add(ReadLatestActivity());
        lines.Add("");
        lines.Add("复制进度：");
        lines.Add(ReadLatestCopyProgress());
        return lines;
    }
}
