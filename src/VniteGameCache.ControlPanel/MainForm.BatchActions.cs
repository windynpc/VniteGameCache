using System.Diagnostics;
using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private void LaunchGameById(string gameId)
    {
        var wrapperPath = Path.Combine(AppContext.BaseDirectory, "VniteGameCache.Wrapper.exe");
        if (!File.Exists(wrapperPath))
        {
            MessageBox.Show(this, $"找不到 Wrapper：{wrapperPath}", "测试启动", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = wrapperPath,
            Arguments = LaunchArgumentCodec.Build(gameId),
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }

    private void PrepareCacheForRow(GameRow row)
    {
        if (string.IsNullOrWhiteSpace(row.GameId))
        {
            MessageBox.Show(this, "未接管游戏需要先接管，才能手动缓存。", "VGC 控制台", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var confirm = MessageBox.Show(this, $"现在为“{row.Name}”执行手动缓存？", "手动缓存", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes) return;
        var agentPath = Path.Combine(AppContext.BaseDirectory, "VniteGameCache.Agent.exe");
        if (!File.Exists(agentPath))
        {
            MessageBox.Show(this, $"找不到 Agent：{agentPath}", "手动缓存", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        var startInfo = new ProcessStartInfo
        {
            FileName = agentPath,
            Arguments = $"prepare-cache --game-id {Quote(row.GameId)}",
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        Process.Start(startInfo);
        MessageBox.Show(this, "已启动缓存任务。复制进度会在顶部刷新。", "手动缓存", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void BatchAdoptSelected()
    {
        var rows = GetSelectedRows();
        if (rows.Count == 0)
        {
            OpenOnboardingWizard();
            return;
        }

        var candidates = rows.Where(row => row.ManagedStatus != "已接管").ToList();
        if (candidates.Count == 0)
        {
            MessageBox.Show(this, "选中的游戏都已接管。", "批量接管", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (!ConfirmBatch("批量接管", candidates, "写入接管请求，由 Vnite 插件按现有安全规则处理。")) return;
        WriteAdoptRequest(candidates.Select(row => row.GameId).ToList(), Math.Max(candidates.Count, 100));
        RecordOperation("batch_adopt_request", null, candidates, "已写入接管请求", []);
        MessageBox.Show(this, "已写入批量接管请求。Vnite 运行时会处理，稍后刷新。", "批量接管", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void BatchCacheSelected()
    {
        var rows = GetSelectedRows()
            .Where(row => row.ManagedStatus == "已接管" && !string.IsNullOrWhiteSpace(row.GameId))
            .ToList();
        if (rows.Count == 0)
        {
            MessageBox.Show(this, "请选择已接管游戏。", "批量缓存", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (!ConfirmBatch("批量缓存", rows, "逐个启动 Agent prepare-cache；不会启动游戏。")) return;
        var agentPath = Path.Combine(AppContext.BaseDirectory, "VniteGameCache.Agent.exe");
        if (!File.Exists(agentPath))
        {
            MessageBox.Show(this, $"找不到 Agent：{agentPath}", "批量缓存", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        var started = 0;
        foreach (var row in rows)
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = agentPath,
                Arguments = $"prepare-cache --game-id {Quote(row.GameId)}",
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
            started++;
        }

        RecordOperation("batch_prepare_cache", null, rows, $"已启动 {started} 个缓存任务", []);
        MessageBox.Show(this, $"已启动 {started} 个缓存任务。", "批量缓存", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void BatchDiagnoseSelected()
    {
        var rows = GetSelectedRows();
        if (rows.Count == 0)
        {
            OpenHealthCheckReport();
            return;
        }

        Directory.CreateDirectory(_diagnosticsRoot);
        var path = Path.Combine(_diagnosticsRoot, $"batch-diagnostics-{DateTimeOffset.Now:yyyyMMddHHmmss}.txt");
        File.WriteAllLines(path, BuildBatchDiagnosticsLines(rows));
        RecordOperation("batch_diagnostics", null, rows, $"已生成诊断：{path}", []);
        Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
    }

    private void BatchSetManagementIntent(ManagementIntent intent)
    {
        var selected = GetSelectedRows();
        var rows = selected
            .Where(row => !string.IsNullOrWhiteSpace(row.GameId) && row.ManagedStatus == "已接管" && !IsRowRunning(row))
            .ToList();
        if (rows.Count == 0)
        {
            MessageBox.Show(this, "请选择非运行中的已接管游戏。", "批量管理", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var actionName = intent switch
        {
            ManagementIntent.Ignored => "永久忽略",
            ManagementIntent.Suspended => "暂停接管",
            ManagementIntent.Managed => "恢复管理",
            ManagementIntent.Unmanaged => "解除接管",
            _ => intent.ToString()
        };
        var skippedRunning = selected.Count(IsRowRunning);
        if (!ConfirmBatch(actionName, rows, $"只修改 VGC 管理意图，不删除游戏文件、不改 Vnite 标题封面标签。运行中项目会跳过：{skippedRunning}。")) return;

        try
        {
            var databaseOptions = new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath());
            _lastUndoBackupPath = BackupDatabase(databaseOptions.DatabasePath, $"batch-{intent.ToString().ToLowerInvariant()}");
            var factory = new SqliteConnectionFactory(databaseOptions);
            new MigrationRunner(factory).Initialize();
            var repository = new GameRepository(factory);
            var changed = 0;
            foreach (var row in rows)
            {
                var game = repository.GetById(row.GameId);
                if (game is null) continue;
                repository.UpdateManagementIntent(game.GameId, intent, DateTimeOffset.UtcNow);
                changed++;
            }

            RecordOperation($"batch_set_intent_{intent}", null, rows, $"已修改 {changed} 条；备份 {_lastUndoBackupPath}", []);
            MessageBox.Show(this, $"已修改 {changed} 条。可在“设置与诊断”里撤销上次操作。", actionName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            LoadStatus();
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"批量修改失败：{error.Message}", actionName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void BatchClearCacheSelected()
    {
        var selected = GetSelectedRows();
        var rows = selected
            .Where(row => row.ManagedStatus == "已接管" && !string.IsNullOrWhiteSpace(row.GameId) && !IsRowRunning(row))
            .ToList();
        if (rows.Count == 0)
        {
            MessageBox.Show(this, "请选择非运行中的已接管游戏。", "批量清除缓存", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var skippedRunning = selected.Count(IsRowRunning);
        if (!ConfirmBatch("批量清除缓存", rows, $"按安全清除语义移动到隔离区；不删除源游戏。运行中和有风险项会跳过。运行中项目：{skippedRunning}。")) return;
        var databaseOptions = new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath());
        var factory = new SqliteConnectionFactory(databaseOptions);
        new MigrationRunner(factory).Initialize();
        var repository = new GameRepository(factory);
        var service = new CacheManagementService(factory, CreateCacheService(factory), VgcSettingsStore.LoadRequired().ProtectConfigFiles);
        var cleared = 0;
        var warnings = new List<string>();
        foreach (var row in rows)
        {
            var game = repository.GetById(row.GameId);
            if (game is null) continue;
            var result = service.ClearCache(new CacheClearRequest(row.GameId, Force: false, Reason: "control_panel_batch_clear_cache"));
            if (result.Cleared)
            {
                cleared++;
            }
            else
            {
                warnings.Add($"{row.Name}: {TranslateClearStatus(result.Status)} {string.Join("; ", result.DetectedUserDataPaths.Take(5))}");
            }
        }

        RecordOperation("batch_clear_cache", null, rows, $"已处理 {rows.Count} 条，清理 {cleared} 条", warnings);
        MessageBox.Show(this, $"已处理 {rows.Count} 条，清理 {cleared} 条，跳过 {warnings.Count} 条。", "批量清除缓存", MessageBoxButtons.OK, MessageBoxIcon.Information);
        LoadStatus();
    }

    private void BatchDeleteSelectedRecords()
    {
        var selected = GetSelectedRows();
        var rows = selected
            .Where(row => !string.IsNullOrWhiteSpace(row.GameId) && string.IsNullOrWhiteSpace(row.VniteId) && !IsRowRunning(row))
            .ToList();
        if (rows.Count == 0)
        {
            MessageBox.Show(this, "只能在这里删除未关联 Vnite 的孤立记录。已关联游戏请使用“解除 VGC 接管并删记录”。", "仅删孤立 VGC 记录", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var checkFactory = new SqliteConnectionFactory(new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath()));
        new MigrationRunner(checkFactory).Initialize();
        var checkedGames = new GameRepository(checkFactory);
        if (rows.Any(row => !string.IsNullOrWhiteSpace(checkedGames.GetById(row.GameId)?.VniteGameId)))
        {
            MessageBox.Show(this, "选中项中有仍关联 Vnite 的游戏。为避免留下失效启动字段，整个批次已停止；请改用“批量解除 VGC 接管并删记录”。", "仅删孤立 VGC 记录", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var saveProfiles = new SaveProfileRepository(checkFactory);
        var protectedRows = rows.Where(row => saveProfiles.ListByGame(row.GameId).Count > 0).ToList();
        if (protectedRows.Count > 0)
        {
            MessageBox.Show(this, $"{protectedRows.Count} 个游戏仍有 Save Profile。删除记录会抹掉存档备份索引，已停止整个批次。请先处理这些存档配置。", "存档索引保护", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var quarantinedRows = rows.Where(row => ActiveQuarantineForGame(checkFactory, row.GameId).Count > 0).ToList();
        if (quarantinedRows.Count > 0)
        {
            MessageBox.Show(this, $"{quarantinedRows.Count} 个游戏仍有活动隔离缓存。删除记录会丢失隔离区恢复索引，已停止整个批次。请先恢复隔离缓存或等待按保留期清理。", "隔离缓存保护", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var running = selected.Count(row => IsRowRunning(row));
        var totalCacheMb = rows.Sum(row => row.CacheMb);
        var preview =
            $"将临时删除 {rows.Count} 条 VGC 插件记录。\n\n" +
            $"选中总数：{selected.Count}\n" +
            $"将跳过运行中：{running}\n" +
            $"涉及缓存大小：{totalCacheMb:N0} MB\n\n" +
            "将删除：\n" +
            "- VGC SQLite 记录及其关联索引\n" +
            "- 可确认归属的 Wrapper 快捷方式\n\n" +
            "将保留：\n" +
            "- NAS/G 盘游戏源文件\n" +
            "- Vnite 游戏条目、标题、封面、标签\n" +
            "- 用户存档\n" +
            "- 本地缓存目录、Manifest、存档备份 ZIP、日志与诊断报告\n\n" +
            "仅适用于未关联 Vnite 的孤立记录。清理缓存请单独使用“清除缓存”。\n\n" +
            "不会设置永久忽略；如果游戏仍位于接管根目录，之后可以重新接管。\n\n是否继续？";
        if (MessageBox.Show(this, preview, "批量删除插件记录", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        if (MessageBox.Show(this, "请再次确认：只删除 VGC 插件记录，不删除游戏本体。", "批量删除插件记录", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

        var databaseOptions = new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath());
        var wasMaintenanceEnabled = IsMaintenanceModeEnabled();
        if (!wasMaintenanceEnabled)
        {
            SetMaintenanceMode(true, "control_panel_batch_delete_records");
        }

        try
        {
            _lastUndoBackupPath = BackupDatabase(databaseOptions.DatabasePath, "batch-delete-plugin-records");
            var factory = new SqliteConnectionFactory(databaseOptions);
            new MigrationRunner(factory).Initialize();
            var repository = new GameRepository(factory);
            var deleted = 0;
            var warnings = new List<string>();
            foreach (var row in rows)
            {
                var game = repository.GetById(row.GameId);
                if (game is null)
                {
                    warnings.Add($"{row.Name}: 记录不存在");
                    continue;
                }

                try
                {
                    TryDeleteShortcutForGame(game.GameId, row.ShortcutPath);
                    repository.Delete(game.GameId);
                    deleted++;
                }
                catch (Exception error)
                {
                    warnings.Add($"{row.Name}: {error.Message}");
                }
            }

            RecordOperation("batch_delete_plugin_records", null, rows, $"已删除 {deleted} 条 VGC 记录；备份 {_lastUndoBackupPath}", warnings);
            MessageBox.Show(this, $"已删除 {deleted} 条 VGC 记录，跳过/失败 {warnings.Count} 条。可在“设置与诊断”里撤销上次操作。", "批量删除插件记录", MessageBoxButtons.OK, warnings.Count == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            LoadStatus();
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"批量删除失败：{error.Message}", "批量删除插件记录", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (!wasMaintenanceEnabled)
            {
                SetMaintenanceMode(false, "");
            }
        }
    }

    private void ShowDeleteFromVnitePreview()
    {
        if (GetSelectedRow() is not { } row)
        {
            MessageBox.Show(this, "请先选择一个游戏。", "从 Vnite 删除", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        MessageBox.Show(
            this,
            $"高级危险操作：从 Vnite 删除游戏条目。\n\n游戏：{row.Name}\nVnite ID：{row.VniteId}\n\n当前插件没有可靠确认 Vnite 删除 API 的用户确认语义，因此不会直接删除 Vnite 条目。\n请在 Vnite 本体中删除游戏条目；如需重新检测，请使用“清除后重新检测并接管”。",
            "从 Vnite 删除（预览）",
            MessageBoxButtons.OK,
            MessageBoxIcon.Warning);
    }

    private void SetSelectedManagementIntent(ManagementIntent intent)
    {
        if (GetSelectedRow() is not { } row)
        {
            MessageBox.Show(this, "请先选择一个游戏。", "管理意图", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        BatchSetManagementIntent(intent);
    }

    private void ChangeSelectedLaunchMode() => ChangeLaunchMode(GetSelectedRow());

    private void ChangeLaunchMode(GameRow? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.GameId) || IsRowRunning(row))
        {
            MessageBox.Show(this, "请先选择已登记且未运行的游戏。", "启动模式", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        using var dialog = new Form
        {
            Text = "修改启动模式",
            Width = 360,
            Height = 180,
            StartPosition = FormStartPosition.CenterParent
        };
        var combo = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(12) };
        combo.Items.AddRange(["跟随默认", "直接启动", "翻译优先 EXE", "MTool 启动优先"]);
        combo.SelectedIndex = 0;
        var ok = new Button { Text = "确定", DialogResult = DialogResult.OK, Dock = DockStyle.Bottom };
        dialog.Controls.Add(combo);
        dialog.Controls.Add(ok);
        dialog.AcceptButton = ok;
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        var mode = combo.SelectedIndex switch
        {
            1 => GameLaunchModeOverride.Direct,
            2 => GameLaunchModeOverride.TranslationPreferred,
            3 => GameLaunchModeOverride.MTool,
            _ => GameLaunchModeOverride.Inherit
        };
        UpdateManagedGamePartial(row.GameId, (repository, game) =>
            repository.UpdateLaunchModeOverride(game.GameId, mode, DateTimeOffset.UtcNow), "已更新启动模式。");
    }

    private bool ConfirmBatch(string title, IReadOnlyList<GameRow> rows, string operation)
    {
        var preview = string.Join(Environment.NewLine, rows.Take(12).Select(row => $"- {row.Name}"));
        if (rows.Count > 12) preview += $"{Environment.NewLine}- ...另 {rows.Count - 12} 个";
        return MessageBox.Show(
            this,
            $"{operation}\n\n数量：{rows.Count}\n\n{preview}\n\n是否继续？",
            title,
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning) == DialogResult.Yes;
    }

    private static IEnumerable<string> BuildBatchDiagnosticsLines(IReadOnlyList<GameRow> rows)
    {
        yield return $"VGC 批量诊断 - {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}";
        yield return "";
        foreach (var row in rows)
        {
            yield return $"[{row.StatusIcon}] {row.Name}";
            yield return $"  Game ID: {row.GameId}";
            yield return $"  Vnite ID: {row.VniteId}";
            yield return $"  状态: {row.ManagedStatus} / {row.AdoptStatus} / {row.CacheStatus} / {row.LaunchStatus}";
            yield return $"  问题: {(string.IsNullOrWhiteSpace(row.Issue) ? "无" : row.Issue)}";
            yield return $"  根目录: {row.SourceRoot}";
            yield return $"  缓存目录: {row.CacheRoot}";
            yield return $"  启动程序: {row.ExecutablePath}";
            yield return $"  候选: {row.CandidatePrograms}";
            yield return "";
        }
    }
}
