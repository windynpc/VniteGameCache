using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private static ZScripterHandoff MobileHandoff() => new(
        new SqliteConnectionFactory(new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath(), ReadOnly: true)),
        ZScripterHandoff.DefaultRoot);

    private void SendSelectedToZScripter() => SendToZScripter(GetSelectedRow());

    private async void SendToZScripter(GameRow? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.GameId)) return;
        try
        {
            var service = MobileHandoff();
            var initial = await Task.Run(() => service.PreviewExport(row.GameId, new()));
            using var dialog = new Form
            {
                Text = "发送到 ZScripter", AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false, MinimizeBox = false
            };
            var layout = new FlowLayoutPanel
            {
                AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(14)
            };
            dialog.Controls.Add(layout);

            var summary = new Label { AutoSize = true, MaximumSize = new Size(540, 0) };
            var assets = new ListBox { Width = 535, Height = 80, HorizontalScrollbar = true };
            var body = new CheckBox { Text = "包含游戏本体（取消后仅导出存档）", Checked = true, AutoSize = true };
            var translation = new CheckBox { Text = "包含已确认译文与补丁", AutoSize = true };
            var (bake, dictionaries) = BakeControls(initial);
            var saves = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 535 };
            saves.Items.Add("不包含存档");
            foreach (var directory in initial.SaveDirectories) saves.Items.Add("包含已确认当前存档 · " + directory);
            saves.SelectedIndex = 0;
            var compression = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 535 };
            compression.Items.AddRange(["兼容优先 · Store ZIP", "节省传输 · Deflate ZIP（待移动端兼容复测）"]);
            compression.SelectedIndex = 0;
            var destination = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 535 };
            destination.Items.AddRange(["交接目录的 Outbox/", "本机自选目录"]);
            destination.SelectedIndex = 0;
            var outboxPath = new Label { AutoSize = true, MaximumSize = new Size(535, 0) };
            string ExchangeRoot() => _handoffFolder ?? Path.Combine(ZScripterHandoff.DefaultRoot, "Exchange");
            void ShowDestination() => outboxPath.Text = destination.SelectedIndex == 0 ? Path.Combine(ExchangeRoot(), "Outbox") : "导出时选择本机目录";
            var choose = new Button { Text = "更改交接目录", AutoSize = true };
            choose.Click += (_, _) => { PickHandoffFolder("选择交接根目录", remember: true); ShowDestination(); };
            destination.SelectedIndexChanged += (_, _) => ShowDestination();
            ShowDestination();
            var export = new Button { Text = "导出 ZIP", AutoSize = true };
            layout.Controls.AddRange([summary, assets, body, saves, translation, bake, dictionaries,
                compression, destination, outboxPath, choose, export]);

            ZScripterExportOptions Options() => new(body.Checked,
                saves.SelectedIndex > 0 ? initial.SaveDirectories[saves.SelectedIndex - 1] : null,
                body.Checked && translation.Checked, compression.SelectedIndex == 1,
                BakeMToolTranslationPath: body.Checked && bake.Checked ? dictionaries.SelectedItem as string : null);
            void ShowPreview(ZScripterExportPreview preview)
            {
                assets.Items.Clear();
                foreach (var item in preview.Translations)
                {
                    var unit = item.RelativePath == "game/tl/" ? "个文件" : "条词条";
                    var detail = item.Diagnostic ?? $"{item.Entries} {unit}";
                    assets.Items.Add($"{item.RelativePath} · {detail}");
                }
                assets.Visible = assets.Items.Count > 0;
                summary.Text = $"{row.Name}\n{preview.Engine} · {(preview.Ready ? "完整性检查通过" : "完整性检查未通过")}\n" +
                    $"预计输入 {preview.InputBytes / 1048576d:N1} MiB · {preview.FileCount} 个文件\n" +
                    $"本地补丁 {preview.LocalPatchCount} 项{(preview.UnverifiedBaseline ? "（部分基线无法核验）" : "")}\n" +
                    (bake.Checked && body.Checked ? $"\n预计替换 {preview.Replacements} 处，影响 {preview.AffectedFiles} 个文件" : "") +
                    "\n" + string.Join("\n", preview.Issues.Take(8));
                export.Enabled = preview.Ready;
            }

            int request = 0;
            async void RefreshPreview(object? _, EventArgs args)
            {
                translation.Enabled = body.Checked;
                bake.Enabled = body.Checked && dictionaries.Items.Count > 0;
                dictionaries.Enabled = bake.Enabled && bake.Checked;
                var ticket = ++request;
                var options = Options();
                export.Enabled = false;
                try
                {
                    var preview = await Task.Run(() => service.PreviewExport(row.GameId, options));
                    if (!dialog.IsDisposed && ticket == request) ShowPreview(preview);
                }
                catch (Exception error)
                {
                    if (!dialog.IsDisposed && ticket == request) summary.Text = error.Message;
                }
            }

            bake.CheckedChanged += RefreshPreview;
            dictionaries.SelectedIndexChanged += RefreshPreview;
            body.CheckedChanged += RefreshPreview;
            saves.SelectedIndexChanged += RefreshPreview;
            translation.CheckedChanged += RefreshPreview;
            export.Click += async (_, _) =>
            {
                var outbox = destination.SelectedIndex == 0;
                var directory = outbox ? ExchangeRoot() : PickHandoffFolder("选择本机 ZIP 输出目录", remember: false);
                if (directory is null) return;
                var options = Options();
                if (options.SaveDirectory is { } save && MessageBox.Show(dialog,
                    $"确认将当前存档目录 {save} 的内容加入 ZIP？", "确认存档", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
                layout.Enabled = false;
                dialog.ControlBox = false;
                try
                {
                    var result = await Task.Run(() => service.Export(row.GameId, options, directory, outbox));
                    MessageBox.Show(dialog, result.ZipPath +
                        (options.BakeMToolTranslationPath == null ? "" : $"\n仅修改 ZIP，替换 {result.Replacements} 处，影响 {result.AffectedFiles} 个文件。") +
                        (result.ExportId is { } id
                        ? $"\n存档导出编号 {id}\n回传完整存档 ZIP 时请使用 {ZScripterHandoff.ReturnFileName(id)}，放入交接目录的 Inbox/。" : ""), "导出完成");
                    dialog.Close();
                }
                catch (Exception error) { MessageBox.Show(dialog, error.Message, "导出失败"); }
                finally
                {
                    if (!dialog.IsDisposed) { layout.Enabled = true; dialog.ControlBox = true; }
                }
            };
            ShowPreview(initial);
            dialog.ShowDialog(this);
        }
        catch (Exception error) { MessageBox.Show(this, error.Message, "ZScripter 导出"); }
    }

    private void ImportSelectedZScripter() => ImportZScripter(GetSelectedRow(), undo: false);
    private void UndoSelectedZScripter() => ImportZScripter(GetSelectedRow(), undo: true);

    private async void ImportZScripter(GameRow? row, bool undo)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.GameId)) return;
        try
        {
            var root = PickHandoffFolder("选择 ZScripter 交接根目录", remember: true);
            if (root is null) return;

            var subdirectory = undo ? "Imported" : "Inbox";
            using var picker = new OpenFileDialog
            {
                Title = undo ? "选择已接回的存档 ZIP" : "选择 Inbox 中的回传 ZIP",
                InitialDirectory = Path.Combine(root, subdirectory), Filter = "回传存档 ZIP|vgc-*-return.zip"
            };
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            var filename = Path.GetFileName(picker.FileName);
            const string suffix = "-return.zip";
            if (!filename.StartsWith("vgc-", StringComparison.Ordinal) || !filename.EndsWith(suffix, StringComparison.Ordinal) ||
                !string.Equals(Path.GetDirectoryName(picker.FileName), picker.InitialDirectory, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"请在 {subdirectory}/ 选择名为 vgc-导出编号-return.zip 的回传包。");
            var id = filename[4..^suffix.Length];
            var service = MobileHandoff();
            if (undo)
            {
                if (MessageBox.Show(this, $"恢复「{row.Name}」接回前的存档快照？\n当前存档已有后续改动时会停止。",
                    "撤销存档接回", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                var undone = await Task.Run(() => service.UndoReturn(row.GameId, root, id));
                MessageBox.Show(this, $"已恢复接回前的存档。\n{undone.Path}", "撤销存档接回");
                return;
            }

            var preview = await Task.Run(() => service.PreviewReturn(row.GameId, root, id));
            var message = preview.Status switch
            {
                ZScripterReturnStatus.MissingBaseline => "找不到此游戏和导出编号对应的本机基线。导入已暂停。",
                ZScripterReturnStatus.VersionMismatch => "当前游戏版本与导出基线不匹配。导入已暂停。",
                ZScripterReturnStatus.Identical => "PC 与手机存档一致，已跳过。",
                ZScripterReturnStatus.PcAhead => "PC 有新进度，手机仍为导出时版本。已保留 PC 进度。",
                ZScripterReturnStatus.MobileAhead => "PC 仍为导出时版本。确认后先备份 PC 存档，再接回移动端进度。",
                ZScripterReturnStatus.Conflict => "两端分别有不同更新。确认后将两份副本保存到 Conflicts/。",
                ZScripterReturnStatus.RecoveryRequired => "检测到上次存档切换中断，确认后核对并恢复。",
                ZScripterReturnStatus.Imported => "PC 已接回存档，可核对并完成回传包归档。",
                _ => "这个编号的导入已撤销。"
            };
            if (preview.Confirmation is null || preview.Status is ZScripterReturnStatus.Identical or ZScripterReturnStatus.PcAhead)
            {
                MessageBox.Show(this, message, "移动端存档");
                return;
            }

            var changes = preview.SaveDirectory is { } scope
                ? $"\n\n存档目录 {scope}\nPC {preview.PcFiles} 个，手机 {preview.MobileFiles} 个\n新增 {preview.Added}，替换 {preview.Replaced}，移除 {preview.Removed}" +
                  "\n请确认这是从本次导出安装的游戏中回传的一整份存档。"
                : "";
            if (MessageBox.Show(this, $"{row.Name}\n{message}{changes}", "确认移动端存档",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

            var result = await Task.Run(() => service.ApplyReturn(row.GameId, root, id, preview.Confirmation));
            var receipt = result.Status switch
            {
                "imported" => "已接回并归档原包。",
                "conflict_saved" => "两端副本已保存，PC 活动存档保留。",
                "undone" => "接回已撤销。",
                _ => "中断处理已完成，请重新预览。"
            };
            MessageBox.Show(this, $"{receipt}\n{result.Path}", "移动端存档");
        }
        catch (Exception error) { MessageBox.Show(this, error.Message, "移动端存档"); }
    }

    internal static (CheckBox Bake, ComboBox Dictionaries) BakeControls(ZScripterExportPreview preview)
    {
        var dictionaries = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 535, Enabled = false };
        foreach (var item in preview.Translations.Where(t => t.CanBake)) dictionaries.Items.Add(item.RelativePath);
        if (dictionaries.Items.Count > 0) dictionaries.SelectedIndex = 0;
        var bake = new CheckBox
        {
            Text = "注入 MTool 词典（实验性 · 仅写入导出 ZIP，不改 PC 缓存与 NAS 原件）",
            Checked = false, Enabled = dictionaries.Items.Count > 0, AutoSize = true
        };
        return (bake, dictionaries);
    }

    private string? _handoffFolder;

    private string? PickHandoffFolder(string description, bool remember)
    {
        using var picker = new FolderBrowserDialog { Description = description, UseDescriptionForTitle = true,
            SelectedPath = remember ? _handoffFolder ?? Path.Combine(ZScripterHandoff.DefaultRoot, "Exchange") : "" };
        if (picker.ShowDialog(this) != DialogResult.OK) return null;
        if (remember)
        {
            try { PlayerShellState.SaveHandoffFolder(_uiPreferencesPath, picker.SelectedPath); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                MessageBox.Show(this, $"本次可继续使用所选目录，偏好保存失败。{error.Message}", "交接目录");
            }
            _handoffFolder = picker.SelectedPath;
        }
        return picker.SelectedPath;
    }
}
