using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private readonly Dictionary<string, string> _localAuditSummaries = new();

    private void OpenLocalPatches() => OpenLocalPatchesFor(GetSelectedRow(), expert: true);

    private void OpenLocalPatchesFor(GameRow? row, bool expert = false)
    {
        if (row == null) return;
        try
        {
            using var dialog = BuildPatchDialog(row.GameId, VgcSettingsStore.ResolveDatabasePath(),
                summary => _localAuditSummaries[row.GameId] = summary);
            dialog.ShowDialog(this);
            if (expert) UpdateDetailsPanel();
            else RefreshPreview();
        }
        catch (Exception error) { MessageBox.Show(this, error.Message, "本地差异与补丁"); }
    }

    internal static Form BuildPatchDialog(string id, string database, Action<string> update)
    {
        LocalCacheDiff.EnsureLocalDatabase(database);
        var factory = new SqliteConnectionFactory(new DatabaseOptions(database, ReadOnly: true));
        var vault = new LocalPatchVault(factory);
        var dialog = new Form { Text = "本地差异与补丁", Width = 940, Height = 560,
            StartPosition = FormStartPosition.CenterParent, MinimumSize = new Size(700, 400) };
        var list = new ListView
        {
            Dock = DockStyle.Fill, View = View.Details, CheckBoxes = true, FullRowSelect = true,
            ShowGroups = false, HideSelection = false
        };
        list.Columns.Add("类别", 128);
        list.Columns.Add("变动", 85);
        list.Columns.Add("大小", 110, HorizontalAlignment.Right);
        list.Columns.Add("修改时间", 175);
        list.Columns.Add("相对路径", 395);
        var message = new Label { Dock = DockStyle.Top, Height = 86, Padding = new Padding(6) };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true };
        dialog.Controls.AddRange([list, message, actions]);
        string? bundle = null;
        var backup = new Button { Text = "备份补丁到保险箱", AutoSize = true, Margin = new Padding(6), Padding = new Padding(8, 4, 8, 4) };
        var restore = new Button { Text = "还原匹配补丁", AutoSize = true, Margin = new Padding(6), Padding = new Padding(8, 4, 8, 4) };
        var safe = false;
        var count = 0;
        var details = "";
        void Status(string? hint = null)
        {
            backup.Enabled = safe && count > 0;
            message.Text = $"{details}\r\n已勾选 {count} 项 · {hint ?? (safe ? "可选补丁、其他新增文件和译文。" : "基线缺失或存在链接，暂停备份。")}";
        }
        list.ItemCheck += (_, e) =>
        {
            var item = (LocalDifference)list.Items[e.Index].Tag!;
            if (e.NewValue == CheckState.Checked && !LocalPatchVault.CanSelect(item))
            {
                e.NewValue = CheckState.Unchecked;
                Status(item.Kind == "Save" ? "存档请使用存档雷达。" : "未核验或受保护的文件不可备份。");
                return;
            }
            if (e.CurrentValue == e.NewValue) return;
            count += e.NewValue == CheckState.Checked ? 1 : -1;
            Status();
        };
        void SelectFiles(Func<LocalDifference, bool> include)
        {
            list.BeginUpdate();
            try
            {
                foreach (ListViewItem row in list.Items)
                {
                    var item = (LocalDifference)row.Tag!;
                    row.Checked = LocalPatchVault.CanSelect(item) && include(item);
                }
            }
            finally { list.EndUpdate(); }
            count = list.CheckedItems.Count;
            Status();
        }
        backup.Click += async (_, _) =>
        {
            var files = list.CheckedItems.Cast<ListViewItem>().Select(r => ((LocalDifference)r.Tag!).RelativePath).ToArray();
            await Run(() =>
            {
                var saved = vault.Backup(id, files);
                return $"已备份 {saved.Files} 个文件 · {saved.Path}";
            });
        };
        restore.Click += async (_, _) =>
        {
            if (bundle is not { } selected || MessageBox.Show(dialog,
                $"确认还原此补丁包？将先备份当前目标。发现其他改动或无法验证时会停止。\n{selected}",
                "确认还原补丁", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            await Run(() => $"已还原，事前备份位于 {vault.Restore(id, selected).BeforeRestore}");
        };
        actions.Controls.AddRange([CreateButton("重新扫描", async (_, _) => await Run()),
            CreateButton("仅选补丁", (_, _) => SelectFiles(i => i.Kind == "LocalPatchOrMod")),
            CreateButton("全选可备份项", (_, _) => SelectFiles(_ => true)),
            CreateButton("清空勾选", (_, _) => SelectFiles(_ => false)), backup, restore]);
        dialog.FormClosing += (_, e) => e.Cancel = !actions.Enabled;
        dialog.Shown += async (_, _) => await Run();
        _ = new ControlPanelTooltips(dialog, (list, "差异列表"));
        return dialog;

        async Task Run(Func<string>? action = null)
        {
            safe = false;
            actions.Enabled = false;
            backup.Enabled = restore.Enabled = false;
            message.Text = "正在核验本地文件…";
            list.Items.Clear();
            count = 0;
            try
            {
                var receipt = action == null ? null : await Task.Run(action);
                var report = await Task.Run(() => new LocalCacheDiff(factory).Scan(id));
                bundle = await Task.Run(() => vault.Restorable(id));
                if (dialog.IsDisposed) return;
                var groups = report.Items.GroupBy(i => i.Kind).Select(g => (Name: g.Key switch
                {
                    "Save" => "存档", "Translation" => "译文", "LocalPatchOrMod" => "补丁 / Mod",
                    "OtherAdded" => "其他新增", _ => "未核验"
                }, Files: g.ToArray())).ToArray();
                var summary = string.Join("  ", groups.Select(g => $"{g.Name} {g.Files.Length} 项 / {g.Files.Sum(f => f.SizeBytes):N0} B"));
                if (summary.Length == 0) summary = "未发现可列出的差异";
                summary += $" · 扫描于 {DateTime.Now:G}";
                if (report.HasUnverified) summary += " · 存在未核验项或基线缺失";
                update(summary);
                details = summary + "\r\n" + (receipt ?? (bundle != null ? "存在匹配的补丁包，可确认还原。" : "存档请使用存档雷达。"));
                foreach (var group in groups)
                {
                    foreach (var item in group.Files)
                    {
                        var state = item.Change switch { "Modified" => "覆写", "Added" => "新增", _ => "无法核验" };
                        list.Items.Add(new ListViewItem(new[] { group.Name, state, $"{item.SizeBytes:N0} B",
                            $"{item.ModifiedUtc.ToLocalTime():G}", item.RelativePath }) { Tag = item });
                    }
                }
                safe = report.SourceFingerprint != null && !report.SkippedLinks;
                SelectFiles(i => i.Kind == "LocalPatchOrMod");
                restore.Enabled = bundle != null;
            }
            catch (Exception error) { if (!dialog.IsDisposed) message.Text = $"操作已停止 · {error.Message}"; }
            finally { if (!dialog.IsDisposed) actions.Enabled = true; }
        }
    }
}
