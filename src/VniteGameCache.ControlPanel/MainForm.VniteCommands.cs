using System.Text.Json;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private void WriteAdoptRequest(IReadOnlyList<string> selectedGameIds, int maxCount)
    {
        Directory.CreateDirectory(_commandsRoot);
        var requestPath = Path.Combine(_commandsRoot, "adopt-existing-request.json");
        var payload = JsonSerializer.Serialize(new
        {
            command = "adopt-existing-apply",
            max_count = maxCount,
            selected_game_ids = selectedGameIds,
            requested_utc = DateTimeOffset.UtcNow
        }, new JsonSerializerOptions { WriteIndented = true });
        WriteAllTextAtomic(requestPath, payload);
        _adoptStatus.Text = "已写入接管请求；等待 Vnite 插件处理，稍后会自动刷新";
    }

    private void RequestTakeoverConsistency(bool apply)
    {
        var selected = GetSelectedRows();
        var selectedIds = selected
            .Select(row => string.IsNullOrWhiteSpace(row.VniteId) ? row.GameId : row.VniteId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var title = apply ? "一键安全修复" : "检查接管一致性";
        var preview = selectedIds.Count == 0
            ? $"{title} 将检查全部 Vnite/VGC 接管状态。"
            : $"{title} 将处理选中的 {selectedIds.Count} 个游戏。";
        preview += "\n\n不会删除 NAS/G 盘游戏源文件、Vnite 标题、封面、标签和用户存档。";
        if (apply)
        {
            preview += "\n\n会按安全规则修复 Wrapper 快捷方式、SQLite/PluginDB 映射和 Vnite 启动字段；多启动程序仍会进入人工确认。";
        }
        if (MessageBox.Show(this, preview, title, MessageBoxButtons.YesNo, apply ? MessageBoxIcon.Warning : MessageBoxIcon.Information) != DialogResult.Yes) return;

        Directory.CreateDirectory(_commandsRoot);
        var requestPath = Path.Combine(_commandsRoot, "takeover-consistency-request.json");
        var payload = JsonSerializer.Serialize(new
        {
            command = apply ? "takeover-consistency-repair" : "takeover-consistency-scan",
            apply,
            dry_run = !apply,
            selected_game_ids = selectedIds,
            requested_utc = DateTimeOffset.UtcNow
        }, new JsonSerializerOptions { WriteIndented = true });
        WriteAllTextAtomic(requestPath, payload);
        _adoptStatus.Text = apply
            ? "已写入一键安全修复请求；等待 Vnite 插件处理"
            : "已写入接管一致性检查请求；等待 Vnite 插件处理";
        RecordOperation(apply ? "takeover_consistency_repair_request" : "takeover_consistency_scan_request", null, selected, $"已写入请求：{requestPath}", []);
        MessageBox.Show(this, "已提交请求。Vnite 插件通常 10 秒内处理；稍后点击刷新查看结果。", title, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void BatchReAdoptSelected()
    {
        var rows = GetSelectedRows();
        if (rows.Count == 0)
        {
            RequestTakeoverConsistency(apply: true);
            return;
        }

        if (!ConfirmBatch("批量重新接管", rows, "统一检查并重写 VGC Wrapper 启动链路；不会修改标题、封面、标签和源游戏文件。")) return;
        RequestTakeoverConsistency(apply: true);
    }

    private void RequestClearTakeoverProperties(bool readopt, bool deletePluginRecord, bool dryRun)
    {
        if (HasPendingCommand("clear-takeover"))
        {
            MessageBox.Show(this, "上一次清除接管请求仍在等待或处理中，请等待结果后再提交。", "清除接管属性", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var selected = GetSelectedRows();
        if (selected.Count == 0 && GetSelectedRow() is { } row)
        {
            selected = new List<GameRow> { row };
        }

        var rows = selected
            .Where(row => !IsRowRunning(row))
            .ToList();
        if (rows.Count == 0)
        {
            MessageBox.Show(this, "请选择非运行中的游戏。", "清除接管属性", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var gameIds = rows
            .Select(row => string.IsNullOrWhiteSpace(row.VniteId) ? row.GameId : row.VniteId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (gameIds.Count == 0)
        {
            MessageBox.Show(this, "选中项没有 Vnite Game ID，无法清除 Vnite 启动属性。", "清除接管属性", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (deletePluginRecord && !dryRun)
        {
            var checkFactory = new SqliteConnectionFactory(new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath()));
            new MigrationRunner(checkFactory).Initialize();
            var games = new GameRepository(checkFactory);
            var profiles = new SaveProfileRepository(checkFactory);
            var protectedRows = rows.Where(row =>
            {
                var game = games.GetById(row.GameId) ?? (!string.IsNullOrWhiteSpace(row.VniteId) ? games.GetByVniteGameId(row.VniteId) : null);
                return game is not null && profiles.ListByGame(game.GameId).Count > 0;
            }).ToList();
            if (protectedRows.Count > 0)
            {
                MessageBox.Show(this, $"{protectedRows.Count} 个游戏有 Save Profile。删除 SQLite 记录会丢失存档备份索引，本次未提交。请先处理这些存档配置。", "存档索引保护", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            var quarantinedRows = rows.Select(row => games.GetById(row.GameId) ?? (!string.IsNullOrWhiteSpace(row.VniteId) ? games.GetByVniteGameId(row.VniteId) : null))
                .Where(game => game is not null)
                .SelectMany(game => ActiveQuarantineForGame(checkFactory, game!.GameId))
                .ToList();
            if (quarantinedRows.Count > 0)
            {
                MessageBox.Show(this, $"选中游戏仍有 {quarantinedRows.Count} 个活动隔离缓存。删除记录会丢失恢复索引，本次未提交。\n\n隔离路径示例：{quarantinedRows[0].QuarantinePath}\n\n请先恢复隔离缓存或等待按保留期清理。", "隔离缓存保护", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }

        var title = dryRun
            ? "扫描接管残留（Dry Run）"
            : readopt
                ? "清除后重新检测并接管"
                : deletePluginRecord
                    ? "解除 VGC 接管并删记录（保留缓存）"
                    : "清除 VGC 启动设置（保留记录）";
        var preview =
            $"将处理 {gameIds.Count} 个游戏。\n\n" +
            "将清除：Vnite 中 VGC 的 Wrapper/.lnk、--game-id、启动器路径、追踪字段，以及 PluginDB 接管映射和可确认归属的快捷方式。\n\n" +
            "将保留：Vnite 游戏条目及元数据、游戏根目录、NAS/G 盘源文件、用户存档、本地缓存、Manifest、备份 ZIP、日志和诊断报告。\n\n" +
            "清除启动字段后，重新接管或手动设置启动程序前，Vnite 可能无法直接启动该游戏。清理缓存请另用“清除缓存”。\n\n" +
            (dryRun ? "本次只生成预览，不写入 Vnite。\n\n" : "") +
            (readopt ? "清除后会请求插件重新接管；多个启动程序不会自动选第一个，会进入待处理。\n\n" : "") +
            (deletePluginRecord ? "同时会删除对应 VGC SQLite 记录及关联索引；有 Save Profile 时已阻止。执行前会备份数据库。\n\n" : "") +
            "是否继续？";
        if (MessageBox.Show(this, preview, title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

        if (deletePluginRecord)
        {
            try
            {
                _lastUndoBackupPath = BackupDatabase(VgcSettingsStore.ResolveDatabasePath(), "clear-takeover-delete-records");
            }
            catch (Exception error)
            {
                MessageBox.Show(this, $"数据库备份失败，已停止：{error.Message}", title, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
        }

        if (HasPendingCommand("clear-takeover"))
        {
            MessageBox.Show(this, "另一窗口已经提交清除接管请求，本次未覆盖。", title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var wasMaintenanceEnabled = IsMaintenanceModeEnabled();
        if (!wasMaintenanceEnabled)
        {
            SetMaintenanceMode(true, dryRun ? "control_panel_takeover_residue_dry_run" : "control_panel_clear_takeover_properties");
        }

        Directory.CreateDirectory(_commandsRoot);
        var requestPath = Path.Combine(_commandsRoot, "clear-takeover-request.json");
        var resultPath = Path.Combine(_commandsRoot, "clear-takeover-result.json");
        var requestId = Guid.NewGuid().ToString("N");
        var requestedUtc = DateTimeOffset.UtcNow.ToString("O");
        var payload = JsonSerializer.Serialize(new
        {
            request_id = requestId,
            command = "clear-takeover-properties",
            apply = !dryRun,
            dry_run = dryRun,
            readopt,
            delete_plugin_record = deletePluginRecord,
            selected_game_ids = gameIds,
            requested_utc = requestedUtc
        }, new JsonSerializerOptions { WriteIndented = true });
        WriteAllTextAtomic(resultPath, JsonSerializer.Serialize(new { status = "pending", request_id = requestId, requested_utc = requestedUtc }));
        WriteAllTextAtomic(requestPath, payload);
        _adoptStatus.Text = dryRun
            ? "已写入接管残留 Dry Run 请求；等待 Vnite 插件处理"
            : "已写入清除接管属性请求；等待 Vnite 插件处理";
        RecordOperation(dryRun ? "takeover_residue_dry_run_request" : "clear_takeover_properties_request", null, rows, $"已写入请求：{requestPath}", deletePluginRecord && _lastUndoBackupPath is not null ? [$"数据库备份：{_lastUndoBackupPath}"] : []);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(90);
        var refreshTimer = new System.Windows.Forms.Timer { Interval = 1_000 };
        refreshTimer.Tick += (_, _) =>
        {
            string? summary = null;
            var success = false;
            if (File.Exists(resultPath))
            {
                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(resultPath));
                    var result = document.RootElement;
                    if (GetString(result, "request_id") == requestId)
                    {
                        success = result.TryGetProperty("success", out var completed) && completed.ValueKind == JsonValueKind.True;
                        summary = success
                            ? $"已完成：{GetInt(result, "cleared_count")} 个；残留 {GetInt(result, "residue_count")} 项。"
                            : $"处理未全部成功：失败 {GetInt(result, "failed_count")} 个。{GetString(result, "error")}";
                    }
                }
                catch (Exception error) when (error is IOException or JsonException)
                {
                }
            }
            if (summary is null && DateTimeOffset.UtcNow < deadline) return;
            summary ??= "等待处理结果超时，无法确认是否完成。请查看接管残留诊断后再操作。";
            refreshTimer.Stop();
            refreshTimer.Dispose();
            if (!wasMaintenanceEnabled && IsMaintenanceModeEnabled())
            {
                SetMaintenanceMode(false, "");
            }
            LoadStatus();
            _adoptStatus.Text = summary;
            MessageBox.Show(this, summary, title, MessageBoxButtons.OK, success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        };
        refreshTimer.Start();
    }
}
