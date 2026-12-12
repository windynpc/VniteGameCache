using System.Diagnostics;
using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private void ScanObsoleteRecords()
    {
        var databaseOptions = new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath());
        var factory = new SqliteConnectionFactory(databaseOptions);
        new MigrationRunner(factory).Initialize();
        var repository = new GameRepository(factory);
        var saveProfiles = new SaveProfileRepository(factory);
        var games = repository.List();
        var candidates = games
            .Select(game => new { Game = game, HasSaveProfiles = saveProfiles.ListByGame(game.GameId).Count > 0 })
            .Where(item => CanDeleteObsoleteRecord(item.Game, item.HasSaveProfiles, out _))
            .Select(item =>
            {
                CanDeleteObsoleteRecord(item.Game, item.HasSaveProfiles, out var reason);
                return new CleanupCandidate(item.Game, "过期孤立记录", reason);
            })
            .OrderBy(item => item.Game.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        Directory.CreateDirectory(_diagnosticsRoot);
        var reportPath = Path.Combine(_diagnosticsRoot, "obsolete-records-scan.txt");
        var lines = new List<string>
        {
            $"VGC 过期记录扫描 - {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}",
            "",
            "此报告只扫描，不自动删除。",
            "可自动删除条件：源目录不存在、缓存不存在或为空、无 Save Profile、无存档风险、未固定、未运行。",
            "",
            $"数据库总记录：{games.Count}",
            $"可安全删除的过期记录：{candidates.Count}",
            ""
        };
        lines.AddRange(candidates.Count == 0
            ? ["- 无"]
            : candidates.Select(item => $"- {item.Game.DisplayName} | {item.Game.GameId} | {item.Reason} | Source={item.Game.SourceRoot} | Cache={item.Game.CacheRoot}"));
        File.WriteAllLines(reportPath, lines);
        Process.Start(new ProcessStartInfo { FileName = reportPath, UseShellExecute = true });
    }

    private void ScanDuplicateGames()
    {
        var databaseOptions = new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath());
        var factory = new SqliteConnectionFactory(databaseOptions);
        new MigrationRunner(factory).Initialize();
        var games = new GameRepository(factory).List();
        var groups = new List<(string Kind, string Key, List<GameRecord> Games)>();
        groups.AddRange(games
            .Where(game => !string.IsNullOrWhiteSpace(game.VniteGameId))
            .GroupBy(game => game.VniteGameId!, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => ("相同 Vnite ID", group.Key, group.ToList())));
        groups.AddRange(games
            .Where(game => !string.IsNullOrWhiteSpace(game.SourceRoot))
            .GroupBy(game => Normalize(game.SourceRoot), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => ("相同游戏根目录", group.Key, group.ToList())));

        Directory.CreateDirectory(_diagnosticsRoot);
        var reportPath = Path.Combine(_diagnosticsRoot, "duplicate-games-scan.txt");
        var lines = new List<string>
        {
            $"VGC 重复游戏扫描 - {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}",
            "",
            "此报告只扫描，不自动合并或删除。不确定项请在“游戏管理”里选中后使用“解除 VGC 接管并删记录”，或先进行单游戏诊断。",
            "",
            $"重复组：{groups.Count}",
            ""
        };
        foreach (var group in groups)
        {
            var keeper = ChooseDuplicateKeeper(group.Games);
            lines.Add($"[{group.Kind}] {group.Key}");
            lines.Add($"建议保留：{keeper.DisplayName} | {keeper.GameId}");
            lines.AddRange(group.Games.Select(game =>
                $"- {game.DisplayName} | {game.GameId} | Cache={TranslateCacheStatus(game.CacheStatus)} {ToMb(game.CacheSizeBytes):N0} MB | Source={game.SourceRoot}"));
            lines.Add("");
        }
        if (groups.Count == 0) lines.Add("- 未发现重复组。");
        File.WriteAllLines(reportPath, lines);
        Process.Start(new ProcessStartInfo { FileName = reportPath, UseShellExecute = true });
    }

    private void CleanupTestGames()
    {
        var databaseOptions = new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath());
        var factory = new SqliteConnectionFactory(databaseOptions);
        new MigrationRunner(factory).Initialize();
        var games = new GameRepository(factory);
        var candidates = games.List()
            .Where(game => IsTestGame(game) && game.CacheStatus != CacheStatus.Running)
            .ToList();

        if (candidates.Count == 0)
        {
            MessageBox.Show(this, "没有发现可清理的测试缓存。", "VGC 控制台", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var confirm = MessageBox.Show(
            this,
            $"发现 {candidates.Count} 个测试/重复记录。会删除对应缓存目录并移除数据库记录。是否继续？",
            "清理测试缓存",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning);
        if (confirm != DialogResult.Yes) return;

        var removed = 0;
        var cacheService = CreateCacheService(factory);
        var cacheManagement = new CacheManagementService(factory, cacheService, VgcSettingsStore.LoadRequired().ProtectConfigFiles);
        foreach (var game in candidates)
        {
            var clear = cacheManagement.ClearCache(new CacheClearRequest(
                game.GameId,
                Force: true,
                Reason: "control_panel_test_cleanup"));
            if (clear.Cleared || clear.Status == "cache_missing" || clear.Status == "game_not_found")
            {
                games.Delete(game.GameId);
                removed++;
            }
        }

        MessageBox.Show(this, $"已清理 {removed} 个测试/重复记录。", "VGC 控制台", MessageBoxButtons.OK, MessageBoxIcon.Information);
        LoadStatus();
    }

    private void DeleteSelectedRecord()
    {
        if (GetSelectedRow() is not { } row || string.IsNullOrWhiteSpace(row.GameId))
        {
            MessageBox.Show(this, "请先选择一条记录。", "删除插件记录", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var databaseOptions = new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath());
        var factory = new SqliteConnectionFactory(databaseOptions);
        new MigrationRunner(factory).Initialize();
        var repository = new GameRepository(factory);
        var game = repository.GetById(row.GameId);
        if (game is null)
        {
            MessageBox.Show(
                this,
                "这条是未接管诊断项，不是 VGC SQLite 游戏记录，不能在这里删除。\n\n如果要删除 Vnite 游戏条目，请在 Vnite 本体里删除；如果要接管，先修正根目录后点“一键修复接管”。",
                "删除插件记录",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        if (!string.IsNullOrWhiteSpace(game.VniteGameId) || !string.IsNullOrWhiteSpace(row.VniteId))
        {
            MessageBox.Show(this, "该记录关联了 Vnite 游戏。仅删除 SQLite 会留下失效启动字段；请使用“解除 VGC 接管并删记录（保留缓存）”。", "仅删孤立 VGC 记录", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var saveProfiles = new SaveProfileRepository(factory).ListByGame(game.GameId);
        if (saveProfiles.Count > 0)
        {
            MessageBox.Show(this, $"该游戏有 {saveProfiles.Count} 个 Save Profile。删除记录会连带删除存档备份索引，备份 ZIP 虽仍在磁盘上却无法从控制台直接恢复；本次已停止。", "存档索引保护", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var activeQuarantine = ActiveQuarantineForGame(factory, game.GameId);
        if (activeQuarantine.Count > 0)
        {
            MessageBox.Show(this, $"该游戏仍有 {activeQuarantine.Count} 个活动隔离缓存。删除记录会丢失恢复索引，本次已停止。\n\n隔离路径：{activeQuarantine[0].QuarantinePath}\n\n请先恢复隔离缓存或等待按保留期清理。", "隔离缓存保护", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var warnings = new List<string>();
        if (game.CacheStatus is CacheStatus.Running or CacheStatus.Checking or CacheStatus.Copying or CacheStatus.Verifying)
        {
            warnings.Add($"当前缓存状态为 {TranslateCacheStatus(game.CacheStatus)}");
        }
        if (RuntimeGameLock.IsHeld(game.GameId)) warnings.Add("存在运行锁");
        if (game.IsPinned) warnings.Add("此游戏已固定");
        if (game.ContainsPossibleSaveData) warnings.Add("检测到可能存档/用户数据");
        if (game.PendingManualSaveBackup) warnings.Add("存在待手动备份存档标记");
        if (game.CacheSizeBytes > 0 || Directory.Exists(game.CacheRoot)) warnings.Add("存在缓存记录或缓存目录");

        var warningText = warnings.Count == 0
            ? "未发现缓存/存档/运行风险。"
            : $"注意：\n- {string.Join("\n- ", warnings)}\n";
        var confirm = MessageBox.Show(
            this,
            $"将删除这一个孤立游戏的 VGC SQLite 记录及关联索引，并尝试删除对应 Wrapper 快捷方式。\n\n" +
            $"游戏：{game.DisplayName}\nGame ID：{game.GameId}\nVnite ID：{game.VniteGameId ?? ""}\n\n" +
            $"{warningText}\n" +
            "这不会设置永久忽略；如果游戏仍在接管根目录，之后可以重新接管并生成新记录。\n" +
            "不会删除 NAS/G 盘游戏源文件、Vnite 元数据、本地缓存、Manifest、存档备份 ZIP、日志或诊断报告。清理缓存请单独使用“清除缓存”。\n\n是否继续？",
            "删除插件记录",
            MessageBoxButtons.YesNo,
            warnings.Count == 0 ? MessageBoxIcon.Question : MessageBoxIcon.Warning);
        if (confirm != DialogResult.Yes) return;

        var typeConfirm = MessageBox.Show(
            this,
            "这是不可撤销的数据库记录删除操作，但会先备份数据库。\n\n请再次确认只删除这条 VGC 记录。",
            "删除插件记录",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning);
        if (typeConfirm != DialogResult.Yes) return;

        var wasMaintenanceEnabled = IsMaintenanceModeEnabled();
        if (!wasMaintenanceEnabled)
        {
            SetMaintenanceMode(true, "control_panel_delete_selected_record");
        }

        try
        {
            var backupPath = BackupDatabase(databaseOptions.DatabasePath, "manual-delete-selected-record");
            _lastUndoBackupPath = backupPath;
            var shortcutResult = TryDeleteShortcutForGame(game.GameId, row.ShortcutPath);
            repository.Delete(game.GameId);
            WriteManualDeleteReport(game, backupPath, shortcutResult, warnings);
            MessageBox.Show(
                this,
                $"已删除 VGC 记录。\n数据库备份：{backupPath}\n快捷方式：{shortcutResult}",
                "删除插件记录",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            LoadStatus();
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"删除失败：{error.Message}", "删除插件记录", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (!wasMaintenanceEnabled)
            {
                SetMaintenanceMode(false, "");
            }
        }
    }

    private void CleanupObsoleteAndDuplicateRecords()
    {
        var databaseOptions = new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath());
        var factory = new SqliteConnectionFactory(databaseOptions);
        new MigrationRunner(factory).Initialize();
        var repository = new GameRepository(factory);
        var saveProfiles = new SaveProfileRepository(factory);
        var games = repository.List();
        var plan = BuildObsoleteCleanupPlan(games, saveProfiles);

        Directory.CreateDirectory(_diagnosticsRoot);
        var dryRunPath = Path.Combine(_diagnosticsRoot, "obsolete-duplicate-cleanup-dry-run.txt");
        File.WriteAllLines(dryRunPath, BuildObsoleteCleanupReport(plan, apply: false, backupPath: ""));
        Process.Start(new ProcessStartInfo { FileName = dryRunPath, UseShellExecute = true });

        if (plan.DeleteCandidates.Count == 0)
        {
            MessageBox.Show(this, "没有发现可自动删除的安全过期/重复记录。报告里会列出需要人工确认的项目。", "清理过期/重复", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var confirm = MessageBox.Show(
            this,
            $"预演发现 {plan.DeleteCandidates.Count} 条可安全删除的 VGC 旧记录。\n\n" +
            "不会删除 NAS/G 盘游戏源文件，不会删除 Vnite 标题、封面、标签，不会删除有缓存或存档配置的记录。\n\n" +
            $"预演报告已打开：{dryRunPath}\n\n是否继续删除这些 VGC 旧记录？",
            "清理过期/重复",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning);
        if (confirm != DialogResult.Yes) return;

        var wasMaintenanceEnabled = IsMaintenanceModeEnabled();
        if (!wasMaintenanceEnabled)
        {
            SetMaintenanceMode(true, "control_panel_obsolete_duplicate_cleanup");
        }

        string backupPath;
        try
        {
            backupPath = BackupDatabase(databaseOptions.DatabasePath, "obsolete-duplicate-cleanup");
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"数据库备份失败，已停止清理：{error.Message}", "清理过期/重复", MessageBoxButtons.OK, MessageBoxIcon.Error);
            if (!wasMaintenanceEnabled) SetMaintenanceMode(false, "");
            return;
        }

        var removed = new List<CleanupCandidate>();
        var failed = new List<string>();
        foreach (var candidate in plan.DeleteCandidates)
        {
            try
            {
                repository.Delete(candidate.Game.GameId);
                removed.Add(candidate);
            }
            catch (Exception error)
            {
                failed.Add($"{candidate.Game.DisplayName} | {candidate.Game.GameId} | {error.Message}");
            }
        }

        if (!wasMaintenanceEnabled)
        {
            SetMaintenanceMode(false, "");
        }

        var applyReportPath = Path.Combine(_diagnosticsRoot, "obsolete-duplicate-cleanup-apply.txt");
        File.WriteAllLines(applyReportPath, BuildObsoleteCleanupReport(
            plan with { DeleteCandidates = removed, ManualReviewItems = plan.ManualReviewItems.Concat(failed.Select(item => new ManualReviewItem("删除失败", item, ""))).ToList() },
            apply: true,
            backupPath));
        Process.Start(new ProcessStartInfo { FileName = applyReportPath, UseShellExecute = true });

        MessageBox.Show(
            this,
            $"清理完成：删除 {removed.Count} 条，失败 {failed.Count} 条。\n数据库备份：{backupPath}",
            "清理过期/重复",
            MessageBoxButtons.OK,
            failed.Count == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        LoadStatus();
    }
}
