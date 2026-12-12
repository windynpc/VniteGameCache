using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private void ClearSelectedCache()
    {
        if (GetSelectedRow() is not { } row || string.IsNullOrWhiteSpace(row.GameId))
        {
            MessageBox.Show(this, "请先选择一个已接管游戏。", "清除缓存", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var confirm = MessageBox.Show(
            this,
            $"将清除本地 SSD 缓存。\n\n游戏：{row.Name}\n缓存目录：{row.CacheRoot}\n缓存记录大小：{row.CacheMb:N0} MB（数据库记录值，非实时磁盘统计）\n\n不会删除 NAS/G 盘源游戏，不会删除 Vnite 标题、封面、标签，不会删除 VGC 游戏记录。\n默认会将上述缓存目录移入 Quarantine；如果 Quarantine 与缓存在同一磁盘，不会立即释放空间。\n\n是否继续？",
            "清除缓存",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning);
        if (confirm != DialogResult.Yes) return;

        try
        {
            var databaseOptions = new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath());
            var factory = new SqliteConnectionFactory(databaseOptions);
            new MigrationRunner(factory).Initialize();
            var cacheService = CreateCacheService(factory);
            var cacheManagement = new CacheManagementService(factory, cacheService, VgcSettingsStore.LoadRequired().ProtectConfigFiles);
            var result = cacheManagement.ClearCache(new CacheClearRequest(row.GameId, Force: false, Reason: "control_panel_clear_cache"));
            if (result.BlockedByPossibleSaveData && !result.Cleared)
            {
                var riskConfirm = MessageBox.Show(
                    this,
                    $"检测到可能的存档/用户数据，已阻止清除。\n\n检测到：\n- {string.Join("\n- ", result.DetectedUserDataPaths.Take(12))}\n\n如果你确认这些内容已经备份，可以强制移动完整缓存到 Quarantine。\n是否强制清除？",
                    "清除缓存被阻止",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning);
                if (riskConfirm != DialogResult.Yes) return;
                result = cacheManagement.ClearCache(new CacheClearRequest(row.GameId, Force: true, Reason: "control_panel_clear_cache_force"));
            }

            MessageBox.Show(
                this,
                $"清除缓存结果：{TranslateClearStatus(result.Status)}\nQuarantine：{result.QuarantineEntry?.QuarantinePath ?? "无"}",
                "清除缓存",
                MessageBoxButtons.OK,
                result.Cleared ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            LoadStatus();
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"清除缓存失败：{error.Message}", "清除缓存", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void RestoreSelectedQuarantine()
    {
        if (GetSelectedRow() is not { } row || IsRowRunning(row)) return;
        try
        {
            var factory = new SqliteConnectionFactory(new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath()));
            new MigrationRunner(factory).Initialize();
            var entry = ActiveQuarantineForGame(factory, row.GameId)
                .OrderByDescending(item => item.CreatedUtc)
                .FirstOrDefault();
            if (entry is null)
            {
                MessageBox.Show(this, "这个游戏没有可恢复的隔离缓存。", "恢复隔离缓存", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (!Directory.Exists(entry.QuarantinePath))
            {
                MessageBox.Show(this, $"隔离目录已不存在，无法恢复：\n{entry.QuarantinePath}\n\n记录仍保留，请先检查该路径和磁盘连接。", "恢复隔离缓存", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (Directory.Exists(entry.OriginalCacheRoot) && Directory.EnumerateFileSystemEntries(entry.OriginalCacheRoot).Any())
            {
                if (MessageBox.Show(this, $"目标缓存目录非空，恢复已停止，未覆盖任何文件：\n{entry.OriginalCacheRoot}\n\n点“是”打开目录查看内容。", "恢复隔离缓存", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                    OpenFolder(entry.OriginalCacheRoot);
                return;
            }
            if (MessageBox.Show(this, $"将隔离缓存移回原路径：\n{entry.QuarantinePath}\n→ {entry.OriginalCacheRoot}\n\n目标目录必须为空。是否继续？", "恢复隔离缓存", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            var cacheService = CreateCacheService(factory);
            var management = new CacheManagementService(factory, cacheService, VgcSettingsStore.LoadRequired().ProtectConfigFiles);
            var result = management.RestoreQuarantine(entry.QuarantineId);
            LoadStatus();
            MessageBox.Show(this, $"已恢复到：{result.RestoredPath}。请检查游戏启动和存档。", "恢复隔离缓存", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"恢复失败：{error.Message}", "恢复隔离缓存", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static string TranslateClearStatus(string status) => status switch
    {
        "cleared_to_quarantine" => "已移动到 Quarantine",
        "blocked_possible_save_data" => "检测到存档/用户数据，已阻止",
        "cache_in_use" => "缓存正在使用中",
        "cache_missing" => "缓存目录不存在",
        "game_not_found" => "插件记录不存在",
        _ => status
    };
}
