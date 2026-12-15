using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel.Tests;

[Collection("Radar UI")]
public sealed class TooltipTests
{
    private static void Isolated(Action<MainForm, string> test)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            var root = Directory.CreateTempSubdirectory("vgc-help-");
            var previous = Environment.GetEnvironmentVariable("VGC_DATA_ROOT");
            try
            {
                Environment.SetEnvironmentVariable("VGC_DATA_ROOT", root.FullName);
                Directory.CreateDirectory(VgcPaths.DataDirectory);
                new MigrationRunner(new SqliteConnectionFactory(new DatabaseOptions(VgcPaths.DatabasePath))).Initialize();
                using var main = new MainForm([], useTray: false) { ShowInTaskbar = false, Opacity = 0 };
                test(main, root.FullName);
            }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
            finally
            {
                Environment.SetEnvironmentVariable("VGC_DATA_ROOT", previous);
                SqliteConnection.ClearAllPools();
                root.Delete(true);
            }
        });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(45)));
        failure?.Throw();
    }

    private static IEnumerable<Control> Walk(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            yield return child;
            foreach (var nested in Walk(child)) yield return nested;
        }
    }

    private static ToolTip Check(Form form)
    {
        var tips = Assert.IsType<ControlPanelTooltips>(ControlPanelTooltips.For(form)).Tips;
        Assert.True(tips.ShowAlways);
        Assert.True(tips.IsBalloon);
        Assert.Equal((250, 100, 12000), (tips.InitialDelay, tips.ReshowDelay, tips.AutoPopDelay));
        var controls = Walk(form).Where(c => c is ButtonBase or ComboBox or NumericUpDown or ListView ||
            c is TextBox { ReadOnly: false, Parent: not NumericUpDown });
        Assert.NotEmpty(controls);
        foreach (var control in controls)
            Assert.True(tips.GetToolTip(control)?.Length is > 0 and <= 90, $"{form.Text} / {control}");
        return tips;
    }

    [Fact]
    public void BothViewsAndEveryExpertPageHaveTips() => Isolated((main, root) =>
    {
        main.Show();
        Application.DoEvents();
        var tips = Check(main);
        var buttons = Walk(main).OfType<Button>().ToArray();
        var guide = buttons.Single(b => b.Text == "？使用说明");
        Assert.True(guide.Visible && main.KeyPreview);
        var toggle = buttons.Single(b => b.Text == "切换到专家视图");
        var before = tips.GetToolTip(toggle);
        Assert.True(buttons.Single(b => b.Text == "一键释放空间").Visible);
        Assert.Contains(Walk(main).OfType<ProgressBar>(), p => p.Visible && tips.GetToolTip(p)!.Contains("磁盘"));
        toggle.PerformClick();
        Assert.Equal("切换到玩家视图", toggle.Text);
        Assert.NotEqual(before, tips.GetToolTip(toggle));
        var tabs = Walk(main).OfType<TabControl>().Single();
        Assert.True(tabs.Visible && tabs.ShowToolTips);
        Assert.Equal(5, tabs.TabCount);
        foreach (TabPage page in tabs.TabPages)
        {
            tabs.SelectedTab = page;
            Assert.True(guide.Visible && page.Visible);
            Assert.NotEmpty(page.ToolTipText);
            Assert.NotEmpty(Walk(page).OfType<Button>());
        }
        Assert.Equal(4, Walk(tabs).OfType<ComboBox>().Count());
        var cards = buttons.Where(b => b.Text.Contains('\n')).ToList();
        Assert.Equal(6, cards.Count);
        Assert.Contains(cards, b => b.Text.StartsWith("跳过/残留"));
        foreach (var card in cards)
            Assert.Equal(ControlPanelTooltips.Describe(card.Text), tips.GetToolTip(card));
        toggle.PerformClick();
        Assert.Equal(before, tips.GetToolTip(toggle));
        main.Close();
        Assert.Null(ControlPanelTooltips.For(main));
    });

    private static MainForm.GameRow Row(string root) => new("", "Fixture", Guid.NewGuid().ToString(),
        Guid.NewGuid().ToString(), ManagementIntent.Managed, "已接管", "", "已缓存", "", "", "", 0, "",
        root, root, "", "", "");

    private static T Field<T>(MainForm main, string key) => (T)typeof(MainForm)
        .GetField(key, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(main)!;

    private static void Raise(object target, string method, EventArgs args) =>
        (target is Control ? typeof(Control) : typeof(ToolStripItem))
            .GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(target, [args]);

    [Fact]
    public void HoverUpdatesImmediatelyAndOldLeaveDoesNotEraseNewTarget() => Isolated((main, root) =>
    {
        main.Show();
        Application.DoEvents();
        var status = Field<Label>(main, "_hoverLine");
        var tips = Check(main);
        var add = Walk(main).OfType<Button>().Single(b => b.Text == "+ 添加游戏 ▾");
        var toggle = Field<Button>(main, "_previewToggle");
        Raise(add, "OnMouseEnter", EventArgs.Empty);
        Assert.Equal("+ 添加游戏", tips.ToolTipTitle);
        Assert.Contains("网络来源", status.Text);
        Assert.DoesNotContain("网络来源", tips.GetToolTip(add)!);
        Raise(toggle, "OnMouseEnter", EventArgs.Empty);
        Raise(add, "OnMouseLeave", EventArgs.Empty);
        Assert.Contains("Alt+P", status.Text);
        Assert.Equal("隐藏预览", tips.ToolTipTitle);
        Raise(toggle, "OnMouseLeave", EventArgs.Empty);
        Assert.Equal(MainForm.HoverDefault, status.Text);
        Assert.Equal("批量清除缓存", ControlPanelTooltips.ShortName("批量清除缓存（2 个） ▾\n详情"));
        Assert.Equal("今晚玩", ControlPanelTooltips.ShortName("今晚玩 (15)"));
        var play = Field<Button>(main, "_play");
        Assert.False(play.Enabled);
        var host = play.Parent!;
        Raise(host, "OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, play.Left + 2, play.Top + 2, 0));
        Assert.Contains("【开始游戏】", status.Text);
        Assert.Contains("NAS", status.Text);
        Raise(host, "OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, -1, -1, 0));
        Assert.Equal(MainForm.HoverDefault, status.Text);
        main.Close();
    });

    [Fact]
    public void PlayerMenusCoverActionsAndLateNestedItemsRestoreOnClose() => Isolated((main, root) =>
    {
        main.Show();
        var status = Field<Label>(main, "_hoverLine");
        var menu = Field<ContextMenuStrip>(main, "_playerListMenu");
        var row = Row(root);
        main.BuildPlayerListMenu(row);
        var labels = VerifyMenu(menu).ToArray();
        foreach (var label in new[] { "开始游戏", "停止游戏", "固定保留 ▾", "启动策略 ▾", "存档雷达与时间线",
            "本地差异与补丁", "薄壳切换", "启动模式", "加入今晚玩", "发送到 ZScripter", "接回存档",
            "撤销接回", "打开本地缓存目录", "临时保留 7 天", "设置全局默认启动策略…" })
            Assert.Contains(label, labels);
        main.BuildPlayerListMenu(row with { CacheStatus = "运行中" });
        Assert.False(menu.Items[0].Enabled);
        Assert.True(menu.Items[1].Enabled);
        var add = Field<ContextMenuStrip>(main, "_addMenu");
        Assert.Equal(new[] { "添加目录", "添加压缩包" }, VerifyMenu(add));
        var parent = new ToolStripMenuItem("启动策略 ▾");
        add.Items.Add(parent);
        var child = parent.DropDownItems.Add("添加目录");
        Assert.NotEmpty(child.ToolTipText!);
        add.Show(main, new Point(12, 12));
        parent.ShowDropDown();
        var point = child.Bounds.Location + new Size(6, 6);
        Assert.Same(child, parent.DropDown.GetItemAt(point));
        typeof(ToolStrip).GetMethod("OnMouseMove", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(parent.DropDown, [new MouseEventArgs(MouseButtons.None, 0, point.X, point.Y, 0)]);
        Assert.Contains("【添加目录】", status.Text);
        Assert.Contains("NAS", status.Text);
        Raise(add, "OnMouseLeave", EventArgs.Empty);
        Assert.Contains("【添加目录】", status.Text);
        add.Close();
        Assert.Equal(MainForm.HoverDefault, status.Text);
        main.Close();
    });

    [Fact]
    public void PreviewPreferencePreservesOtherSettingsAndDefaultsVisible() => Isolated((main, root) =>
    {
        var path = Path.Combine(root, "prefs.json");
        Assert.True(PlayerShellState.ReadPreviewVisible(path));
        File.WriteAllText(path, "{broken");
        Assert.True(PlayerShellState.ReadPreviewVisible(path));
        File.WriteAllText(path, """{"player_preview_visible":"invalid","unknown":42}""");
        Assert.True(PlayerShellState.ReadPreviewVisible(path));
        PlayerShellState.SaveHandoffFolder(path, root);
        PlayerShellState.SaveTonightQueue(path, [new("one", "Fixture")]);
        PlayerShellState.SavePreviewVisible(path, false);
        Assert.False(PlayerShellState.ReadPreviewVisible(path));
        Assert.Equal(root, PlayerShellState.ReadHandoffFolder(path));
        Assert.Single(PlayerShellState.ReadTonightQueue(path));
        Assert.Contains("42", File.ReadAllText(path));
    });

    [Fact]
    public void PlayerLaunchTracksWaitingLiveAndExitAcrossSelectionAndCollapse() => Isolated((main, root) =>
    {
        Field<PlayerPreview>(main, "_preview").LoadPreview = (game, _) => new(game.Title, new Bitmap(1, 1));
        main.Show();
        Application.DoEvents();
        var a = Row(root);
        var b = Row(root);
        Field<List<MainForm.GameRow>>(main, "_allRows").AddRange([a, b]);
        typeof(MainForm).GetMethod("RefreshPlayerCachedList", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(main, null);
        var list = Field<ListBox>(main, "_cachedGames");
        var play = Field<Button>(main, "_play");
        var menu = Field<ContextMenuStrip>(main, "_playerListMenu");
        var exit = new TaskCompletionSource<string>();
        Action<string> ready = null!;
        var tracking = main.TrackLaunchAsync(a.GameId, (callback, _) => { ready = callback; return exit.Task; });
        Assert.False(play.Enabled);
        Assert.True(main.TrackLaunchAsync(a.GameId, (_, _) => throw new Exception("duplicate")).IsCompletedSuccessfully);
        Raise(list, "OnKeyDown", new KeyEventArgs(Keys.Enter));
        menu.Show(list, new Point(5, 5));
        Assert.False(menu.Items[0].Enabled);
        Assert.False(menu.Items[1].Enabled);
        ready("live");
        Assert.False(tracking.IsCompleted);
        Assert.True(play.Enabled);
        Assert.Equal("停止游戏", play.Text);
        Assert.False(menu.Items[0].Enabled);
        Assert.True(menu.Items[1].Enabled);
        menu.Close();
        Raise(list, "OnKeyDown", new KeyEventArgs(Keys.Enter));
        list.SelectedIndex = 1;
        Assert.Equal("开始游戏", play.Text);
        Assert.True(play.Enabled);
        Assert.NotEqual("live", Field<Label>(main, "_playerStatus").Text);
        Field<Button>(main, "_previewToggle").PerformClick();
        list.SelectedIndex = 0;
        Assert.True(Field<SplitContainer>(main, "_playerSplit").Panel2Collapsed);
        menu.Show(list, new Point(5, 5));
        Assert.True(menu.Items[1].Enabled);
        exit.SetResult("done");
        Assert.True(SpinWait.SpinUntil(() => { Application.DoEvents(); return tracking.IsCompletedSuccessfully; }, 3000));
        ready("stale");
        Assert.Equal("开始游戏", play.Text);
        Assert.True(play.Enabled);
        Assert.True(menu.Items[0].Enabled);
        Assert.False(menu.Items[1].Enabled);
        menu.Close();
        main.Close();
    });

    [Fact]
    public void PlayerLaunchFailureAndCloseReleaseObservation() => Isolated((main, root) =>
    {
        Field<PlayerPreview>(main, "_preview").LoadPreview = (game, _) => new(game.Title, new Bitmap(1, 1));
        main.Show();
        Application.DoEvents();
        var row = Row(root);
        Field<List<MainForm.GameRow>>(main, "_allRows").Add(row);
        typeof(MainForm).GetMethod("RefreshPlayerCachedList", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(main, null);
        var failed = main.TrackLaunchAsync(row.GameId, (_, _) => throw new IOException("fixture"));
        Assert.IsType<IOException>(failed.Exception!.InnerException);
        Assert.True(Field<Button>(main, "_play").Enabled);
        var exit = new TaskCompletionSource<string>();
        CancellationToken lifetime = default;
        Action<string> ready = null!;
        var pending = main.TrackLaunchAsync(row.GameId, (callback, token) =>
        {
            ready = callback;
            lifetime = token;
            return exit.Task;
        });
        main.Close();
        Assert.True(lifetime.IsCancellationRequested);
        ready("late");
        exit.SetResult("late");
        Assert.True(SpinWait.SpinUntil(() => { Application.DoEvents(); return pending.IsCompletedSuccessfully; }, 3000));
    });

    [Fact]
    public void ExplorerKeysQueueAndCollapseUseTheRealPlayerSelection() => Isolated((main, root) =>
    {
        main.Show();
        Application.DoEvents();
        var split = Field<SplitContainer>(main, "_playerSplit");
        var preview = Field<PlayerPreview>(main, "_preview");
        var cached = Field<ListBox>(main, "_cachedGames");
        var queue = Field<ListBox>(main, "_tonightGames");
        var tab = Field<RadioButton>(main, "_tonightTab");
        var rows = Field<List<MainForm.GameRow>>(main, "_allRows");
        var a = Row(root) with { Name = "A", CacheRoot = "", SourceRoot = @"\\offline.invalid\share" };
        var b = a with { Name = "B", GameId = "two", CacheStatus = "运行中" };
        rows.AddRange([a, b]);
        var count = 0;
        preview.LoadPreview = (game, _) =>
        {
            Interlocked.Increment(ref count);
            return new(game.Title + "\n徽章\n活动\n回执\n缓存\n存档\n补丁", new Bitmap(8, 8));
        };
        void Refresh(string method) => typeof(MainForm).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(main, null);
        void WaitFor(string name) => Assert.True(SpinWait.SpinUntil(() =>
        {
            Application.DoEvents();
            return preview.Cover.Image != null && preview.Summary.Text.StartsWith(name);
        }, 3000));
        bool Key(Keys key)
        {
            var args = new KeyEventArgs(key);
            Raise(main, "OnKeyDown", args);
            return args.SuppressKeyPress;
        }
        Refresh("RefreshPlayerCachedList");
        cached.SelectedIndex = 1;
        WaitFor("B");
        Assert.Equal("停止游戏", Field<Button>(main, "_play").Text);
        Assert.True(preview.Cover.Visible && preview.Actions.Visible && preview.Links.Visible);
        Assert.Contains(Walk(preview), c => c is Label { Text: "B" });
        Assert.True(split.Panel1.Width >= 320 && split.Panel2.Width >= 420);
        Assert.True(preview.Actions.Top > preview.Cover.Height);
        Assert.True(preview.Links.Top > preview.Actions.Bottom);
        Assert.True(Field<ProgressBar>(main, "_ssdSpace").Height > 0);
        var more = Field<ContextMenuStrip>(main, "_moreMenu");
        preview.Actions.Controls.OfType<Button>().Single(button => button.Text == "更多操作 ▾").PerformClick();
        Assert.Equal(9, VerifyMenu(more).Count());
        more.Close();
        var context = Field<ContextMenuStrip>(main, "_playerListMenu");
        context.Show(cached, new Point(8, 8));
        Assert.True(context.Visible);
        Assert.False(context.Items[0].Enabled);
        context.Close();
        var enter = new KeyEventArgs(Keys.Enter);
        Raise(cached, "OnKeyDown", enter);
        Assert.True(enter.SuppressKeyPress);
        Field<PlayerCacheQueue>(main, "_tonight").Add(new(a.GameId, a.Name));
        Refresh("RefreshTonightQueue");
        tab.Checked = true;
        Assert.Equal("今晚玩 (1)", tab.Text);
        Assert.True(queue.Visible && !cached.Visible);
        Assert.True(Field<ComboBox>(main, "_queuePicker").Visible);
        Assert.True(Field<Button>(main, "_cancelTonight").Visible);
        WaitFor("A");
        var image = preview.Cover.Image!;
        Assert.True(Key(Keys.Alt | Keys.P));
        Assert.True(split.Panel2Collapsed);
        Assert.Null(preview.Cover.Image);
        Assert.Throws<ArgumentException>(() => image.Width);
        Assert.False(PlayerShellState.ReadPreviewVisible(Path.Combine(VgcPaths.ConfigRoot, "ui-preferences.json")));
        Assert.True(Key(Keys.Control | Keys.F));
        Assert.True(cached.Visible && Field<TextBox>(main, "_playerSearchBox").Focused);
        Assert.Equal(1, cached.SelectedIndex);
        cached.SelectedIndex = 0;
        Assert.False(Key(Keys.P));
        Assert.Equal(2, count);
        Assert.True(Key(Keys.Alt | Keys.P));
        WaitFor("A");
        Field<Button>(main, "_switchView").PerformClick();
        var expert = Field<TextBox>(main, "_searchBox");
        expert.Text = "fixture";
        Field<TabControl>(main, "_tabs").SelectedIndex = 2;
        Assert.True(Key(Keys.Control | Keys.F));
        Assert.True(expert.Focused);
        Assert.Equal(expert.Text, expert.SelectedText);
        Assert.False(Key(Keys.Alt | Keys.P));
        Assert.True(Field<Label>(main, "_hoverLine").Visible);
        main.Close();
    });

    private static IEnumerable<string> VerifyMenu(ToolStrip menu)
    {
        Assert.True(menu.ShowItemToolTips);
        foreach (var action in menu.Items.OfType<ToolStripMenuItem>())
        {
            Assert.True(action.ToolTipText?.Length is > 0 and <= 90, action.Text);
            Assert.NotEqual(action.Text, action.ToolTipText);
            yield return action.Text!;
            if (action.HasDropDownItems)
                foreach (var child in VerifyMenu(action.DropDown)) yield return child;
        }
    }

    [Fact]
    public void RebuiltMenusIncludeDisabledCountedAndNestedActions() => Isolated((main, root) =>
    {
        ContextMenuStrip Menu(string field) => (ContextMenuStrip)typeof(MainForm)
            .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(main)!;
        var row = Row(root);
        var seen = new HashSet<string>();
        void Verify(params MainForm.GameRow[] rows)
        {
            main.BuildGameMenu([.. rows]);
            main.BuildCleanupMenu([.. rows]);
            main.BuildPlayerPinMenu(rows.FirstOrDefault());
            main.BuildPlayerPolicyMenu(rows.FirstOrDefault());
            foreach (var field in new[] { "_gameMenu", "_cleanupDeleteMenu", "_playerPinMenu", "_playerPolicyMenu" })
            {
                var labels = VerifyMenu(Menu(field)).ToArray();
                Assert.NotEmpty(labels);
                seen.UnionWith(labels);
            }
        }
        Verify();
        Verify(row, Row(root));
        Verify(row with { ManagedStatus = "未接管", ArchivePath = "fixture.zip" });
        Verify(row with { ManagementIntent = ManagementIntent.Ignored });
        Verify(row with { ManagementIntent = ManagementIntent.Suspended });
        Verify(row with { CacheStatus = "运行中" });
        Verify(row with { CacheStatus = "未缓存", VniteId = "" });
        File.WriteAllText(Path.Combine(root, "MTool_Game.exe"), "");
        Verify(row);
        File.WriteAllText(Path.Combine(root, "StartWithTool.bat"), @"""loaders\inject.exe"" ""fixture.exe"" ""loaders\fixture.dll""");
        Verify(row);
        foreach (var label in new[] { "刷新", "批量清除缓存（2 个）", "查询薄壳状态", "恢复管理", "取消忽略",
            "打开选中游戏 MTool 模板", "打开选中游戏 MTool EXE", "临时保留 7 天", "立即缓存", "定位游戏压缩包" })
            Assert.Contains(label, seen);
        Assert.Equal(ControlPanelTooltips.Describe("批量扫描接管残留（Dry Run）"),
            ControlPanelTooltips.Describe("批量扫描接管残留（Dry Run，123 个）"));
    });

    [Fact]
    public void FourDialogsOwnAndReleaseIndependentTips() => Isolated((main, root) =>
    {
        var row = Row(root);
        var database = VgcPaths.DatabasePath;
        var service = new ZScripterHandoff(new SqliteConnectionFactory(new DatabaseOptions(database)), root);
        using var thin = main.BuildThinShellDialog(null, () => Assert.Fail());
        using var radar = MainForm.BuildSaveRadar(row.GameId, row.VniteId, database);
        using var patches = MainForm.BuildPatchDialog(row.GameId, database, _ => { });
        using var export = main.BuildExportDialog(row, service, new("Fixture", [], 0, 0, ["save"]));
        var distinct = new HashSet<ToolTip> { Check(main) };
        foreach (var dialog in new[] { thin, radar, patches, export })
        {
            var tips = Check(dialog);
            Assert.True(distinct.Add(tips));
            var disposed = false;
            tips.Disposed += (_, _) => disposed = true;
            dialog.Dispose();
            Assert.True(disposed);
            Assert.Null(ControlPanelTooltips.For(dialog));
        }
    });

    [Fact]
    public void DisabledButtonIsFoundThroughDisabledContainerWithoutEnablingIt() => Isolated((main, root) =>
    {
        using var dialog = main.BuildThinShellDialog(null, () => Assert.Fail());
        dialog.Opacity = 0;
        dialog.ShowInTaskbar = false;
        dialog.Show();
        Application.DoEvents();
        var button = Walk(dialog).OfType<Button>().Single(b => b.Text == "取消执行");
        var point = dialog.PointToClient(button.PointToScreen(new Point(4, 4)));
        Assert.Same(button, ControlPanelTooltips.DisabledAt(dialog, point));
        button.Parent!.Enabled = false;
        Assert.Same(button, ControlPanelTooltips.DisabledAt(dialog, point));
        Assert.False(button.Enabled);
        var tips = Check(dialog);
        Assert.Contains("收尾", tips.GetToolTip(button));
        var popped = false;
        tips.Popup += (_, e) => popped = e.AssociatedWindow == dialog;
        var host = button.Parent.Parent!;
        var local = host.PointToClient(dialog.PointToScreen(point));
        typeof(Control).GetMethod("OnMouseMove", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(host, [new MouseEventArgs(MouseButtons.None, 0, local.X, local.Y, 0)]);
        var binding = ControlPanelTooltips.For(dialog)!;
        binding.CheckHover(point, Environment.TickCount64 + tips.InitialDelay);
        Assert.True(popped);
        Assert.False(button.Enabled);
        binding.CheckHover(Point.Empty, Environment.TickCount64);
        dialog.Close();
        Assert.Null(ControlPanelTooltips.For(dialog));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DisposedRadarIgnoresLateCompletion(bool fail) => Isolated((main, root) =>
    {
        using var dialog = new Form();
        var layout = new Panel();
        dialog.Controls.Add(layout);
        var completion = new TaskCompletionSource();
        var pending = MainForm.RunRadarAction(dialog, layout, () => completion.Task);
        Assert.False(layout.Enabled);
        dialog.Dispose();
        if (fail) completion.SetException(new IOException("fixture"));
        else completion.SetResult();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!pending.IsCompleted && watch.ElapsedMilliseconds < 2000) Application.DoEvents();
        Assert.True(pending.IsCompletedSuccessfully);
        Assert.True(layout.IsDisposed);
        Assert.False(layout.Enabled);
    });

    [Fact]
    public void HelpButtonAndF1OpenTheSameScrollableGuide() => Isolated((main, root) =>
    {
        main.Show();
        Application.DoEvents();
        Assert.Empty(main.OwnedForms);
        string Open(Action show)
        {
            string? text = null;
            using var timer = new System.Windows.Forms.Timer { Interval = 30 };
            timer.Tick += (_, _) =>
            {
                if (main.OwnedForms.FirstOrDefault() is not { } dialog) return;
                timer.Stop();
                var box = dialog.Controls.OfType<TextBox>().SingleOrDefault();
                if (box is { Multiline: true, ReadOnly: true, ScrollBars: ScrollBars.Vertical }) text = box.Text;
                var escape = new KeyEventArgs(Keys.Escape);
                typeof(Control).GetMethod("OnKeyDown", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(dialog, [escape]);
                if (!dialog.KeyPreview || !escape.SuppressKeyPress || dialog.DialogResult != DialogResult.Cancel)
                {
                    text = null;
                    dialog.Close();
                }
            };
            timer.Start();
            show();
            return Assert.IsType<string>(text);
        }
        var guide = Open(Walk(main).OfType<Button>().Single(b => b.Text == "？使用说明").PerformClick);
        var key = new KeyEventArgs(Keys.F1);
        Assert.Equal(guide, Open(() => typeof(Control).GetMethod("OnKeyDown", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(main, [key])));
        Assert.True(key.SuppressKeyPress);
        foreach (var phrase in new[] { "本地秒开", "不唤醒 NAS", "薄壳", "受支持", "已有存档", "时间线", "释放 SSD",
            "固定保留", "补丁", "ZScripter", "iPad", "冲突副本", "不改 NAS 原件", "保护资产", "不会自动到期删除",
            "事前备份", "缺失或为空", "首次回滚快照", "完全退出", "悬停" }) Assert.Contains(phrase, guide);
        main.Close();
    });
}
