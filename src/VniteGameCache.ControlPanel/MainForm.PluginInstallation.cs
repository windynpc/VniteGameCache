using System.Diagnostics;
using System.Text.Json;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private static string? ReadInstalledPluginVersion()
    {
        var manifest = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "vnite",
            "app",
            "plugins",
            "vnite-game-cache",
            "manifest.json");
        if (!File.Exists(manifest))
        {
            return null;
        }

        using var document = JsonDocument.Parse(File.ReadAllText(manifest));
        var root = document.RootElement;
        var name = GetString(root, "name") ?? "Vnite 游戏缓存";
        var version = GetString(root, "version") ?? "unknown";
        return $"{name} {version}";
    }

    private string DescribePluginInstallation(string projectRoot, string? installedVersion)
    {
        if (installedVersion is null)
        {
            return "未发现已安装插件";
        }

        var installedRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "vnite", "app", "plugins", "vnite-game-cache");
        var packageRoot = Path.Combine(projectRoot, "dist", "current", "plugin");
        var buildId = "未知";
        string packageState;
        try
        {
            var installed = PluginFingerprint(installedRoot);
            var packaged = PluginFingerprint(packageRoot);
            if (installed is not null) buildId = installed[..8];
            packageState = packaged is null ? "未找到可比对的 dist/current 插件包"
                : installed == packaged ? "与 dist/current 一致" : "与 dist/current 不一致";
        }
        catch (IOException)
        {
            packageState = "文件校验失败";
        }
        catch (UnauthorizedAccessException)
        {
            packageState = "文件校验失败";
        }

        var vniteRunning = Process.GetProcessesByName("Vnite").Length > 0;
        return $"已安装 {installedVersion}（插件指纹 {buildId}）；安装文件{packageState}；Vnite {(vniteRunning ? "运行中，当前进程加载版本未验证" : "未运行，启动后才会加载插件")}；维护模式 {(IsMaintenanceModeEnabled() ? "已开启" : "关闭")}";
    }

    private static string? PluginFingerprint(string root)
    {
        var files = new List<string> { "index.js", "manifest.json", "package.json", "per-game-wrapper-migration.js" };
        if (files.Any(name => !File.Exists(Path.Combine(root, name)))) return null;
        var lib = Path.Combine(root, "lib");
        if (Directory.Exists(lib))
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.ReparsePoint };
            files.AddRange(Directory.EnumerateFiles(lib, "*.js", options).Select(file => Path.GetRelativePath(root, file)));
        }

        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        foreach (var name in files.Order(StringComparer.Ordinal))
        {
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(name.Replace('\\', '/') + "\0"));
            using var stream = File.OpenRead(Path.Combine(root, name));
            hash.AppendData(System.Security.Cryptography.SHA256.HashData(stream));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
