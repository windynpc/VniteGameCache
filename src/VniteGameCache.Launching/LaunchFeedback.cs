using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.Launching;

internal sealed class LaunchFeedback
{
    public string? Preparation { get; set; }
    public bool OfflineLaunch { get; set; }
    public string? TranslationNotice { get; set; }
    public string? SaveNotice { get; set; }
    public VgcLaunchMode? PreferredMode { get; set; }
    public ResolvedLaunchPlan? Plan { get; set; }
    public LaunchRecipe? Recipe { get; set; }
    public bool AlreadyRunning { get; set; }
    public bool UserStopped { get; set; }

    public bool Downgraded => Plan is not null && PreferredMode != Plan.Mode;

    public LaunchReceipt Create(LaunchResult? result)
    {
        var cache = Preparation switch
        {
            "CacheAlreadyReady" when OfflineLaunch => "纯本地 SSD 缓存命中（未检查源更新） → ",
            "CacheAlreadyReady" => "SSD 缓存命中 → ",
            "Success" => "冷缓存准备完成 → ",
            _ => ""
        };
        var route = Plan?.Mode switch
        {
            VgcLaunchMode.MTool => "MTool 启动",
            VgcLaunchMode.TranslationPreferred => "翻译 EXE 启动",
            _ => "直接启动"
        };
        if (Downgraded)
        {
            route = "降级为" + route;
        }
        var exitStatus = result is null ? SessionExitStatus.Running
            : result.ExitCode == (int)WrapperExitCode.Cancelled ? SessionExitStatus.Cancelled
            : AlreadyRunning ? SessionExitStatus.DuplicateIgnored
            : UserStopped ? SessionExitStatus.UserStopped
            : result.Success ? SessionExitStatus.NormalExit
            : SessionExitStatus.LaunchFailed;
        var line = exitStatus switch
        {
            SessionExitStatus.Running => cache + route + " → 等待退出",
            SessionExitStatus.Cancelled => cache + (Plan is null ? "缓存准备已取消" : "启动会话已取消"),
            SessionExitStatus.DuplicateIgnored => "游戏已在运行，已忽略重复启动",
            SessionExitStatus.UserStopped => cache + route + " → 已停止并恢复 Ready",
            SessionExitStatus.NormalExit => cache + route + " → 游戏已退出",
            _ => cache + (Downgraded ? route + " → " : "") + "启动失败"
        };
        if (TranslationNotice is not null) line += " → " + TranslationNotice;
        if (!string.IsNullOrWhiteSpace(SaveNotice)) line += " → " + SaveNotice;
        var failure = result?.ExitCode == (int)WrapperExitCode.Cancelled ? null : result?.Error?.Message;
        var diagnostic = string.Join("；", new[] { Downgraded ? Plan?.Message : null, failure }
            .OfType<string>().Select(value => string.Join(" ", value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))));
        return new LaunchReceipt(line, diagnostic.Length == 0 ? null : diagnostic,
            result?.Success == true && !Downgraded && !AlreadyRunning ? Recipe : null, exitStatus);
    }

    public static string? FormatSaveSnapshotNotice(string? snapshotStatus)
    {
        if (string.IsNullOrWhiteSpace(snapshotStatus)) return null;
        var status = snapshotStatus.Trim();
        if (status.Equals("created", StringComparison.OrdinalIgnoreCase)) return "存档已快照";
        if (status.Equals("unchanged", StringComparison.OrdinalIgnoreCase)) return "存档无变化";
        if (status.StartsWith("skipped:", StringComparison.OrdinalIgnoreCase))
        {
            var reason = status["skipped:".Length..].Trim();
            return string.IsNullOrEmpty(reason) ? "存档快照已跳过" : $"存档快照已跳过（{reason}）";
        }

        return null;
    }
}

internal sealed record SelectedLaunchEntry(string Path, bool Explicit);

internal static class LaunchRecipeSelection
{
    public static SelectedLaunchEntry? Select(string root, GameRecord game, IReadOnlyList<GameLaunchCandidateRecord> candidates,
        VgcLaunchMode mode, LaunchRecipe? recipe)
    {
        var explicitCandidate = candidates.FirstOrDefault(candidate => candidate.UserConfirmed && candidate.IsPrimary
            && (IsAllowed(candidate) || (mode == VgcLaunchMode.MTool && candidate.CandidateRole == LaunchCandidateRole.MToolTemplate
                && candidate.CandidateType == LaunchCandidateType.Batch && !candidate.IsIgnored
                && candidate.LastTestStatus != LaunchCandidateTestStatus.HardBlocked))
            && LaunchCandidateScanner.ToLaunchMode(candidate, game.LaunchModeOverride).ToString() == mode.ToString());
        if (explicitCandidate is not null)
        {
            var explicitFile = TryGetFile(root, explicitCandidate.RelativePath,
                explicitCandidate.CandidateType == LaunchCandidateType.Batch ? ".bat" : ".exe");
            return explicitFile is null ? null : new SelectedLaunchEntry(explicitFile.FullName, Explicit: true);
        }
        if (recipe is null || game.LastCacheRefreshUtc != recipe.CacheRefreshUtc
            || !string.Equals(recipe.ConfiguredEntry, ConfiguredEntry(game), StringComparison.OrdinalIgnoreCase)
            || candidates.Any(candidate => SamePath(candidate.RelativePath, recipe.RelativePath) && !IsAllowed(candidate)))
        {
            return null;
        }
        var file = TryGetFile(root, recipe.RelativePath);
        return file is not null && file.Length == recipe.Length && file.LastWriteTimeUtc.Ticks == recipe.WriteTicks
            ? new SelectedLaunchEntry(file.FullName, Explicit: false) : null;
    }

    private static string ConfiguredEntry(GameRecord game) => game.ExecutableRelativePath ?? game.ExecutablePath;

    public static LaunchRecipe? Capture(string root, string path, GameRecord game,
        IReadOnlyList<GameLaunchCandidateRecord> candidates)
    {
        var relative = Path.GetRelativePath(root, path);
        var file = TryGetFile(root, relative);
        return file is not null && !candidates.Any(candidate => SamePath(candidate.RelativePath, relative) && !IsAllowed(candidate))
            ? new LaunchRecipe(relative, file.Length, file.LastWriteTimeUtc.Ticks, game.LastCacheRefreshUtc, ConfiguredEntry(game)) : null;
    }

    private static bool IsAllowed(GameLaunchCandidateRecord candidate) =>
        candidate.CandidateType == LaunchCandidateType.Executable && !candidate.IsIgnored
        && candidate.LastTestStatus != LaunchCandidateTestStatus.HardBlocked;

    private static bool SamePath(string left, string right) =>
        left.Replace('/', '\\').Equals(right.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase);

    private static FileInfo? TryGetFile(string root, string relative, string extension = ".exe")
    {
        if (Path.IsPathRooted(relative) || !Path.GetExtension(relative).Equals(extension, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var path = Path.GetFullPath(relative, Path.GetFullPath(root));
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
        {
            return null;
        }
        for (var entry = path; entry.Length >= Path.TrimEndingDirectorySeparator(root).Length; entry = Path.GetDirectoryName(entry)!)
        {
            if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
            {
                return null;
            }
        }
        return new FileInfo(path);
    }
}
