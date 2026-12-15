using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private readonly Dictionary<string, string> _localAuditSummaries = new();

    private void OpenLocalPatches()
    {
        if (GetSelectedRow() is not { } row) return;
        try
        {
            using var dialog = BuildPatchDialog(row.GameId, VgcSettingsStore.ResolveDatabasePath(),
                summary => _localAuditSummaries[row.GameId] = summary);
            dialog.ShowDialog(this);
            UpdateDetailsPanel();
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
        var list = new ListBox { Dock = DockStyle.Fill, HorizontalScrollbar = true, IntegralHeight = false };
        var message = new Label { Dock = DockStyle.Top, Height = 62, Padding = new Padding(6) };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true };
        dialog.Controls.AddRange([list, message, actions]);
        string? bundle = null;
        var backup = new Button { Text = "备份补丁到保险箱", AutoSize = true, Margin = new Padding(6), Padding = new Padding(8, 4, 8, 4) };
        var restore = new Button { Text = "还原匹配补丁", AutoSize = true, Margin = new Padding(6), Padding = new Padding(8, 4, 8, 4) };
        backup.Click += async (_, _) => await Run(() =>
        {
            var saved = vault.Backup(id);
            return $"已备份 {saved.Files} 个文件 · {saved.Path}";
        });
        restore.Click += async (_, _) =>
        {
            if (bundle is not { } selected || MessageBox.Show(dialog,
                $"确认还原此补丁包？将先备份当前目标。发现其他改动或无法验证时会停止。\n{selected}",
                "确认还原补丁", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            await Run(() => $"已还原，事前备份位于 {vault.Restore(id, selected).BeforeRestore}");
        };
        actions.Controls.AddRange([CreateButton("重新扫描", async (_, _) => await Run()), backup, restore]);
        dialog.FormClosing += (_, e) => e.Cancel = !actions.Enabled;
        dialog.Shown += async (_, _) => await Run();
        _ = new ControlPanelTooltips(dialog);
        return dialog;

        async Task Run(Func<string>? action = null)
        {
            actions.Enabled = false;
            backup.Enabled = restore.Enabled = false;
            message.Text = "正在核验本地文件…";
            list.Items.Clear();
            try
            {
                var receipt = action == null ? null : await Task.Run(action);
                var report = await Task.Run(() => new LocalCacheDiff(factory).Scan(id));
                bundle = await Task.Run(() => vault.Restorable(id));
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
                message.Text = summary + "\r\n" + (receipt ?? (bundle != null ? "存在匹配的补丁包，可确认还原。" : "仅备份补丁和 Mod。未核验的目标不会被覆盖。"));
                foreach (var group in groups)
                {
                    list.Items.Add($"【{group.Name}】");
                    foreach (var item in group.Files)
                    {
                        var state = item.Change switch { "Modified" => "覆写", "Added" => "新增", _ => "无法核验" };
                        list.Items.Add($"    {state} · {item.SizeBytes:N0} B · {item.ModifiedUtc.ToLocalTime():G} · {item.RelativePath}");
                    }
                }
                backup.Enabled = report.HasPatches && report.SourceFingerprint != null && !report.SkippedLinks;
                restore.Enabled = bundle != null;
            }
            catch (Exception error) { message.Text = $"操作已停止 · {error.Message}"; }
            finally { actions.Enabled = true; }
        }
    }
}
