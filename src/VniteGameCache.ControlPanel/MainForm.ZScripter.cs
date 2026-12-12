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
            var body = new CheckBox { Text = "包含游戏本体（取消后仅导出存档）", Checked = true, AutoSize = true };
            var translation = new CheckBox { Text = "包含已确认译文与补丁", AutoSize = true };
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
            layout.Controls.AddRange([summary, body, saves, translation, compression, destination, outboxPath, choose, export]);

            ZScripterExportOptions Options() => new(body.Checked,
                saves.SelectedIndex > 0 ? initial.SaveDirectories[saves.SelectedIndex - 1] : null,
                body.Checked && translation.Checked, compression.SelectedIndex == 1);
            void ShowPreview(ZScripterExportPreview preview)
            {
                summary.Text = $"{row.Name}\n{preview.Engine} · {(preview.Ready ? "完整性检查通过" : "完整性检查未通过")}\n" +
                    $"预计输入 {preview.InputBytes / 1048576d:N1} MiB · {preview.FileCount} 个文件\n" +
                    string.Join("\n", preview.Issues.Take(8));
                export.Enabled = preview.Ready;
            }

            int request = 0;
            async void RefreshPreview(object? _, EventArgs args)
            {
                translation.Enabled = body.Checked;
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
                    MessageBox.Show(dialog, result.ZipPath + (result.ExportId is { } id
                        ? $"\n存档导出编号 {id}" : ""), "导出完成");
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

    private string? _handoffFolder;

    private string? PickHandoffFolder(string description, bool remember)
    {
        using var picker = new FolderBrowserDialog { Description = description, UseDescriptionForTitle = true,
            SelectedPath = remember ? _handoffFolder ?? Path.Combine(ZScripterHandoff.DefaultRoot, "Exchange") : "" };
        if (picker.ShowDialog(this) != DialogResult.OK) return null;
        if (remember) _handoffFolder = picker.SelectedPath;
        return picker.SelectedPath;
    }
}
