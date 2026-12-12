using System.Text;
using System.Text.RegularExpressions;
using VniteGameCache.Contracts;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private static string FindCandidatePrograms(string sourceRoot, string gameName)
    {
        if (!Directory.Exists(sourceRoot)) return "";
        var candidates = BuildLaunchCandidateList(sourceRoot, gameName)
            .Take(5)
            .Select(item => TryRelative(sourceRoot, item.Path))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToList();
        return string.Join("; ", candidates);
    }

    private static string DetectBestExecutable(string sourceRoot, string gameName)
    {
        if (!Directory.Exists(sourceRoot)) return "";
        var candidates = BuildLaunchCandidateList(sourceRoot, gameName);
        return candidates.Count == 0 ? "" : candidates[0].Path;
    }

    private static List<(string Path, int Score)> BuildLaunchCandidateList(string sourceRoot, string gameName)
    {
        return EnumerateLaunchCandidateFiles(sourceRoot, maxDepth: 1)
            .Select(path =>
            {
                var relative = TryRelative(sourceRoot, path);
                var depthPenalty = relative.Count(character => character == Path.DirectorySeparatorChar || character == Path.AltDirectorySeparatorChar) * 5;
                return (Path: path, Score: ScoreLaunchCandidate(Path.GetFileName(path), gameName) - depthPenalty);
            })
            .Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Path, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static IEnumerable<string> EnumerateLaunchCandidateFiles(string sourceRoot, int maxDepth)
    {
        var pending = new Queue<(string DirectoryPath, int Depth)>();
        pending.Enqueue((sourceRoot, 0));

        while (pending.Count > 0)
        {
            var (directoryPath, depth) = pending.Dequeue();
            List<string> files;
            try
            {
                files = Directory.EnumerateFiles(directoryPath, "*.*", SearchOption.TopDirectoryOnly)
                    .Where(path => path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                                   path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) ||
                                   path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                yield return file;
            }

            if (depth >= maxDepth) continue;

            List<string> directories;
            try
            {
                directories = Directory.EnumerateDirectories(directoryPath, "*", SearchOption.TopDirectoryOnly).ToList();
            }
            catch
            {
                continue;
            }

            foreach (var directory in directories.Where(directory => !ShouldSkipLaunchCandidateDirectory(directory)))
            {
                pending.Enqueue((directory, depth + 1));
            }
        }
    }

    private static bool ShouldSkipLaunchCandidateDirectory(string directory)
    {
        var name = Path.GetFileName(directory).ToLowerInvariant();
        return name is "save" or "saves" or "savedata" or "userdata" or "screenshots" or "screenshot" or
            "mod" or "mods" or "plugin" or "plugins" or "redist" or "redistributable" or "runtime" or
            "www" or "node_modules" or "locales" or "swiftshader" or "renpy" or "lib" or
            "mtooldata" or "mtoolscripts" or "mcenter" or "quarantine" or "staging" or
            "tool" or "tools" or "directx" or "locale.emulator.2.4.1.0" or "locale emulator" or
            "backup" or "backups" or "bak" or "備份" or "备份" or "漢化備份" or "汉化备份";
    }

    private static int ScoreLaunchCandidate(string fileName, string gameName)
    {
        var name = fileName.ToLowerInvariant();
        if (IsAuxiliaryLaunchCandidateName(name)) return -100;
        if (name.Contains("与工具一同启动") && (name.EndsWith(".bat") || name.EndsWith(".cmd"))) return 120;
        if (IsTranslationLaunchCandidateName(name)) return 115;
        if (name == "game.exe") return 105;
        var normalizedGame = NormalizeCandidateText(gameName);
        var normalizedName = NormalizeCandidateText(Path.GetFileNameWithoutExtension(fileName));
        if (!string.IsNullOrWhiteSpace(normalizedGame) && normalizedName == normalizedGame) return 110;
        if (name.EndsWith(".exe")) return 40;
        return 20;
    }

    private static bool IsTranslationLaunchCandidateName(string name) =>
        Regex.IsMatch(name, @"(^|[_\-\s.])(cn|chs|sc|zh|zh-cn|zh_cn|zhcn|ai|gpt|claude|deepseek|galtransl|sugoi|sakura)([_\-\s.]|$|\d)", RegexOptions.IgnoreCase) ||
        name.Contains("中文") || name.Contains("简中") || name.Contains("簡中") ||
        name.Contains("汉化") || name.Contains("漢化") || name.Contains("简体") || name.Contains("簡体") ||
        name.Contains("官方中文") || name.Contains("机翻") || name.Contains("翻译") || name.Contains("翻譯");

    private static bool IsAuxiliaryLaunchCandidateName(string name) =>
        name.StartsWith("unins") || name.StartsWith("setup") || name.StartsWith("install") ||
        name.StartsWith("config") || name.StartsWith("setting") || name.StartsWith("leproc") ||
        name.StartsWith("legui") || name.StartsWith("leinstaller") || name.StartsWith("mtool") ||
        name.StartsWith("chromedriver") || name.StartsWith("nwjc") || name.StartsWith("payload") ||
        name.StartsWith("krkrextract") || name.StartsWith("xp3_upk") || name.StartsWith("syscfg") ||
        name.StartsWith("sdacti") || name.Contains("crash") || name.Contains("update") ||
        name.Contains("patch") || name.Contains("directx") || name.Contains("redist") ||
        name.Contains("locale.emulator") || name.Contains("ファイル破損チェック") ||
        name.Contains("破損チェック") || name.Contains("エンジン設定") || name.Contains("セーブファイル設定");

    private static string NormalizeCandidateText(string value)
    {
        return value.Normalize(NormalizationForm.FormKC)
            .ToLowerInvariant()
            .Replace(" ", "")
            .Replace("_", "")
            .Replace("-", "");
    }

    private static string BuildCacheRoot(string? configuredRoot, string sourceRoot, string gameId)
    {
        var root = string.IsNullOrWhiteSpace(configuredRoot)
            ? Path.Combine(VgcSettingsStore.LocalAppDataRoot, "cache")
            : configuredRoot;
        var suffix = string.IsNullOrWhiteSpace(gameId) ? "manual" : gameId[^Math.Min(8, gameId.Length)..];
        return Path.Combine(root, $"{SanitizeCacheSegment(Path.GetFileName(sourceRoot))}-{suffix}");
    }

    private static string SanitizeCacheSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string((string.IsNullOrWhiteSpace(value) ? "game" : value)
            .Select(character => invalid.Contains(character) ? '_' : character)
            .ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(sanitized)) sanitized = "game";
        return sanitized.Length > 80 ? sanitized[..80] : sanitized;
    }
    private static long ToMb(long bytes) => bytes <= 0 ? 0 : bytes / 1024 / 1024;

    private static string Quote(string value) => $"\"{value.Replace("\"", "\\\"")}\"";

    private static string Normalize(string value) => string.IsNullOrWhiteSpace(value)
        ? ""
        : Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant();

    private static string ResolveProjectRoot()
    {
        var current = AppContext.BaseDirectory;
        for (var directory = new DirectoryInfo(current); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "VniteGameCache.sln")))
            {
                return directory.FullName;
            }
        }

        return AppContext.BaseDirectory;
    }
}
