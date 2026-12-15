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
        Assert.Equal((400, 150, 12000), (tips.InitialDelay, tips.ReshowDelay, tips.AutoPopDelay));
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
