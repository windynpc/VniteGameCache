using System.Text.Json;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private static string? GetString(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }

    private static int GetInt(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var property)) return 0;
        return property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var value) ? value : 0;
    }

    private static long GetLong(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var property)) return 0;
        return property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out var value) ? value : 0;
    }

    private static double GetDouble(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var property)) return 0;
        return property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out var value) ? value : 0;
    }

    private static string TranslateAdoptStatus(string status) => status switch
    {
        "ok" => "正常",
        "needs_action" => "需要处理",
        "unavailable" => "Vnite 接口不可用",
        "error" => "失败",
        _ => string.IsNullOrWhiteSpace(status) ? "未知" : status
    };

    private static string SafeResolve(Func<string> action)
    {
        try
        {
            return action();
        }
        catch (Exception error)
        {
            return $"读取失败：{error.Message}";
        }
    }

    private static void AddFileCheck(List<string> lines, string name, string path)
    {
        lines.Add($"{name}：{path} | {(File.Exists(path) ? "存在" : "不存在")}");
    }

    private static void AddFileComparison(List<string> lines, string name, string first, string second)
    {
        lines.Add($"{name}：构建/发布 {first} | 当前/安装 {second}");
        if (!File.Exists(first) || !File.Exists(second))
        {
            lines.Add("  无法比较：至少一个文件不存在");
            return;
        }

        try
        {
            using var firstStream = File.OpenRead(first);
            using var secondStream = File.OpenRead(second);
            var firstHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(firstStream));
            var secondHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(secondStream));
            lines.Add($"  SHA256：{firstHash} / {secondHash} | {(firstHash == secondHash ? "一致" : "不一致")}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            lines.Add($"  校验失败：{error.Message}");
        }
    }

    private static IEnumerable<string> TailLines(string path, int maxLines)
    {
        var queue = new Queue<string>();
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            queue.Enqueue(line);
            while (queue.Count > maxLines) queue.Dequeue();
        }

        return queue;
    }

    private static string? LatestFile(string root, string pattern)
    {
        return Directory.Exists(root)
            ? Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
            : null;
    }

    private static string TranslateCopyPhase(string phase) => phase switch
    {
        "Copying" => "正在复制",
        "Verifying" => "正在验证",
        "Failed" => "复制失败",
        "Cancelled" => "复制已取消",
        _ => phase
    };

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalHours >= 1) return $"{(int)duration.TotalHours} 小时 {duration.Minutes} 分";
        if (duration.TotalMinutes >= 1) return $"{(int)duration.TotalMinutes} 分 {duration.Seconds} 秒";
        return $"{Math.Max(1, duration.Seconds)} 秒";
    }

    private static int? ExtractPercent(string line)
    {
        var match = System.Text.RegularExpressions.Regex.Match(line, @"(?<!\d)(\d{1,3})%");
        if (!match.Success) return null;
        var value = int.Parse(match.Groups[1].Value);
        return value is >= 0 and <= 100 ? value : null;
    }

    private static bool IsTestGame(GameRecord game)
    {
        var text = $"{game.GameId} {game.DisplayName} {game.SourceRoot} {game.CacheRoot}";
        return text.Contains("TestGame", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("VGC Renderer Test", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("中文 空格 Game", StringComparison.OrdinalIgnoreCase);
    }

    private static string FindLauncherShortcutPath(string gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId)) return "";
        var launcherRoot = Path.Combine(VgcSettingsStore.LocalAppDataRoot, "launchers");
        if (!Directory.Exists(launcherRoot)) return "";
        return Directory.EnumerateFiles(launcherRoot, "*.lnk")
            .FirstOrDefault(path =>
                Path.GetFileName(path).Contains(gameId, StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(path).Equals($"{gameId}.lnk", StringComparison.OrdinalIgnoreCase)) ?? "";
    }

    private static bool IsPathUnder(string value, string root)
    {
        if (string.IsNullOrWhiteSpace(value) || string.IsNullOrWhiteSpace(root)) return false;
        var normalizedValue = Normalize(value);
        var normalizedRoot = Normalize(root);
        return normalizedValue.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
               normalizedValue.StartsWith($"{normalizedRoot}{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
    }

    private static string TryRelative(string root, string value)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(value)) return "";
        try
        {
            return Path.GetRelativePath(root, value);
        }
        catch
        {
            return "";
        }
    }
}
