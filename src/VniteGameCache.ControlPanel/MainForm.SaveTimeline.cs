using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private void OpenSaveRadar(GameRow? row)
    {
        if (row == null) return;
        try
        {
            var id = RadarId(row.VniteId, row.GameId);
            var database = VgcSettingsStore.ResolveDatabasePath();
            using var dialog = BuildSaveRadar(id, row.VniteId, database);
            dialog.ShowDialog(this);
            UpdateDetailsPanel();
        }
        catch (Exception error) { MessageBox.Show(this, error.Message, "存档雷达与时间线"); }
    }

    internal static Form BuildSaveRadar(string id, string vniteId, string database)
    {
        var reader = new SqliteConnectionFactory(new DatabaseOptions(database, ReadOnly: true));
        var writer = new SqliteConnectionFactory(new DatabaseOptions(database));
        var service = new SaveProfileService(writer);
        var legacy = new GameRepository(reader).Bindings(id).FirstOrDefault(b => b.IsDefaultVnite && b.State == "Managed")?.ExternalId;
        var options = SaveRadar.ReadCompatible<RadarProfileOptions>(SaveRadar.OptionsPath, id, legacy);
        var exits = SaveRadar.ReadCompatible<RadarResult>(SaveRadar.ResultPath, id, vniteId)?.Candidates ?? [];
        var dialog = new Form { Text = "存档雷达与时间线", Width = 1020, Height = 690,
            MinimumSize = new Size(800, 600), StartPosition = FormStartPosition.CenterParent };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 8, Padding = new Padding(10) };
        dialog.Controls.Add(layout);
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var height in new[] { 0, 24, 0, 0, 0, 41, 35, 0 })
            layout.RowStyles.Add(new RowStyle(height == 0 ? SizeType.AutoSize : SizeType.Percent, height));
        FlowLayoutPanel Bar(int index)
        {
            var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
            layout.Controls.Add(bar, 0, index);
            return bar;
        }
        ListBox ListAt(int index)
        {
            var list = new ListBox { Dock = DockStyle.Fill, HorizontalScrollbar = true, IntegralHeight = false };
            layout.Controls.Add(list, 0, index);
            return list;
        }
        var scan = Bar(0);
        var candidates = ListAt(1);
        var profiles = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
        layout.Controls.Add(profiles, 0, 2);
        var settings = Bar(3);
        var automatic = new CheckBox { Text = "所选 Profile 退出后自动快照", AutoSize = true };
        var keep = new NumericUpDown { Minimum = 1, Maximum = 10, Width = 55 };
        var status = new Label { AutoSize = true };
        layout.Controls.Add(status, 0, 4);
        var history = ListAt(5);
        var changes = ListAt(6);
        var actions = Bar(7);
        IReadOnlyList<SaveProfileRecord> registered = [];
        IReadOnlyList<SavePoint> points = [];
        var paths = new List<string>();
        string? SelectedId() => profiles.SelectedIndex < 0 ? null : registered[profiles.SelectedIndex].SaveProfileId;
        void Candidates(IReadOnlyList<ExistingSave> found)
        {
            candidates.Items.Clear();
            paths.Clear();
            foreach (var item in found)
            {
                paths.Add(item.Path);
                candidates.Items.Add($"{item.ModifiedUtc.ToLocalTime():g} · {item.FileCount} 文件 · {item.TotalBytes:N0} B · {item.Reason} · {item.Path}");
            }
            foreach (var item in exits.Where(e => !paths.Contains(e.Path, StringComparer.OrdinalIgnoreCase)))
            {
                paths.Add(item.Path);
                candidates.Items.Add($"退出后 · {item.ModifiedUtc.ToLocalTime():g} · {item.Reason} · {item.Path}");
            }
            if (paths.Count > 0) candidates.SelectedIndex = 0;
            else candidates.Items.Add("暂无候选，可扫描本地已有存档");
        }
        void Reload(string? preferred)
        {
            profiles.Items.Clear();
            registered = new SaveProfileRepository(reader).ListByGame(id);
            foreach (var entry in registered) profiles.Items.Add($"已登记 · {entry.DisplayName} · {entry.ResolvedPath}");
            if (registered.Count > 0)
                profiles.SelectedIndex = Math.Max(0, registered.ToList().FindIndex(p => p.SaveProfileId == preferred));
            else status.Text = "尚未登记 Profile，请先扫描并确认候选。";
        }
        async Task Run(Func<Task> action)
        {
            if (!layout.Enabled) return;
            layout.Enabled = false;
            try { await action(); }
            catch (Exception error) { MessageBox.Show(dialog, error.Message, dialog.Text); }
            finally { layout.Enabled = true; }
        }
        dialog.FormClosing += (_, e) => e.Cancel = !layout.Enabled;
        async Task History()
        {
            history.Items.Clear();
            changes.Items.Clear();
            points = [];
            if (SelectedId() is not { } selected) return;
            automatic.Checked = options?.ProfileId == selected;
            keep.Value = Math.Clamp(options?.Keep ?? 3, 1, 10);
            var active = registered.FirstOrDefault(p => p.SaveProfileId == options?.ProfileId);
            status.Text = (options == null ? "自动快照已关闭" : $"自动快照 · {active?.DisplayName ?? "配置不可用"} · 保留 {keep.Value} 份")
                + "      时间线按新到旧排列，下方显示与上一份有效存档的差异";
            points = await Task.Run(() => new SaveTimeline(reader).List(selected));
            foreach (var point in points)
            {
                var source = point.Source switch { "Auto" => "自动快照", "Manual" => "手动", "BeforeImport" => "导入前",
                    "BeforeRestore" => "恢复前", "BeforeClear" => "清理前", _ => point.Source };
                history.Items.Add($"{point.CreatedUtc.LocalDateTime:G} · {source} · {point.FileCount} 文件 · {point.TotalBytes:N0} B · {point.Fingerprint} · {point.ArchivePath}");
            }
            if (points.Count > 0) history.SelectedIndex = 0;
            else changes.Items.Add("暂无可验证的快照");
        }
        history.SelectedIndexChanged += (_, _) =>
        {
            changes.Items.Clear();
            if (history.SelectedIndex < 0) return;
            foreach (var delta in points[history.SelectedIndex].Changes)
            {
                var kind = delta.Kind switch { "Added" => "新增", "Deleted" => "删除", _ => "修改" };
                changes.Items.Add($"{kind} · {delta.Name} · {delta.BeforeBytes?.ToString() ?? "—"} → {delta.AfterBytes?.ToString() ?? "—"} B");
            }
            if (changes.Items.Count == 0) changes.Items.Add(history.SelectedIndex == points.Count - 1 ? "最早的有效存档" : "内容相同");
        };
        scan.Controls.Add(CreateButton("扫描已有存档", async (_, _) => await Run(async () =>
            Candidates(await Task.Run(() => SaveRadar.ScanExisting(reader, id))))));
        scan.Controls.Add(CreateButton("确认为 Save Profile", async (_, _) => await Run(async () =>
        {
            if (candidates.SelectedIndex < 0 || candidates.SelectedIndex >= paths.Count) return;
            Reload(SaveRadar.Confirm(writer, id, paths[candidates.SelectedIndex]).SaveProfileId);
            await History();
        })));
        settings.Controls.AddRange([automatic, new Label { Text = "保留份数", AutoSize = true }, keep]);
        settings.Controls.Add(CreateButton("保存设置", async (_, _) => await Run(async () =>
        {
            if (SelectedId() is not { } selected) return;
            var next = automatic.Checked ? new RadarProfileOptions(selected, (int)keep.Value)
                : options?.ProfileId == selected ? null : options;
            SaveRadar.Write(SaveRadar.OptionsPath(id), next);
            options = next;
            await History();
        })));
        actions.Controls.Add(CreateButton("立即手动快照", async (_, _) => await Run(async () =>
        {
            if (SelectedId() is not { } selected) return;
            await Task.Run(() => service.SnapshotNow(selected));
            await History();
        })));
        actions.Controls.Add(CreateButton("恢复选中快照", async (_, _) => await Run(async () =>
        {
            if (SelectedId() is not { } selected || history.SelectedIndex < 0) return;
            var point = points[history.SelectedIndex];
            if (MessageBox.Show(dialog, $"将先自动备份现有存档（缺失或空目录时跳过），再完整替换为所选快照。确认恢复？\n{point.ArchivePath}\n目标：{registered[profiles.SelectedIndex].ResolvedPath}",
                "确认恢复", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            var result = await Task.Run(() => service.RestoreFromManagedArchive(selected, point.ArchivePath));
            await History();
            MessageBox.Show(dialog, result.PreRestoreBackup.BackupId == "skipped_empty"
                ? "已恢复。原存档缺失或为空，已跳过备份。" : "已恢复，原存档可在「恢复前」记录中找到。", dialog.Text);
        })));
        actions.Controls.Add(CreateButton("打开快照目录", (_, _) =>
        {
            if (history.SelectedIndex >= 0) OpenFolder(Path.GetDirectoryName(points[history.SelectedIndex].ArchivePath)!);
        }));
        Candidates([]);
        Reload(options?.ProfileId);
        profiles.SelectedIndexChanged += async (_, _) => await Run(History);
        dialog.Shown += async (_, _) => await Run(History);
        _ = new ControlPanelTooltips(dialog, (profiles, "存档配置"), (keep, "保留数"));
        return dialog;
    }
}
