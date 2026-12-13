using System.Diagnostics;
using System.Text;
using VniteGameCache.Contracts;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private void CreateMToolBridgeProbe()
    {
        var outputDirectory = Path.Combine(VgcSettingsStore.LocalAppDataRoot, "mtool-bridge");
        Directory.CreateDirectory(outputDirectory);
        var path = Path.Combine(outputDirectory, "vgc-mtool-bridge-probe.js");
        var sourcePath = Path.Combine(AppContext.BaseDirectory, "integrations", "mtool", "VGC-MTool-Bridge", "probe.js");
        if (File.Exists(sourcePath))
        {
            File.Copy(sourcePath, path, true);
        }
        else
        {
            var content = string.Join(Environment.NewLine, new[]
            {
                "// @AutoLoad",
                "// VGC MTool Bridge Probe v1.0.0",
                "(async () => {",
                "  const result = { bridgeProbeVersion: '1.0.0', protocolVersion: 1, getGameCWD: typeof getGameCWD === 'function', gameCwd: null, error: null };",
                "  try { if (result.getGameCWD) result.gameCwd = await getGameCWD(); } catch (error) { result.error = String(error); }",
                "  try { if (typeof console !== 'undefined' && typeof console.log === 'function') console.log('[VGC MTool Bridge Probe]', result); } catch (_) {}",
                "})();",
                ""
            });
            File.WriteAllText(path, content, Encoding.UTF8);
        }

        MessageBox.Show(this, $"已生成 MTool Bridge 探针脚本：{Environment.NewLine}{path}{Environment.NewLine}{Environment.NewLine}请在 MTool/MCenter 中按官方脚本方式导入。Bridge 不可用时，VGC 仍保持薄适配启动。", "MTool Bridge 探针", MessageBoxButtons.OK, MessageBoxIcon.Information);
        OpenFileLocation(path);
    }

    private void OpenMToolCenter()
    {
        var settings = VgcSettingsStore.LoadWithDiagnostics().Settings;
        var executablePath = settings.MToolExecutablePath;
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            MessageBox.Show(this, $"MTool.exe 未配置或不存在：{executablePath ?? "<空>"}", "MTool", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = Path.GetDirectoryName(executablePath) ?? AppContext.BaseDirectory,
            UseShellExecute = true
        });
    }

    private void OpenMToolLinksRoot()
    {
        OpenFolder(Path.Combine(VgcSettingsStore.LocalAppDataRoot, "mtool-links"));
    }

    private void OpenSelectedGameForMTool()
    {
        if (GetSelectedRow() is not { } row) return;

        var gameExe = row.ExecutablePath;
        if (string.IsNullOrWhiteSpace(gameExe) || !File.Exists(gameExe) ||
            Path.GetFileName(gameExe).StartsWith("MTool_", StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, "无法确认该游戏的原始启动 EXE。请先检查“启动程序”，不要把 MTool_Game.exe 添加为游戏主程序。", "MTool", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var mtoolExe = VgcSettingsStore.LoadWithDiagnostics().Settings.MToolExecutablePath;
        if (string.IsNullOrWhiteSpace(mtoolExe) || !File.Exists(mtoolExe))
        {
            MessageBox.Show(this, "请先在插件设置中配置有效的新版 MTool 路径。", "MTool", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        OpenMToolCenter();
        OpenFileLocation(gameExe);
        MessageBox.Show(this,
            $"已打开新版 MTool 并定位游戏主程序：{Environment.NewLine}{gameExe}{Environment.NewLine}{Environment.NewLine}请将选中的 EXE 拖入 MTool，或在 MTool 中点选添加。是否更新旧文件由 MTool 决定；VGC 不直接覆盖游戏目录。",
            "在 MTool 中添加游戏", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void OpenSelectedMToolArtifact()
    {
        if (GetSelectedRow() is not { } row)
        {
            MessageBox.Show(this, "请先选择一个游戏。", "MTool", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var artifact = DetectMToolArtifact(row.CacheRoot, ContentSourceRoot(row));
        if (artifact?.Kind is not ("bat" or "exe"))
        {
            MessageBox.Show(this, "未在缓存目录或游戏根目录发现可识别的 MTool 启动文件。", "MTool", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        OpenFileLocation(artifact.Path);
    }

    private static string BuildMToolDetail(GameRow row, bool allowSourceProbe = true)
    {
        var settings = VgcSettingsStore.LoadWithDiagnostics().Settings;
        var defaultMode = VgcSettingsStore.ParseLaunchMode(settings.DefaultLaunchMode);
        var effectiveMode = row.LaunchMode == "跟随默认" ? defaultMode.ToString() : row.LaunchMode;
        var probedSourceRoot = allowSourceProbe ? ContentSourceRoot(row) : "";
        var templatePath = FindMToolTemplatePath(row.CacheRoot, probedSourceRoot);
        var template = templatePath is null ? null : TryReadMToolTemplate(templatePath);
        var executablePath = settings.MToolExecutablePath ?? "";
        var mtoolRoot = string.IsNullOrWhiteSpace(executablePath) ? "" : Path.GetDirectoryName(executablePath) ?? "";
        var injectPath = string.IsNullOrWhiteSpace(mtoolRoot) ? "" : Path.Combine(mtoolRoot, "loaders", "inject.exe");
        var nwPath = string.IsNullOrWhiteSpace(mtoolRoot) ? "" : Path.Combine(mtoolRoot, "nw.exe");
        var loaderPath = template is null || string.IsNullOrWhiteSpace(mtoolRoot) ? "" : Path.Combine(mtoolRoot, template.LoaderRelativePath);
        var lines = new List<string>
        {
            $"有效启动模式：{effectiveMode}",
            $"MTool 能力：{DescribeMToolCapability(row.CacheRoot, probedSourceRoot)}",
            $"翻译程序：{DescribeTranslationCapabilityCore(ContentSourceRoot(row), row.CacheRoot, row.ExecutablePath, allowSourceProbe)}",
            $"MTool.exe：{(File.Exists(executablePath) ? executablePath : "未配置或不存在")}",
            $"启动模板：{(templatePath is null ? "未发现" : templatePath)}"
        };

        if (template is not null)
        {
            lines.Add($"模板目标程序：{template.GameExecutableName}");
            lines.Add($"当前组件：inject={(File.Exists(injectPath) ? "存在" : "缺失")}; loader={(File.Exists(loaderPath) ? "存在" : "缺失")}; nw={(File.Exists(nwPath) ? "存在" : "缺失")}");
            lines.Add("说明：MTool 模式优先使用已识别 BAT 模板，改用当前 MTool 组件启动 SSD 缓存副本；不执行旧绝对路径。");
        }
        else
        {
            lines.Add("说明：没有已识别 BAT 时回退到翻译 EXE 优先；若无配对翻译 EXE，可启动缓存目录的 MTool_Game.exe，仍不代表已升级到当前 MTool。实际进程停止行为仍需验收。");
        }

        return string.Join("\r\n", lines);
    }

    private static string? FindMToolTemplatePath(params string[] roots)
    {
        foreach (var root in roots.Where(root => !string.IsNullOrWhiteSpace(root)))
        {
            if (!Directory.Exists(root)) continue;
            foreach (var name in MToolBatchNames)
            {
                var candidate = Path.Combine(root, name);
                if (File.Exists(candidate) && TryReadMToolTemplate(candidate) is not null)
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static string DescribeMToolCapability(string cacheRoot, string sourceRoot)
    {
        var artifact = DetectMToolArtifact(cacheRoot, sourceRoot);
        if (artifact is not null) return artifact.Kind switch
        {
            "bat" => "BAT 模板可解析" + (HasMToolGameExecutable(cacheRoot, sourceRoot) ? "、MTool_Game.exe 存在" : ""),
            "exe" => "MTool_Game.exe 存在（启动待验证）",
            _ => "BAT 模板未识别" + (HasMToolGameExecutable(cacheRoot, sourceRoot) ? "、MTool_Game.exe 存在" : "")
        };
        return Directory.Exists(cacheRoot) || Directory.Exists(sourceRoot) ? "未发现" : "目录不可用";
    }

    private static string DescribeTranslationCapability(string sourceRoot, string cacheRoot, string executablePath) =>
        DescribeTranslationCapabilityCore(sourceRoot, cacheRoot, executablePath, allowSourceAccess: true);

    private static string DescribeTranslationCapabilityCore(string sourceRoot, string cacheRoot, string executablePath, bool allowSourceAccess)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !Path.IsPathRooted(executablePath)) return "主程序待确认";
        try
        {
            var sourceExecutable = Path.GetFullPath(executablePath);
            string? inspectedExecutable = null;
            if (!string.IsNullOrWhiteSpace(sourceRoot) && !string.IsNullOrWhiteSpace(cacheRoot))
            {
                var relative = Path.GetRelativePath(Path.GetFullPath(sourceRoot), sourceExecutable);
                if (!Path.IsPathRooted(relative) && relative != ".." &&
                    !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    var cacheExecutable = Path.Combine(cacheRoot, relative);
                    if (File.Exists(cacheExecutable)) inspectedExecutable = cacheExecutable;
                }
            }

            if (inspectedExecutable is null)
            {
                if (!allowSourceAccess) return "未缓存（按需探源）";
                inspectedExecutable = sourceExecutable;
            }

            if (!File.Exists(inspectedExecutable)) return "主程序不可用";
            var selected = new VniteGameCache.Launching.LaunchPreferenceResolver()
                .SelectPreferredTranslationExecutable(inspectedExecutable);
            if (Path.GetFullPath(selected).Equals(Path.GetFullPath(inspectedExecutable), StringComparison.OrdinalIgnoreCase))
                return Path.GetFileName(inspectedExecutable).Equals("MTool_Game.exe", StringComparison.OrdinalIgnoreCase)
                    ? "当前主程序是 MTool_Game.exe（启动待验证）"
                    : "未发现其他候选";
            var name = Path.GetFileName(selected);
            return name.Equals("MTool_Game.exe", StringComparison.OrdinalIgnoreCase)
                ? "MTool_Game.exe 可用（启动待验证）"
                : $"候选 {name}（启动待验证）";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "扫描失败";
        }
    }

    private static bool HasMToolGameExecutable(params string[] roots) => roots
        .Where(Directory.Exists)
        .Any(root => File.Exists(Path.Combine(root, "MTool_Game.exe")));

    private static MToolArtifact? DetectMToolArtifact(params string[] roots)
    {
        foreach (var root in roots.Where(Directory.Exists))
        {
            foreach (var name in MToolBatchNames)
            {
                var batchPath = Path.Combine(root, name);
                if (!File.Exists(batchPath)) continue;
                var template = TryReadMToolTemplate(batchPath);
                if (template is not null && !string.IsNullOrWhiteSpace(template.GameExecutableName) && !string.IsNullOrWhiteSpace(template.LoaderRelativePath))
                    return new MToolArtifact("bat", batchPath);
            }
        }

        foreach (var root in roots.Where(Directory.Exists))
        {
            foreach (var name in MToolBatchNames)
            {
                var batchPath = Path.Combine(root, name);
                if (File.Exists(batchPath)) return new MToolArtifact("unverified-bat", batchPath);
            }
        }

        foreach (var root in roots.Where(Directory.Exists))
        {
            var executablePath = Path.Combine(root, "MTool_Game.exe");
            if (File.Exists(executablePath)) return new MToolArtifact("exe", executablePath);
        }

        return null;
    }

    private static MToolTemplateProbe? TryReadMToolTemplate(string batchPath)
    {
        try
        {
            var text = File.ReadAllText(batchPath);
            var preferredName = MToolBatchNames.Contains(Path.GetFileName(batchPath), StringComparer.OrdinalIgnoreCase);
            var recognized = text.Contains("automatically generated by the MTool", StringComparison.OrdinalIgnoreCase)
                             || (preferredName && text.Contains("loaders\\inject.exe", StringComparison.OrdinalIgnoreCase));
            if (!recognized) return null;
            var match = MToolInjectCommand.Match(text);
            if (!match.Success) return new MToolTemplateProbe("", "");
            return new MToolTemplateProbe(Path.GetFileName(match.Groups["game"].Value), ExtractMToolLoaderRelativePath(match.Groups["loader"].Value));
        }
        catch
        {
            return null;
        }
    }

    private static string ExtractMToolLoaderRelativePath(string loaderPath)
    {
        var normalized = loaderPath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        var segment = $"{Path.DirectorySeparatorChar}loaders{Path.DirectorySeparatorChar}";
        var index = normalized.LastIndexOf(segment, StringComparison.OrdinalIgnoreCase);
        if (index >= 0) return normalized[(index + 1)..];
        return normalized.StartsWith($"loaders{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ? normalized : "";
    }
}
