using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private static CacheService CreateCacheService(SqliteConnectionFactory factory)
    {
        var logRoot = Path.Combine(VgcSettingsStore.ResolveLogRoot(), "robocopy");
        return new CacheService(
            new CacheStore(factory),
            new CopyPlanner(),
            new RobocopyCommandBuilder(logRoot),
            new RobocopyRunner(),
            new CacheVerifier(),
            VgcSettingsStore.ResolveMinimumFreeSpaceBytes() ?? CachePathSafety.DefaultMinimumFreeSpaceBytes);
    }

    private static ObsoleteCleanupPlan BuildObsoleteCleanupPlan(IReadOnlyList<GameRecord> games, SaveProfileRepository saveProfiles)
    {
        var deleteById = new Dictionary<string, CleanupCandidate>(StringComparer.OrdinalIgnoreCase);
        var manual = new List<ManualReviewItem>();

        foreach (var game in games)
        {
            var hasSaveProfiles = saveProfiles.ListByGame(game.GameId).Count > 0;
            if (CanDeleteObsoleteRecord(game, hasSaveProfiles, out var reason))
            {
                deleteById.TryAdd(game.GameId, new CleanupCandidate(game, "过期孤立记录", reason));
            }
        }

        AddDuplicateGroups(
            "相同 Vnite ID",
            games.Where(game => !string.IsNullOrWhiteSpace(game.VniteGameId)).GroupBy(game => game.VniteGameId!, StringComparer.OrdinalIgnoreCase),
            deleteById,
            manual,
            saveProfiles);
        AddDuplicateGroups(
            "相同游戏根目录",
            games.Where(game => !string.IsNullOrWhiteSpace(game.SourceRoot)).GroupBy(game => Normalize(game.SourceRoot), StringComparer.OrdinalIgnoreCase),
            deleteById,
            manual,
            saveProfiles);

        return new ObsoleteCleanupPlan(
            deleteById.Values.OrderBy(item => item.Game.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList(),
            manual.OrderBy(item => item.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList(),
            games.Count);
    }

    private static void AddDuplicateGroups(
        string duplicateKind,
        IEnumerable<IGrouping<string, GameRecord>> groups,
        Dictionary<string, CleanupCandidate> deleteById,
        List<ManualReviewItem> manual,
        SaveProfileRepository saveProfiles)
    {
        foreach (var group in groups.Where(group => !string.IsNullOrWhiteSpace(group.Key) && group.Count() > 1))
        {
            var items = group.ToList();
            var keeper = ChooseDuplicateKeeper(items);
            foreach (var game in items.Where(game => !string.Equals(game.GameId, keeper.GameId, StringComparison.OrdinalIgnoreCase)))
            {
                var hasSaveProfiles = saveProfiles.ListByGame(game.GameId).Count > 0;
                if (CanDeleteObsoleteRecord(game, hasSaveProfiles, out var reason))
                {
                    deleteById.TryAdd(game.GameId, new CleanupCandidate(game, duplicateKind, $"{reason}；保留：{keeper.DisplayName} / {keeper.GameId}"));
                }
                else
                {
                    manual.Add(new ManualReviewItem(
                        duplicateKind,
                        game.DisplayName,
                        $"{game.GameId} 与 {keeper.GameId} 可能重复，但不满足自动删除条件：{DescribeKeepReason(game, hasSaveProfiles)}"));
                }
            }
        }
    }

    private static GameRecord ChooseDuplicateKeeper(IReadOnlyList<GameRecord> games)
    {
        return games
            .OrderByDescending(game => Directory.Exists(game.SourceRoot))
            .ThenByDescending(game => Directory.Exists(game.CacheRoot))
            .ThenByDescending(game => game.LastPlayedUtc ?? DateTimeOffset.MinValue)
            .ThenByDescending(game => game.CacheSizeBytes)
            .ThenByDescending(game => game.UpdatedUtc)
            .ThenBy(game => game.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .First();
    }

    private static bool CanDeleteObsoleteRecord(GameRecord game, bool hasSaveProfiles, out string reason)
    {
        reason = DescribeKeepReason(game, hasSaveProfiles);
        if (!string.IsNullOrWhiteSpace(reason)) return false;

        var sourceMissing = string.IsNullOrWhiteSpace(game.SourceRoot) || !Directory.Exists(game.SourceRoot);
        var cacheAbsent = string.IsNullOrWhiteSpace(game.CacheRoot) || !Directory.Exists(game.CacheRoot) || IsEmptyDirectory(game.CacheRoot);
        if (!sourceMissing)
        {
            reason = "游戏根目录仍存在";
            return false;
        }
        if (!cacheAbsent)
        {
            reason = "缓存目录仍存在且非空";
            return false;
        }

        reason = "游戏根目录不存在，缓存不存在或为空，且无存档/运行/固定风险";
        return true;
    }

    private static string DescribeKeepReason(GameRecord game, bool hasSaveProfiles)
    {
        if (game.ManagementIntent != ManagementIntent.Managed) return $"管理意图为 {game.ManagementIntent}";
        if (game.IsPinned) return "已固定";
        if (RuntimeGameLock.IsHeld(game.GameId)) return "运行锁存在";
        if (game.CacheStatus is CacheStatus.Running or CacheStatus.Checking or CacheStatus.Copying or CacheStatus.Verifying) return $"缓存状态为 {game.CacheStatus}";
        if (hasSaveProfiles) return "存在 Save Profile";
        if (game.ContainsPossibleSaveData) return "检测到可能存档/用户数据";
        if (game.PendingManualSaveBackup) return "存在待手动备份标记";
        if (game.CacheSizeBytes > 0) return "数据库记录显示有缓存占用";
        return "";
    }

    private static bool IsEmptyDirectory(string directory)
    {
        try
        {
            return Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any();
        }
        catch
        {
            return false;
        }
    }

    private static List<string> BuildObsoleteCleanupReport(ObsoleteCleanupPlan plan, bool apply, string backupPath)
    {
        var lines = new List<string>
        {
            $"VGC 过期/重复记录清理{(apply ? "执行报告" : "预演报告")} - {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}",
            "",
            "安全边界：",
            "- 只删除 VGC SQLite 中可证明无用的游戏记录。",
            "- 不删除 NAS/G 盘游戏源文件。",
            "- 不删除 Vnite 标题、封面、标签、评分和介绍。",
            "- 不删除有缓存、运行中、固定、Save Profile 或存档风险的记录。",
            "- 不确定的重复项只列入人工确认，不自动合并。",
            ""
        };
        if (apply)
        {
            lines.Add($"数据库备份：{backupPath}");
            lines.Add("");
        }

        lines.Add($"数据库总记录：{plan.TotalGames}");
        lines.Add($"可自动删除：{plan.DeleteCandidates.Count}");
        lines.Add($"需人工确认：{plan.ManualReviewItems.Count}");
        lines.Add("");

        lines.Add("将删除/已删除：");
        if (plan.DeleteCandidates.Count == 0)
        {
            lines.Add("- 无");
        }
        else
        {
            lines.AddRange(plan.DeleteCandidates.Select(item =>
                $"- {item.Game.DisplayName} | {item.Game.GameId} | {item.Kind} | {item.Reason} | Source={item.Game.SourceRoot} | Cache={item.Game.CacheRoot}"));
        }

        lines.Add("");
        lines.Add("需人工确认：");
        if (plan.ManualReviewItems.Count == 0)
        {
            lines.Add("- 无");
        }
        else
        {
            lines.AddRange(plan.ManualReviewItems.Take(500).Select(item =>
                $"- {item.DisplayName} | {item.Kind} | {item.Reason}"));
        }

        lines.Add("");
        lines.Add("下一步建议：");
        lines.Add("- 清理后点击“刷新”确认记录数下降。");
        lines.Add("- 如果 Vnite 里还有无路径游戏，先在 Vnite 属性修正“根目录”，再点“一键修复接管”。");
        lines.Add("- 人工确认项不要批量删除，先双击“游戏根目录”或“启动程序”列修复。");
        return lines;
    }
}
