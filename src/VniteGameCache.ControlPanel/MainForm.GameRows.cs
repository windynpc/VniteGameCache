using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private static List<GameRow> BuildRows(
        IReadOnlyCollection<GameRecord> games,
        IReadOnlyDictionary<string, ArchiveSourceRecord> archives,
        AdoptDiagnostics? diagnostics,
        TakeoverResidueDiagnostics? residueDiagnostics,
        IReadOnlyDictionary<string, string> launchStates,
        IReadOnlyDictionary<string, string> launchEvidence) =>
        BuildRowsCore(games, archives, diagnostics, residueDiagnostics, launchStates, launchEvidence, probeSources: false, prober: null);

    internal static List<GameRow> BuildRowsCore(
        IReadOnlyCollection<GameRecord> games,
        IReadOnlyDictionary<string, ArchiveSourceRecord> archives,
        AdoptDiagnostics? diagnostics,
        TakeoverResidueDiagnostics? residueDiagnostics,
        IReadOnlyDictionary<string, string> launchStates,
        IReadOnlyDictionary<string, string> launchEvidence,
        bool probeSources,
        SourceAvailabilityProber? prober)
    {
        var activeProber = probeSources ? (prober ?? new SourceAvailabilityProber()) : null;
        var sourceRoots = new HashSet<string>(games.Select(game => Normalize(game.SourceRoot)), StringComparer.OrdinalIgnoreCase);
        var knownGameIds = new HashSet<string>(games.Select(game => game.GameId), StringComparer.OrdinalIgnoreCase);
        var knownVniteIds = new HashSet<string>(
            games.Select(game => game.VniteGameId ?? "").Where(id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.OrdinalIgnoreCase);
        var skippedByGameId = diagnostics?.Skipped
            .Where(item => !string.IsNullOrWhiteSpace(item.GameId))
            .GroupBy(item => item.GameId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, SkippedAdoptItem>(StringComparer.OrdinalIgnoreCase);
        var skippedBySourceRoot = diagnostics?.Skipped
            .Where(item => !string.IsNullOrWhiteSpace(item.SourceRoot))
            .GroupBy(item => Normalize(item.SourceRoot), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, SkippedAdoptItem>(StringComparer.OrdinalIgnoreCase);
        var launcherRoot = Path.Combine(VgcSettingsStore.LocalAppDataRoot, "launchers");
        var launcherPaths = Directory.Exists(launcherRoot)
            ? Directory.EnumerateFiles(launcherRoot, "*.lnk").ToArray()
            : [];
        var thinLauncherRoot = Path.Combine(VgcSettingsStore.LocalAppDataRoot, "launchers-v2");
        var globalDefaultLaunchPolicy = VgcSettingsStore.Load().DefaultLaunchPolicy;
        var pinNow = DateTimeOffset.UtcNow;
        IReadOnlyDictionary<string, DateTimeOffset>? activePinExpirations;
        try { activePinExpirations = PinRetentionStore.ReadActiveExpirations(pinNow); }
        catch (IOException) { activePinExpirations = null; }

        var rows = games.AsParallel().AsOrdered().WithDegreeOfParallelism(4)
            .Select(game =>
            {
                archives.TryGetValue(game.GameId, out var archive);
                bool sourceExists;
                bool executableExists;
                bool rootUnreachable = false;
                if (activeProber is null)
                {
                    sourceExists = archive is null
                        ? !string.IsNullOrWhiteSpace(game.SourceRoot)
                        : !string.IsNullOrWhiteSpace(archive.ArchivePath);
                    executableExists = archive is not null || !string.IsNullOrWhiteSpace(game.ExecutablePath);
                }
                else
                {
                    var probe = archive is null
                        ? activeProber.ProbeDirectorySource(game.SourceRoot, game.ExecutablePath)
                        : activeProber.ProbeArchiveSource(archive.ArchivePath);
                    rootUnreachable = !probe.RootReachable && !string.IsNullOrWhiteSpace(probe.RootKey);
                    sourceExists = probe.SourceExists;
                    executableExists = probe.ExecutableExists;
                }

                var managedIssue = rootUnreachable
                    ? $"游戏源根目录不可达（{SourceAvailabilityProber.ExtractShareOrDriveRoot(archive?.ArchivePath ?? game.SourceRoot)}）"
                    : archive is not null && !sourceExists
                        ? "游戏压缩包不存在或不可访问"
                        : DescribeManagedIssue(game, sourceExists, executableExists);
                var diagnostic = archive is not null ? null :
                    (skippedByGameId.GetValueOrDefault(game.GameId)
                    ?? (!string.IsNullOrWhiteSpace(game.VniteGameId) ? skippedByGameId.GetValueOrDefault(game.VniteGameId) : null)
                    ?? skippedBySourceRoot.GetValueOrDefault(Normalize(game.SourceRoot)));
                var diagnosticIssue = diagnostic is null ? "" : TranslateSkipReason(diagnostic.Reason, diagnostic.Candidates.Count);
                var issue = string.IsNullOrWhiteSpace(diagnosticIssue) ? managedIssue : diagnosticIssue;
                var hasLaunchSource = sourceExists && executableExists;
                var launcherShortcutPath = string.IsNullOrWhiteSpace(game.GameId) ? "" :
                    launcherPaths.FirstOrDefault(path => Path.GetFileName(path).Contains(game.GameId, StringComparison.OrdinalIgnoreCase)) ?? "";
                var thinCandidateId = !string.IsNullOrWhiteSpace(game.VniteGameId) ? game.VniteGameId : game.GameId;
                var hasThinLauncher = !string.IsNullOrWhiteSpace(thinCandidateId) &&
                    File.Exists(Path.Combine(thinLauncherRoot, thinCandidateId, "VGC.Launcher.exe"));
                var hasVerifiedVgcLauncher = hasThinLauncher ||
                    (!string.IsNullOrWhiteSpace(launcherShortcutPath) && File.Exists(launcherShortcutPath));
                var standalone = string.IsNullOrWhiteSpace(game.VniteGameId);
                if (!standalone && hasLaunchSource && diagnostic is null && !hasVerifiedVgcLauncher)
                {
                    issue = AppendIssue(issue, "缺少 VGC 启动快捷方式或 Vnite 启动字段未验证");
                }

                var managedStatus = standalone ? "独立" : hasLaunchSource && diagnostic is null && hasVerifiedVgcLauncher ? "已接管" : "未接管";
                var adoptStatus = standalone ? "独立" : managedStatus == "已接管"
                    ? (string.IsNullOrWhiteSpace(issue) ? "正常" : "需处理")
                    : "待接管";
                var candidatePrograms = diagnostic is null
                    ? (probeSources && !rootUnreachable && !hasLaunchSource ? FindCandidatePrograms(game.SourceRoot, game.DisplayName) : "")
                    : string.Join("; ", diagnostic.Candidates.Take(5));

                var launchState = launchStates.TryGetValue(game.GameId, out var stateText) ? stateText : "";
                var launchExitStatus = game.CacheStatus == CacheStatus.Running
                    ? SessionExitStatus.Running
                    : launchState switch
                    {
                        "启动失败" or "Agent 拒绝" or "缓存启动程序缺失" => SessionExitStatus.LaunchFailed,
                        "监控已结束，派生进程待验证" or "已交给游戏进程" => SessionExitStatus.NormalExit,
                        _ => SessionExitStatus.Unknown
                    };

                return new GameRow(
                    ResolveStatusIcon(game, launchState, managedIssue),
                    game.DisplayName,
                    game.GameId,
                    game.VniteGameId ?? "",
                    game.ManagementIntent,
                    managedStatus,
                    adoptStatus,
                    archive is null ? TranslateCacheStatus(game.CacheStatus) : DescribeArchiveCacheStatus(game),
                    launchState,
                    issue,
                    TranslateLaunchModeOverride(game.LaunchModeOverride),
                    ToMb(game.CacheSizeBytes),
                    game.LastPlayedUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "",
                    game.SourceRoot,
                    game.CacheRoot,
                    game.ExecutablePath,
                    launcherShortcutPath,
                    candidatePrograms,
                    "检测中",
                    launchEvidence.GetValueOrDefault(game.GameId, archive is null ? "暂无真实启动记录" : "已导入，尚无真实启动记录"),
                    archive?.ArchivePath ?? "",
                    launchExitStatus,
                    FormatEffectiveLaunchPolicyBadge(game.LaunchPolicy, globalDefaultLaunchPolicy),
                    activePinExpirations is null ? "固定记录不可读" : PinRetentionStore.GetStatus(game, pinNow, activePinExpirations).DisplayLabel,
                    game.LaunchModeOverride,
                    archive is not null && probeSources ? sourceExists : null, game.ExecutableRelativePath ?? "");
            })
            .ToList();

        if (diagnostics is not null)
        {
            rows.AddRange(diagnostics.Skipped
                .Where(item => !string.IsNullOrWhiteSpace(item.SourceRoot))
                .Where(item => !sourceRoots.Contains(Normalize(item.SourceRoot)))
                .Select(item => new GameRow(
                    "⚠",
                    item.Name,
                    item.GameId,
                    item.GameId,
                    ManagementIntent.Unmanaged,
                    "未接管",
                    "待接管",
                    "",
                    "",
                    TranslateSkipReason(item.Reason, item.Candidates.Count),
                    "",
                    0,
                    "",
                    item.SourceRoot,
                    "",
                    "",
                    "",
                    string.Join("; ", item.Candidates.Take(5)))));
        }

        if (residueDiagnostics is not null)
        {
            rows.AddRange(residueDiagnostics.Residues
                .Where(item => !knownGameIds.Contains(item.GameId) && !knownVniteIds.Contains(item.GameId))
                .Select(item => new GameRow(
                    "⚠",
                    item.Name,
                    item.GameId,
                    item.GameId,
                    ManagementIntent.Unmanaged,
                    "未接管",
                    "接管残留",
                    "",
                    "",
                    "接管残留：Vnite 启动属性仍指向 VGC，但 SQLite/PluginDB/快捷方式不完整",
                    "",
                    0,
                    "",
                    item.SourceRoot,
                    "",
                    item.LauncherPath,
                    item.ShortcutPath,
                    string.Join("; ", item.Evidence.Take(5)))));
        }

        return rows
            .OrderByDescending(row => row.ManagedStatus != "已接管")
            .ThenByDescending(row => !string.IsNullOrWhiteSpace(row.Issue))
            .ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static string ResolveStatusIcon(GameRecord game, string launchState, string managedIssue)
    {
        if (game.ManagementIntent == ManagementIntent.Ignored) return "⊘";
        if (game.ManagementIntent == ManagementIntent.Suspended) return "⏸";
        if (game.CacheStatus == CacheStatus.Running) return "▶";
        if (game.CacheStatus == CacheStatus.Ready) return "✓";
        if (game.CacheStatus == CacheStatus.Failed || launchState.Contains("failed", StringComparison.OrdinalIgnoreCase)) return "!";
        if (!string.IsNullOrWhiteSpace(managedIssue)) return "⚠";
        return "·";
    }

    private static string DescribeManagedIssue(GameRecord game, bool sourceExists, bool executableExists)
    {
        if (game.CacheStatus == CacheStatus.Failed) return "缓存失败，查看最近日志";
        if (string.IsNullOrWhiteSpace(game.SourceRoot)) return "缺少游戏本体目录";
        if (!sourceExists) return "游戏本体目录不存在或不可访问";
        if (string.IsNullOrWhiteSpace(game.ExecutablePath)) return "缺少真实启动程序";
        if (!executableExists) return "真实启动程序不存在或不可访问";
        if (string.IsNullOrWhiteSpace(game.CacheRoot)) return "缺少缓存目录";
        return "";
    }

    private static string AppendIssue(string existing, string issue)
    {
        if (string.IsNullOrWhiteSpace(issue)) return existing;
        if (string.IsNullOrWhiteSpace(existing)) return issue;
        return existing.Contains(issue, StringComparison.OrdinalIgnoreCase) ? existing : $"{existing}；{issue}";
    }

    private static string TranslateCacheStatus(CacheStatus status) => status switch
    {
        CacheStatus.NotCached => "未缓存",
        CacheStatus.Checking => "检查中",
        CacheStatus.Copying => "复制中",
        CacheStatus.Verifying => "验证中",
        CacheStatus.Ready => "已缓存",
        CacheStatus.Incomplete => "不完整",
        CacheStatus.Stale => "需刷新",
        CacheStatus.Running => "运行中",
        CacheStatus.PendingSaveSync => "等待存档处理",
        CacheStatus.Conflict => "冲突",
        CacheStatus.Offline => "离线",
        CacheStatus.Failed => "失败",
        _ => status.ToString()
    };

    private static string DescribeArchiveCacheStatus(GameRecord game)
    {
        if (game.CacheStatus is CacheStatus.Checking or CacheStatus.Copying or CacheStatus.Verifying) return "正在准备";
        if (game.CacheStatus == CacheStatus.Running) return "运行中";
        if (game.CacheStatus == CacheStatus.Failed) return "失败";
        return File.Exists(Path.Combine(game.CacheRoot, ".vgc-archive-ready.json")) ? "缓存就绪" : "已导入，等待解压";
    }

    internal static string TranslateLaunchModeOverride(GameLaunchModeOverride mode) => mode switch
    {
        GameLaunchModeOverride.Inherit => "跟随默认",
        GameLaunchModeOverride.Direct => "直接启动",
        GameLaunchModeOverride.TranslationPreferred => "翻译优先",
        GameLaunchModeOverride.MTool => "MTool",
        GameLaunchModeOverride.CustomScript => "自定义脚本",
        _ => mode.ToString()
    };

    private static string TranslateLaunchCandidateRole(LaunchCandidateRole role) => role switch
    {
        LaunchCandidateRole.MainGame => "主程序",
        LaunchCandidateRole.TranslationGame => "翻译 EXE",
        LaunchCandidateRole.MToolTemplate => "MTool BAT",
        LaunchCandidateRole.MToolTarget => "MTool 目标",
        LaunchCandidateRole.CustomLaunchScript => "自定义脚本",
        LaunchCandidateRole.ConfigurationTool => "配置工具",
        LaunchCandidateRole.Updater => "更新器",
        LaunchCandidateRole.Uninstaller => "卸载程序",
        LaunchCandidateRole.CrashReporter => "崩溃工具",
        LaunchCandidateRole.Runtime => "运行库",
        LaunchCandidateRole.Launcher => "快捷方式",
        _ => role.ToString()
    };

    private static string TranslateLaunchCandidateTestStatus(LaunchCandidateTestStatus status) => status switch
    {
        LaunchCandidateTestStatus.Untested => "未验证",
        LaunchCandidateTestStatus.ReadOnlyValid => "只读有效",
        LaunchCandidateTestStatus.ReadOnlyInvalid => "只读无效",
        LaunchCandidateTestStatus.TestSucceeded => "测试成功",
        LaunchCandidateTestStatus.TestFailed => "测试失败",
        LaunchCandidateTestStatus.NeedsRevalidation => "需重验",
        LaunchCandidateTestStatus.HardBlocked => "已阻止",
        _ => status.ToString()
    };

    private static string TranslateSkipReason(string reason, int candidateCount) => reason switch
    {
        "missing_source_root" => "Vnite 没有记录游戏本体目录",
        "outside_adopt_roots" => "不在接管根目录内",
        "outside_configured_adopt_roots" => "不在接管根目录内",
        "no_safe_executable_candidate" => "目录内没有安全的启动程序候选",
        "low_confidence_executable_candidate" => $"启动程序置信度低，候选 {candidateCount} 个",
        "ambiguous_executable_candidates" => $"多个启动程序不明确，候选 {candidateCount} 个",
        "takeover_residue" => "接管残留：Vnite 仍有 VGC 启动/追踪字段，但 VGC 记录或映射不完整",
        _ when reason.StartsWith("read_failed:", StringComparison.OrdinalIgnoreCase) => "目录读取失败",
        _ => string.IsNullOrWhiteSpace(reason) ? "未知原因" : reason
    };
}
