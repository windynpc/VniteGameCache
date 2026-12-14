using VniteGameCache.Persistence;

using VniteGameCache.Contracts;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private void ConfigureGameGridColumns()
    {
        _gamesGrid.Columns.Clear();
        AddColumn(nameof(GameRow.StatusIcon), "状态", 54);
        AddColumn(nameof(GameRow.Name), "游戏名称", 230);
        AddColumn(nameof(GameRow.ManagedStatus), "管理状态", 90);
        AddColumn(nameof(GameRow.AdoptStatus), "接管状态", 110);
        AddColumn(nameof(GameRow.CacheStatus), "缓存状态", 90);
        AddColumn(nameof(GameRow.LaunchMode), "启动模式", 100);
        AddColumn(nameof(GameRow.TranslationStatus), "可翻译状态", 340);
        AddColumn(nameof(GameRow.Issue), "问题", 260);
        AddColumn(nameof(GameRow.LastPlayed), "最近游玩", 125);
        AddColumn(nameof(GameRow.CacheMb), "缓存大小(MB)", 110);
        AddColumn(nameof(GameRow.GameId), "Game ID", 170, false);
        AddColumn(nameof(GameRow.VniteId), "Vnite ID", 150, false);
        AddColumn(nameof(GameRow.LaunchStatus), "启动状态", 110, false);
        AddColumn(nameof(GameRow.SourceRoot), "游戏根目录", 240, false);
        AddColumn(nameof(GameRow.CacheRoot), "缓存目录", 240, false);
        AddColumn(nameof(GameRow.ExecutablePath), "启动程序", 220, false);
        AddColumn(nameof(GameRow.ShortcutPath), "启动快捷方式", 220, false);
        AddColumn(nameof(GameRow.CandidatePrograms), "候选启动程序", 220, false);
    }

    private void AddColumn(string propertyName, string headerText, int width, bool visible = true)
    {
        _gamesGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            DataPropertyName = propertyName,
            HeaderText = headerText,
            Name = propertyName,
            Width = width,
            Visible = visible,
            SortMode = DataGridViewColumnSortMode.Automatic
        });
    }

    private void ConfigureGameContextMenu()
    {
        _gamesGrid.ContextMenuStrip = _gameMenu;
        _gameMenu.Opening += (_, _) => RebuildGameContextMenu();
    }

    private void AddMenuItem(string text, Action action)
    {
        if (!AllowsAction(text)) return;
        _gameMenu.Items.Add(text, null, (_, _) => action());
    }

    private void ShowCleanupDeleteMenu(Control anchor)
    {
        _cleanupDeleteMenu.Items.Clear();
        var selected = GetSelectedRows();
        if (selected.Count > 1)
        {
            AddCleanupMenuItem($"批量清除缓存（{selected.Count} 个）", BatchClearCacheSelected, selected.Any(row => !IsRowRunning(row)));
            AddCleanupMenuItem($"批量扫描接管残留（Dry Run，{selected.Count} 个）", () => RequestClearTakeoverProperties(readopt: false, deletePluginRecord: false, dryRun: true), selected.Any(row => !IsRowRunning(row)));
            AddCleanupMenuItem($"批量清除接管属性（{selected.Count} 个）", () => RequestClearTakeoverProperties(readopt: false, deletePluginRecord: false, dryRun: false), selected.Any(row => !IsRowRunning(row)));
            AddCleanupMenuItem($"批量清除后重新接管（{selected.Count} 个）", () => RequestClearTakeoverProperties(readopt: true, deletePluginRecord: false, dryRun: false), selected.Any(row => !IsRowRunning(row)));
            AddCleanupMenuItem($"批量解除 VGC 接管并删记录（保留缓存，{selected.Count} 个）", () => RequestClearTakeoverProperties(readopt: false, deletePluginRecord: true, dryRun: false), selected.Any(row => !IsRowRunning(row)));
            AddCleanupMenuItem($"批量仅删孤立 VGC 记录（高级，{selected.Count} 个）", BatchDeleteSelectedRecords, selected.Any(row => !IsRowRunning(row)));
            AddCleanupMenuItem($"批量解除接管（{selected.Count} 个）", () => BatchSetManagementIntent(ManagementIntent.Unmanaged), selected.Any(row => row.ManagedStatus == "已接管" && !IsRowRunning(row)));
            AddCleanupMenuItem($"批量永久忽略（{selected.Count} 个）", () => BatchSetManagementIntent(ManagementIntent.Ignored), selected.Any(row => !IsRowRunning(row)));
            _cleanupDeleteMenu.Show(anchor, new Point(0, anchor.Height));
            return;
        }

        var row = selected.FirstOrDefault() ?? GetSelectedRow();
        if (row is null)
        {
            AddCleanupMenuItem("请先选择一个游戏", () => { }, enabled: false);
            _cleanupDeleteMenu.Show(anchor, new Point(0, anchor.Height));
            return;
        }

        var isRunning = IsRowRunning(row);
        if (isRunning)
        {
            AddCleanupMenuItem("游戏正在运行，停止后才能执行危险操作", () => { }, enabled: false);
            _cleanupDeleteMenu.Items.Add(new ToolStripSeparator());
        }

        AddCleanupMenuItem("清除缓存", ClearSelectedCache, !isRunning && CanClearCache(row));
        AddCleanupMenuItem("恢复最近隔离缓存", RestoreSelectedQuarantine, !isRunning && !string.IsNullOrWhiteSpace(row.GameId));
        AddCleanupMenuItem("清除 VGC 启动设置（保留记录）", () => RequestClearTakeoverProperties(readopt: false, deletePluginRecord: false, dryRun: false), !isRunning);
        AddCleanupMenuItem("清除后重新检测并接管", () => RequestClearTakeoverProperties(readopt: true, deletePluginRecord: false, dryRun: false), !isRunning);
        AddCleanupMenuItem("解除 VGC 接管并删记录（保留缓存）", () => RequestClearTakeoverProperties(readopt: false, deletePluginRecord: true, dryRun: false), !isRunning);
        AddCleanupMenuItem("仅删孤立 VGC 记录（高级）", DeleteSelectedRecord, !isRunning && !string.IsNullOrWhiteSpace(row.GameId) && string.IsNullOrWhiteSpace(row.VniteId));
        AddCleanupMenuItem("解除接管", () => SetSelectedManagementIntent(ManagementIntent.Unmanaged), !isRunning && row.ManagedStatus == "已接管" && row.ManagementIntent is not ManagementIntent.Ignored);
        if (row.ManagementIntent == ManagementIntent.Ignored)
        {
            AddCleanupMenuItem("取消忽略", () => SetSelectedManagementIntent(ManagementIntent.Managed), !isRunning);
        }
        else
        {
            AddCleanupMenuItem("永久忽略", () => SetSelectedManagementIntent(ManagementIntent.Ignored), !isRunning);
        }

        _cleanupDeleteMenu.Items.Add(new ToolStripSeparator());
        AddCleanupMenuItem("从 Vnite 删除（高级危险操作）", ShowDeleteFromVnitePreview, !isRunning);
        _cleanupDeleteMenu.Show(anchor, new Point(0, anchor.Height));
    }

    private void AddCleanupMenuItem(string text, Action action, bool enabled)
    {
        if (!AllowsAction(text)) return;
        var item = new ToolStripMenuItem(text) { Enabled = enabled };
        item.Click += (_, _) => action();
        _cleanupDeleteMenu.Items.Add(item);
    }

    private static bool IsRowRunning(GameRow row) =>
        row.CacheStatus == "运行中" ||
        row.LaunchExitStatus == SessionExitStatus.Running;

    private static bool CanClearCache(GameRow row) =>
        !string.IsNullOrWhiteSpace(row.CacheRoot) || row.CacheStatus is "已缓存" or "失败" or "需刷新" or "不完整";

    private void RebuildGameContextMenu()
    {
        _gameMenu.Items.Clear();
        var selected = GetSelectedRows();
        if (selected.Count > 1)
        {
            AddMenuItem("批量接管", BatchAdoptSelected);
            AddMenuItem("批量缓存", BatchCacheSelected);
            AddMenuItem("批量诊断", BatchDiagnoseSelected);
            AddMenuItem("批量忽略", () => BatchSetManagementIntent(ManagementIntent.Ignored));
            AddMenuItem("批量暂停", () => BatchSetManagementIntent(ManagementIntent.Suspended));
            AddMenuItem("批量清除缓存", BatchClearCacheSelected);
            AddMenuItem("批量扫描接管残留（Dry Run）", () => RequestClearTakeoverProperties(readopt: false, deletePluginRecord: false, dryRun: true));
            AddMenuItem("批量清除接管属性", () => RequestClearTakeoverProperties(readopt: false, deletePluginRecord: false, dryRun: false));
            AddMenuItem("批量清除后重新接管", () => RequestClearTakeoverProperties(readopt: true, deletePluginRecord: false, dryRun: false));
            AddMenuItem("批量解除 VGC 接管并删记录（保留缓存）", () => RequestClearTakeoverProperties(readopt: false, deletePluginRecord: true, dryRun: false));
            AddMenuItem("批量仅删孤立 VGC 记录（高级）", BatchDeleteSelectedRecords);
            AddMenuItem("批量解除接管", () => BatchSetManagementIntent(ManagementIntent.Unmanaged));
            return;
        }

        var row = selected.FirstOrDefault() ?? GetSelectedRow();
        if (row is null)
        {
            AddMenuItem("刷新", LoadStatus);
            return;
        }

        if (!string.IsNullOrWhiteSpace(row.SourceRoot)) AddMenuItem(
            string.IsNullOrWhiteSpace(row.ArchivePath) ? "打开游戏根目录" : "定位游戏压缩包", OpenSelectedSourceRoot);
        if (!string.IsNullOrWhiteSpace(row.CacheRoot)) AddMenuItem("打开游戏缓存目录", OpenSelectedCacheRoot);
        if (!string.IsNullOrWhiteSpace(row.GameId)) AddMenuItem("刷新此游戏源状态", RefreshSelectedGameSourceStatus);
        if (!string.IsNullOrWhiteSpace(row.GameId)) AddMenuItem("重新扫描可翻译状态", RefreshSelectedTranslationStatus);
        if (!string.IsNullOrWhiteSpace(row.GameId)) AddMenuItem("导出复制诊断", ExportSelectedCopyDiagnostics);

        if (row.ManagedStatus != "已接管")
        {
            AddMenuItem("接管", RequestAdoptRepair);
            AddMenuItem("打开待接管向导", OpenOnboardingWizard);
            AddMenuItem("启动程序管理", OpenExecutableManagerSelectedGame);
            AddMenuItem("选择启动程序", ManualRepairSelectedGame);
            AddMenuItem("选择游戏根目录", ManualRepairSelectedGame);
            AddMenuItem("清除接管属性", () => RequestClearTakeoverProperties(readopt: false, deletePluginRecord: false, dryRun: false));
            AddMenuItem("清除后重新检测", () => RequestClearTakeoverProperties(readopt: true, deletePluginRecord: false, dryRun: false));
            AddMenuItem("永久忽略", () => BatchSetManagementIntent(ManagementIntent.Ignored));
            AddMenuItem("查看诊断", DiagnoseSelectedGame);
            AddMenuItem("解除 VGC 接管并删记录（保留缓存）", () => RequestClearTakeoverProperties(readopt: false, deletePluginRecord: true, dryRun: false));
            return;
        }

        if (row.ManagementIntent == ManagementIntent.Ignored)
        {
            AddMenuItem("取消忽略", () => SetSelectedManagementIntent(ManagementIntent.Managed));
            AddMenuItem("查看历史", OpenLatestLaunchDetail);
            AddMenuItem("解除 VGC 接管并删记录（保留缓存）", () => RequestClearTakeoverProperties(readopt: false, deletePluginRecord: true, dryRun: false));
            return;
        }

        if (row.ManagementIntent == ManagementIntent.Suspended)
        {
            AddMenuItem("恢复管理", () => SetSelectedManagementIntent(ManagementIntent.Managed));
            AddMenuItem("查看诊断", DiagnoseSelectedGame);
            AddMenuItem("永久忽略", () => SetSelectedManagementIntent(ManagementIntent.Ignored));
            AddMenuItem("解除 VGC 接管并删记录（保留缓存）", () => RequestClearTakeoverProperties(readopt: false, deletePluginRecord: true, dryRun: false));
            return;
        }

        AddMenuItem("启动", LaunchSelectedGame);
        if (row.CacheStatus is "" or "未缓存" or "不完整" or "需刷新" or "失败") AddMenuItem("立即缓存", PrepareSelectedGameCache);
        if (row.CacheStatus is "已缓存" or "失败" or "需刷新")
        {
            AddMenuItem("验证缓存", DiagnoseSelectedGame);
            AddMenuItem("刷新缓存", PrepareSelectedGameCache);
            AddMenuItem("发送到 ZScripter", SendSelectedToZScripter);
            AddMenuItem("接回移动端存档", ImportSelectedZScripter);
            AddMenuItem("撤销移动端存档接回", UndoSelectedZScripter);
            AddMenuItem("清除缓存", ClearSelectedCache);
        }
        AddMenuItem("诊断", DiagnoseSelectedGame);
        AddMenuItem("启动前预检", PreviewSelectedLaunch);
        AddMenuItem("自动修复", RequestAdoptRepair);
        AddMenuItem("手动修复", ManualRepairSelectedGame);
        AddMenuItem("清除接管属性", () => RequestClearTakeoverProperties(readopt: false, deletePluginRecord: false, dryRun: false));
        AddMenuItem("清除后重新检测", () => RequestClearTakeoverProperties(readopt: true, deletePluginRecord: false, dryRun: false));
        AddMenuItem("修改启动模式", ChangeSelectedLaunchMode);
        AddMenuItem("修改启动策略", ChangeSelectedLaunchPolicy);
        if (ThinShellRouting.TryNormalizeVniteId(row.VniteId, out _))
        {
            var thinMenu = new ToolStripMenuItem("薄壳路由 (117 KiB v2)");
            thinMenu.DropDownItems.Add("切换为 v2 薄壳", null, async (_, _) => await ExecuteSingleThinShellActionAsync(row, "migrate"));
            thinMenu.DropDownItems.Add("回滚为 Legacy 共享", null, async (_, _) => await ExecuteSingleThinShellActionAsync(row, "rollback"));
            thinMenu.DropDownItems.Add("查询薄壳状态", null, async (_, _) => await ExecuteSingleThinShellActionAsync(row, "status"));
            thinMenu.DropDownItems.Add(new ToolStripSeparator());
            thinMenu.DropDownItems.Add("打开薄壳路由管理…", null, (_, _) => OpenThinShellManagerDialog(row.GameId));
            _gameMenu.Items.Add(thinMenu);
        }
        var mtoolArtifact = DetectMToolArtifact(row.CacheRoot, "");
        if (mtoolArtifact?.Kind is "bat" or "exe")
        {
            AddMenuItem("打开 MTool/MCenter", OpenMToolCenter);
            AddMenuItem("在新版 MTool 中添加游戏…", OpenSelectedGameForMTool);
            AddMenuItem(mtoolArtifact.Kind == "bat" ? "打开选中游戏 MTool 模板" : "打开选中游戏 MTool EXE", OpenSelectedMToolArtifact);
        }
        AddMenuItem("修改启动程序", ManualRepairSelectedGame);
        AddMenuItem("解除接管", () => SetSelectedManagementIntent(ManagementIntent.Unmanaged));
        AddMenuItem("暂停接管", () => SetSelectedManagementIntent(ManagementIntent.Suspended));
        AddMenuItem("同步存档", ImportSaveForSelectedGame);
        AddMenuItem("本地差异与补丁", OpenLocalPatches);
        AddMenuItem("存档雷达与时间线", () => OpenSaveRadar(GetSelectedRow()));
        AddMenuItem("查看最近启动", OpenLatestLaunchDetail);
        AddMenuItem("解除 VGC 接管并删记录（保留缓存）", () => RequestClearTakeoverProperties(readopt: false, deletePluginRecord: true, dryRun: false));
    }
}
