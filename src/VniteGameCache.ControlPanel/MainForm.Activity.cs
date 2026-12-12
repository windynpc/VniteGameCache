using System.Diagnostics;
using System.Text.Json;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private void OpenLatestLaunchDetail()
    {
        var latestLog = LatestFile(_logRoot, "*.jsonl");
        if (latestLog is null)
        {
            MessageBox.Show(this, "暂无启动日志。", "VGC 控制台", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var detailPath = Path.Combine(_diagnosticsRoot, "latest-launch-detail.txt");
        Directory.CreateDirectory(_diagnosticsRoot);
        var lines = TailLines(latestLog, 80)
            .Select(FormatLaunchLogLine)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .ToList();
        File.WriteAllLines(detailPath, lines.Count == 0 ? [$"最近日志无可解析事件：{latestLog}"] : lines);
        Process.Start(new ProcessStartInfo { FileName = detailPath, UseShellExecute = true });
    }

    private static void OpenFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        if (!Directory.Exists(folder))
        {
            MessageBox.Show($"目录不存在或当前不可访问：{folder}", "VGC 控制台", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = Quote(folder),
            UseShellExecute = true
        });
    }

    private static void OpenFileLocation(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            MessageBox.Show($"文件不存在或当前不可访问：{filePath}", "VGC 控制台", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"/select,{Quote(filePath)}",
            UseShellExecute = true
        });
    }

    private string ReadLatestActivity()
    {
        if (!Directory.Exists(_logRoot))
        {
            return "暂无日志";
        }

        var latestLog = Directory.EnumerateFiles(_logRoot, "*.jsonl")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        if (latestLog is null)
        {
            return "暂无日志";
        }

        var lastLine = File.ReadLines(latestLog).LastOrDefault(line => !string.IsNullOrWhiteSpace(line));
        if (lastLine is null)
        {
            return $"日志存在，但暂无事件：{latestLog}";
        }

        try
        {
            using var document = JsonDocument.Parse(lastLine);
            var root = document.RootElement;
            var component = GetString(root, "component") ?? "plugin";
            var eventName = GetString(root, "event") ?? "unknown";
            var result = GetString(root, "result") ?? "";
            var time = GetString(root, "timestamp_utc") ?? "";
            return $"{component} / {eventName} / {result} / {time}";
        }
        catch (JsonException)
        {
            return $"最近日志：{latestLog}";
        }
    }

    private string ReadLatestCopyProgress()
    {
        var latestProgress = LatestFile(_logRoot, "*.progress.json");
        if (latestProgress is not null)
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(latestProgress));
                var root = document.RootElement;
                var phase = GetString(root, "phase") ?? "Copying";
                var copiedBytes = GetLong(root, "copied_bytes");
                var totalBytes = GetLong(root, "total_bytes");
                var copiedFiles = GetInt(root, "copied_files");
                var totalFiles = GetInt(root, "total_files");
                var speed = GetDouble(root, "bytes_per_second");
                var currentFile = GetString(root, "current_file");
                var percent = totalBytes <= 0 ? 0 : Math.Clamp((int)Math.Round(copiedBytes * 100d / totalBytes), 0, 100);
                var remainingFiles = Math.Max(0, totalFiles - copiedFiles);
                var remainingSeconds = speed > 0 && totalBytes > copiedBytes ? (totalBytes - copiedBytes) / speed : 0;
                var remainingText = remainingSeconds > 0 ? $"，预计 {FormatDuration(TimeSpan.FromSeconds(remainingSeconds))}" : string.Empty;
                var fileText = string.IsNullOrWhiteSpace(currentFile) ? string.Empty : $"，当前 {Path.GetFileName(currentFile)}";
                if (phase.Equals("Completed", StringComparison.OrdinalIgnoreCase))
                {
                    return $"复制完成：{totalFiles:N0} 个文件，{ToMb(totalBytes):N0} MB";
                }

                return $"{TranslateCopyPhase(phase)} {percent}%（估算），{speed / 1024 / 1024:N1} MB/s，剩余约 {remainingFiles:N0} 个文件{remainingText}{fileText}";
            }
            catch (Exception error) when (error is IOException or JsonException)
            {
            }
        }

        var latestRobocopyLog = LatestFile(_logRoot, "*.robocopy.log");
        if (latestRobocopyLog is null) return "暂无复制任务";

        var progress = TailLines(latestRobocopyLog, 80)
            .Select(ExtractPercent)
            .Where(value => value is not null)
            .LastOrDefault();
        var updated = File.GetLastWriteTime(latestRobocopyLog).ToString("yyyy-MM-dd HH:mm:ss");
        return progress is null
            ? $"最近复制日志：{Path.GetFileName(latestRobocopyLog)}，更新时间 {updated}"
            : $"{Path.GetFileName(latestRobocopyLog)}：{progress}% ，更新时间 {updated}";
    }

    private IReadOnlyDictionary<string, string> ReadLaunchStates(Dictionary<string, string> launchEvidence)
    {
        var states = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(_logRoot)) return states;

        foreach (var log in Directory.EnumerateFiles(_logRoot, "*.jsonl").OrderByDescending(File.GetLastWriteTimeUtc).Take(3).Reverse())
        {
            foreach (var line in TailLines(log, 250))
            {
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement;
                    var gameId = GetString(root, "game_id") ?? GetString(root, "gameId");
                    if (string.IsNullOrWhiteSpace(gameId)) continue;
                    if (GetString(root, "component") != "wrapper") continue;
                    var eventName = GetString(root, "event") ?? "";
                    if (eventName == "received_request") launchEvidence.Remove(gameId);
                    if (eventName == "launch_mode_resolved")
                    {
                        var mode = GetString(root, "result") ?? "";
                        var target = GetString(root, "executable_path") ?? "";
                        var reason = GetString(root, "error") ?? "";
                        launchEvidence[gameId] = $"解析为 {mode}；跟踪目标：{target}；{reason}";
                    }
                    else if (eventName == "game_started")
                    {
                        var pid = GetInt(root, "process_id");
                        var time = GetString(root, "timestamp_utc") ?? "";
                        launchEvidence[gameId] = $"{launchEvidence.GetValueOrDefault(gameId, "未记录解析结果")}；启动已发起，PID {pid}，{time}（游戏画面待验证）";
                    }
                    else if (eventName == "game_process_tree_exited")
                    {
                        launchEvidence[gameId] = $"{launchEvidence.GetValueOrDefault(gameId, "未记录解析结果")}；监控已结束（派生进程待验证）";
                    }
                    if (eventName is "received_request" or "agent_started" or "agent_ready" or "launch_mode_resolved" or "game_started" or "game_process_tree_exited" or "launch_failed" or "agent_rejected" or "duplicate_launch_ignored")
                        states[gameId] = TranslateLaunchEvent(eventName);
                }
                catch (JsonException)
                {
                }
            }
        }

        return states;
    }

    private static string TranslateLaunchEvent(string eventName) => eventName switch
    {
        "received_request" => "收到启动请求",
        "agent_started" => "Agent 已启动",
        "agent_ready" => "缓存已就绪",
        "game_started" => "游戏进程已启动（画面待确认）",
        "launch_mode_resolved" => "启动模式已解析",
        "game_process_tree_exited" => "监控已结束，派生进程待验证",
        "wrapper_detached" => "已交给游戏进程",
        "duplicate_launch_ignored" => "已在运行，忽略重复启动",
        "launch_failed" => "启动失败",
        "agent_rejected" => "Agent 拒绝",
        "cache_executable_missing" => "缓存启动程序缺失",
        _ => eventName
    };

    private static string FormatLaunchLogLine(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var time = GetString(root, "timestamp_utc") ?? "";
            var gameId = GetString(root, "game_id") ?? "";
            var component = GetString(root, "component") ?? "";
            var eventName = GetString(root, "event") ?? "";
            var result = GetString(root, "result") ?? "";
            var executable = GetString(root, "executable_path") ?? "";
            var error = GetString(root, "error") ?? "";
            return $"{time} | {gameId} | {component} | {TranslateLaunchEvent(eventName)} | {result} | {executable} | {error}";
        }
        catch (JsonException)
        {
            return line;
        }
    }
}
