using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private TabPage CreateGameManagementPage()
    {
        var page = new TabPage("游戏管理");
        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Vertical,
            SplitterDistance = 860
        };

        var left = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1 };
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.Controls.Add(CreateGameFilters(), 0, 0);
        left.Controls.Add(_gamesGrid, 0, 1);
        left.Controls.Add(CreateGameActionArea(), 0, 2);

        _detailsText.Dock = DockStyle.Fill;
        _detailsText.Multiline = true;
        _detailsText.ReadOnly = true;
        _detailsText.ScrollBars = ScrollBars.Vertical;
        _detailsText.Font = new Font("Consolas", 9);
        _detailsText.Text = "选择一个游戏查看详情。";

        split.Panel1.Controls.Add(left);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        actions.Controls.Add(CreateButton("开始游戏", (_, _) => LaunchSelectedGame()));
        actions.Controls.Add(CreateButton("停止游戏", (_, _) => StopCurrentSession(GetSelectedRow())));
        actions.Controls.Add(CreateButton("启动模式", (_, _) => ChangeSelectedLaunchMode()));
        actions.Controls.Add(CreateButton("启动策略", (_, _) => ChangeSelectedLaunchPolicy()));
        split.Panel2.Controls.Add(_detailsText);
        split.Panel2.Controls.Add(actions);
        page.Controls.Add(split);
        return page;
    }

    private Control CreateGameFilters()
    {
        var panel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            AutoSize = true,
            Padding = new Padding(0, 0, 0, 6)
        };
        _searchBox.Width = 260;
        _searchBox.PlaceholderText = "搜索游戏名、路径、启动程序";
        _searchBox.TextChanged += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            _searchDebounceTimer.Start();
        };
        _onlyIssues.CheckedChanged += (_, _) => ApplyGameFilters();
        ConfigureFilter(_viewFilter, ["全部游戏", "需要处理", "接管残留", "未接管", "待接管", "未缓存", "已缓存", "启动失败", "目录失效", "重复记录", "已忽略", "已暂停", "最近游玩"]);
        ConfigureFilter(_managedFilter, ["全部管理状态", "已接管", "未接管", "独立"]);
        ConfigureFilter(_cacheFilter, ["全部缓存状态", "未缓存", "已缓存", "复制中", "验证中", "运行中", "失败"]);
        ConfigureFilter(_launchFilter, ["全部启动模式", "跟随默认", "直接启动", "翻译优先", "MTool"]);
        panel.Controls.Add(new Label { Text = "搜索", AutoSize = true, Padding = new Padding(0, 7, 4, 0) });
        panel.Controls.Add(_searchBox);
        panel.Controls.Add(_viewFilter);
        panel.Controls.Add(_onlyIssues);
        panel.Controls.Add(_managedFilter);
        panel.Controls.Add(_cacheFilter);
        panel.Controls.Add(_launchFilter);
        return panel;
    }

    private Control CreateGameActionArea()
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1, AutoSize = true };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(CreateGameActionBar(), 0, 0);
        _batchBar.Controls.Add(_selectionStatus);
        _batchBar.Controls.Add(CreateButton("批量接管", (_, _) => BatchAdoptSelected()));
        _batchBar.Controls.Add(CreateButton("批量缓存", (_, _) => BatchCacheSelected()));
        _batchBar.Controls.Add(CreateButton("批量诊断", (_, _) => BatchDiagnoseSelected()));
        _batchBar.Controls.Add(CreateButton("批量重新接管", (_, _) => BatchReAdoptSelected()));
        _batchBar.Controls.Add(CreateButton("批量忽略", (_, _) => BatchSetManagementIntent(ManagementIntent.Ignored)));
        _batchBar.Controls.Add(CreateButton("批量暂停", (_, _) => BatchSetManagementIntent(ManagementIntent.Suspended)));
        _batchBar.Controls.Add(CreateButton("批量清除缓存", (_, _) => BatchClearCacheSelected()));
        _batchBar.Controls.Add(CreateButton("批量清除接管属性", (_, _) => RequestClearTakeoverProperties(readopt: false, deletePluginRecord: false, dryRun: false)));
        _batchBar.Controls.Add(CreateButton("取消选择", (_, _) => _gamesGrid.ClearSelection()));
        layout.Controls.Add(_batchBar, 0, 1);
        return layout;
    }

    private static void ConfigureFilter(ComboBox comboBox, IEnumerable<string> items)
    {
        comboBox.DropDownStyle = ComboBoxStyle.DropDownList;
        comboBox.Width = 130;
        foreach (var item in items) comboBox.Items.Add(item);
        comboBox.SelectedIndex = 0;
        comboBox.SelectedIndexChanged += (_, _) =>
        {
            if (comboBox.FindForm() is MainForm form) form.ApplyGameFilters();
        };
    }

    private Control CreateGameActionBar()
    {
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            AutoSize = true
        };
        buttons.Controls.Add(CreateButton("刷新源状态", async (_, _) => await RefreshSourcesOnDemandAsync()));
        buttons.Controls.Add(CreateButton("薄壳路由管理 (117 KiB v2)", (_, _) => OpenThinShellManagerDialog()));
        buttons.Controls.Add(CreateButton("启动", (_, _) => LaunchSelectedGame()));
        buttons.Controls.Add(CreateButton("诊断", (_, _) => DiagnoseSelectedGame()));
        buttons.Controls.Add(CreateButton("导出复制诊断", (_, _) => ExportSelectedCopyDiagnostics()));
        buttons.Controls.Add(CreateButton("启动前预检", (_, _) => PreviewSelectedLaunch()));
        buttons.Controls.Add(CreateButton("自动修复", (_, _) => RequestAdoptRepair()));
        buttons.Controls.Add(CreateButton("手动修复", (_, _) => ManualRepairSelectedGame()));
        buttons.Controls.Add(CreateButton("启动程序", (_, _) => OpenExecutableManagerSelectedGame()));
        buttons.Controls.Add(CreateButton("立即缓存", (_, _) => PrepareSelectedGameCache()));
        var sizeButton = CreateButton("核算实际占用", async (_, _) => await MeasureSelectedGameSizeAsync());
        buttons.Controls.Add(sizeButton);
        buttons.Controls.Add(CreateButton("导入压缩包", async (_, _) => await RequestArchiveImportAsync(!HasVnite)));
        buttons.Controls.Add(CreateButton("导入结果", (_, _) => ShowArchiveImportResult()));
        buttons.Controls.Add(CreateButton("自动发现结果", (_, _) => ShowArchiveDiscoveryResult()));
        buttons.Controls.Add(CreateButton("清理 / 删除 ▼", (sender, _) =>
        {
            if (sender is Control control) ShowCleanupDeleteMenu(control);
        }));
        var more = CreateButton("更多操作", (sender, _) =>
        {
            if (sender is Control control) _gameMenu.Show(control, new Point(0, control.Height));
        });
        buttons.Controls.Add(more);
        return buttons;
    }
}
