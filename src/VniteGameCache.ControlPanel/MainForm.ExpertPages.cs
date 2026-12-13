namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private TabPage CreateTaskPage()
    {
        var page = new TabPage("缓存任务");
        var text = CreateReadonlyPageText();
        text.Text = BuildTaskPageText();
        var buttons = CreatePageButtonBar(
            ("刷新任务", () => text.Text = BuildTaskPageText()),
            ("清理建议", ShowCleanupSuggestions),
            ("清除选中缓存", ClearSelectedCache));
        page.Controls.Add(CreatePageLayout(text, buttons));
        return page;
    }

    private TabPage CreateRepairPage()
    {
        var page = new TabPage("修复中心");
        var text = CreateReadonlyPageText();
        text.Text = BuildRepairPageText();
        var buttons = CreatePageButtonBar(
            ("检查可还原性", () => RunRestorePlan(text, "check")),
            ("预览还原计划", () => RunRestorePlan(text, "preview")),
            ("执行全部安全还原", () => RunRestorePlan(text, "apply")),
            ("恢复上次接管状态", () => RunRestorePlan(text, "undo")),
            ("检查接管一致性", () => RequestTakeoverConsistency(apply: false)),
            ("一键安全修复", () => RequestTakeoverConsistency(apply: true)),
            ("薄壳路由管理 (117 KiB v2)", () => OpenThinShellManagerDialog()),
            ("批量重新接管", () => BatchReAdoptSelected()),
            ("打开一致性诊断", OpenTakeoverConsistencyDiagnosticsReport),
            ("打开接管诊断", OpenAdoptDiagnosticsReport),
            ("打开接管残留诊断", OpenTakeoverResidueDiagnosticsReport),
            ("一键修复接管", RequestAdoptRepair),
            ("清除 VGC 启动设置（保留记录）", () => RequestClearTakeoverProperties(readopt: false, deletePluginRecord: false, dryRun: false)),
            ("清除后重新检测并接管", () => RequestClearTakeoverProperties(readopt: true, deletePluginRecord: false, dryRun: false)),
            ("扫描过期记录", ScanObsoleteRecords),
            ("扫描重复游戏", ScanDuplicateGames),
            ("仅删孤立 VGC 记录（高级）", DeleteSelectedRecord));
        page.Controls.Add(CreatePageLayout(text, buttons));
        return page;
    }

    private TabPage CreateOperationPage()
    {
        var page = new TabPage("操作记录");
        var text = CreateReadonlyPageText();
        text.Text = BuildOperationPageText();
        var buttons = CreatePageButtonBar(
            ("刷新记录", () => text.Text = BuildOperationPageText()),
            ("查看最近启动详情", OpenLatestLaunchDetail),
            ("打开日志目录", () => OpenFolder(_logRoot)));
        page.Controls.Add(CreatePageLayout(text, buttons));
        return page;
    }

    private TabPage CreateSettingsPage()
    {
        var page = new TabPage("设置与诊断");
        var text = CreateReadonlyPageText();
        text.Text = BuildSettingsPageText();
        var buttons = CreatePageButtonBar(
            ("刷新", () => { LoadStatus(); text.Text = BuildSettingsPageText(); }),
            ("全局启动策略", () => { ChangeGlobalLaunchPolicy(); text.Text = BuildSettingsPageText(); }),
            ("维护模式", ToggleMaintenanceMode),
            ("备份状态", BackupVgcState),
            ("恢复状态", RestoreVgcState),
            ("撤销上次操作", UndoLastOperation),
            ("发布校验", RunReleaseValidation),
            ("自检报告", OpenHealthCheckReport),
            ("打开项目目录", () => OpenFolder(_projectRoot)),
            ("打开日志目录", () => OpenFolder(_logRoot)),
            ("打开 MTool/MCenter", OpenMToolCenter),
            ("生成 MTool Bridge 探针", CreateMToolBridgeProbe),
            ("打开 MTool 链接目录", OpenMToolLinksRoot));
        page.Controls.Add(CreatePageLayout(text, buttons));
        return page;
    }

    private static TextBox CreateReadonlyPageText() => new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Both,
        WordWrap = false,
        Font = new Font("Consolas", 9)
    };

    private static Control CreatePageLayout(Control content, Control buttons)
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1, Padding = new Padding(8) };
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(content, 0, 0);
        layout.Controls.Add(buttons, 0, 1);
        return layout;
    }

    private static Control CreatePageButtonBar(params (string Text, Action Action)[] actions)
    {
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, AutoSize = true };
        foreach (var action in actions)
        {
            buttons.Controls.Add(CreateButton(action.Text, (_, _) => action.Action()));
        }

        return buttons;
    }

    private static Control CreateStatusRow(string title, Label value)
    {
        value.AutoSize = true;
        value.Dock = DockStyle.Fill;
        value.Text = "读取中...";

        var row = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            AutoSize = true,
            Padding = new Padding(0, 3, 0, 3)
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 95));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.Controls.Add(new Label { Text = title, AutoSize = true, Font = new Font(SystemFonts.DefaultFont, FontStyle.Bold) }, 0, 0);
        row.Controls.Add(value, 1, 0);
        return row;
    }

    private static Button CreateButton(string text, EventHandler onClick)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            Padding = new Padding(8, 4, 8, 4),
            Margin = new Padding(6)
        };
        if (!AllowsAction(text)) button.Enabled = false;
        button.Click += onClick;
        return button;
    }
}
