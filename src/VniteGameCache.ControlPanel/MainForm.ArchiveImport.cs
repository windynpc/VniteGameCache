using System.Text.Json;
using VniteGameCache.Contracts;
using VniteGameCache.LibraryImport;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private void OpenSelectedCacheRoot()
    {
        if (GetSelectedRow() is not { } row || string.IsNullOrWhiteSpace(row.CacheRoot))
        {
            MessageBox.Show(this, "请先选择一个游戏。", "VGC 控制台", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        OpenFolder(row.CacheRoot);
    }

    private async Task RequestArchiveImportAsync(bool standalone = false)
    {
        if (!standalone && HasPendingCommand("archive-import"))
        {
            MessageBox.Show(this, "上一次压缩包导入仍在等待或处理中，请查看“导入结果”。", "导入压缩包", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        using var picker = new OpenFileDialog
        {
            Title = "选择游戏压缩包",
            Filter = "游戏压缩包|*.zip;*.7z;*.rar|所有文件|*.*",
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) != DialogResult.OK) return;

        VgcSettings settings;
        try
        {
            settings = VgcSettingsStore.LoadRequired();
            if (standalone) settings = settings with { DefaultCacheRoot = PickCacheBase() };
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "读取缓存设置失败"); return; }
        if (string.IsNullOrWhiteSpace(settings.DefaultCacheRoot))
        {
            if (standalone) return;
            MessageBox.Show(this, "请先设置默认 SSD 缓存根目录。", "导入压缩包", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var sevenZip = Environment.GetEnvironmentVariable("VGC_7ZIP_PATH") ?? @"C:\Program Files\7-Zip\7z.exe";
        ArchivePreviewResult preview;
        try { preview = await ArchivePreview.ReadAsync(picker.FileName, sevenZip); }
        catch (Exception error)
        {
            MessageBox.Show(this, $"读取压缩包失败：{error.Message}", "导入压缩包", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (!preview.Supported || preview.ExecutableCandidates.Count == 0)
        {
            MessageBox.Show(this, $"暂不能导入：{string.Join("；", preview.Warnings)}", "导入压缩包", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var importFactory = new SqliteConnectionFactory(new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath()));
        var existingArchive = new ArchiveSourceRepository(importFactory).List()
            .FirstOrDefault(item => item.ArchivePath.Equals(picker.FileName, StringComparison.OrdinalIgnoreCase));
        var existingGame = existingArchive is null ? null : new GameRepository(importFactory).GetById(existingArchive.GameId);

        using var form = new Form
        {
            Text = "确认压缩包游戏",
            Width = 660,
            Height = 310,
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false
        };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, Padding = new Padding(12) };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var oldSummary = existingArchive is null ? "" :
            $"\n原记录：{existingArchive.FileCount} 个文件，约 {existingArchive.ExpandedBytes / 1024d / 1024d / 1024d:N2} GB；主程序 {existingArchive.ExecutableRelativePath}";
        layout.Controls.Add(new Label { Text = $"{picker.FileName}\n当前：{preview.FileCount} 个文件，解压约 {preview.ExpandedBytes / 1024d / 1024d / 1024d:N2} GB{oldSummary}", AutoSize = true }, 0, 0);
        var name = new TextBox { Dock = DockStyle.Top, Text = existingGame?.DisplayName ?? Path.GetFileNameWithoutExtension(picker.FileName), ReadOnly = existingGame is not null };
        layout.Controls.Add(new Label { Text = "游戏名称（压缩包名仅作建议，请核对 Vnite 中要显示的名称）", AutoSize = true }, 0, 1);
        layout.Controls.Add(name, 0, 2);
        var executable = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
        executable.Items.AddRange(preview.ExecutableCandidates.Cast<object>().ToArray());
        executable.SelectedIndex = -1;
        layout.Controls.Add(new Label { Text = "请手动选择游戏主程序（核对完整包内路径）", AutoSize = true }, 0, 3);
        layout.Controls.Add(executable, 0, 4);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Top, FlowDirection = FlowDirection.RightToLeft };
        buttons.Controls.Add(new Button { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true });
        var confirm = new Button { Text = "确认导入", DialogResult = DialogResult.OK, AutoSize = true, Enabled = false };
        executable.SelectedIndexChanged += (_, _) => confirm.Enabled = executable.SelectedIndex >= 0;
        buttons.Controls.Add(confirm);
        layout.Controls.Add(buttons, 0, 5);
        form.Controls.Add(layout);
        if (form.ShowDialog(this) != DialogResult.OK) return;
        if (string.IsNullOrWhiteSpace(name.Text))
        {
            MessageBox.Show(this, "游戏名称不能为空。", "导入压缩包", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (existingArchive is not null && existingGame is not null)
        {
            var archiveInfo = new FileInfo(picker.FileName);
            var changed = existingArchive.ArchiveSizeBytes != archiveInfo.Length ||
                existingArchive.ArchiveLastWriteUtc.UtcDateTime != archiveInfo.LastWriteTimeUtc ||
                existingArchive.FileCount != preview.FileCount || existingArchive.ExpandedBytes != preview.ExpandedBytes ||
                !existingArchive.ExecutableRelativePath.Equals(executable.SelectedItem!.ToString(), StringComparison.OrdinalIgnoreCase);
            if (changed && Directory.Exists(existingGame.CacheRoot) && Directory.EnumerateFileSystemEntries(existingGame.CacheRoot).Any())
            {
                MessageBox.Show(this, "源压缩包或主程序已变化，但旧缓存非空。请先备份存档，再对这一款游戏执行安全清理/隔离，确认后重新导入。旧缓存不会自动覆盖。",
                    "压缩包更新需处理旧缓存", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }
        var existingNames = new GameRepository(importFactory).List();
        if (existingGame is null && existingNames.Any(game => game.DisplayName.Equals(name.Text.Trim(), StringComparison.OrdinalIgnoreCase)) &&
            MessageBox.Show(this, "已有同名游戏。请确认这不是重复导入或错误关联。仍要继续吗？", "核对游戏名称",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

        Directory.CreateDirectory(_commandsRoot);
        if (standalone)
        {
            if (existingGame is not null) { MessageBox.Show(this, "此压缩包已登记，请直接启动已有条目。"); return; }
            await ImportStandaloneArchiveAsync(picker.FileName, executable.SelectedItem!.ToString()!, name.Text.Trim(), settings.DefaultCacheRoot);
            return;
        }
        var requestPath = Path.Combine(_commandsRoot, "archive-import-request.json");
        if (!standalone && HasPendingCommand("archive-import"))
        {
            MessageBox.Show(this, "已有一个压缩包导入请求正在等待 Vnite 插件处理。", "导入压缩包", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var requestId = Guid.NewGuid().ToString("N");
        var requestedUtc = DateTimeOffset.UtcNow.ToString("O");
        WriteAllTextAtomic(Path.Combine(_commandsRoot, "archive-import-result.json"),
            JsonSerializer.Serialize(new { status = "pending", request_id = requestId, requested_utc = requestedUtc }));
        WriteAllTextAtomic(requestPath, JsonSerializer.Serialize(new
        {
            request_id = requestId,
            archive_path = picker.FileName,
            executable_relative_path = executable.SelectedItem!.ToString(),
            display_name = name.Text.Trim(),
            cache_root = settings.DefaultCacheRoot,
            requested_utc = requestedUtc
        }));
        _archiveImportPending = true;
        MessageBox.Show(this, "已提交单游戏导入请求。处理完成后列表会自动刷新；可点“导入结果”查看进度。", "导入压缩包", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private bool HasPendingCommand(string name)
    {
        if (File.Exists(Path.Combine(_commandsRoot, $"{name}-request.json"))) return true;
        var resultPath = Path.Combine(_commandsRoot, $"{name}-result.json");
        if (!File.Exists(resultPath)) return false;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(resultPath));
            if (GetString(document.RootElement, "status") != "pending") return false;
            var writtenUtc = File.GetLastWriteTimeUtc(resultPath);
            return DateTime.UtcNow - writtenUtc < TimeSpan.FromMinutes(15);
        }
        catch (Exception error) when (error is IOException or JsonException)
        {
            return true;
        }
    }

    private bool IsArchiveImportPending() => ReadArchiveImportStatus() == "pending";

    private bool IsArchiveImportComplete() => ReadArchiveImportStatus() is { } status && status != "pending";

    private string? ReadArchiveImportStatus()
    {
        var resultPath = Path.Combine(_commandsRoot, "archive-import-result.json");
        if (!File.Exists(resultPath)) return null;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(resultPath));
            var status = GetString(document.RootElement, "status") ?? "complete";
            if (status == "pending" && !HasPendingCommand("archive-import")) return "timeout";
            return status;
        }
        catch (Exception error) when (error is IOException or JsonException)
        {
            return null;
        }
    }

    private void ShowArchiveImportResult()
    {
        var resultPath = Path.Combine(_commandsRoot, "archive-import-result.json");
        if (!File.Exists(resultPath))
        {
            MessageBox.Show(this, "暂无结果；如果刚提交请求，请稍后再查看。", "压缩包导入结果", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(resultPath));
            var root = document.RootElement;
            if (ReadArchiveImportStatus() == "timeout")
            {
                MessageBox.Show(this, "上次导入没有收到完成回执，请检查 Vnite 是否运行及插件日志；不要把超时当作导入成功。", "压缩包导入结果", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (GetString(root, "status") == "pending")
            {
                MessageBox.Show(this, "请求正在等待 Vnite 插件处理。", "压缩包导入结果", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var exitCode = GetInt(root, "exit_code");
            var error = GetString(root, "error") ??
                (root.TryGetProperty("result", out var agentResult) ? GetString(agentResult, "error") : null) ??
                GetString(root, "stderr") ?? "";
            var applied = root.TryGetProperty("vnite_result", out var vnite) ? GetInt(vnite, "applied_count") : 0;
            var text = string.IsNullOrWhiteSpace(error) && exitCode == 0 && applied > 0
                ? $"已写入 VGC 和 Vnite 游戏库：{applied} 个。请在 Vnite 中查看并启动。"
                : $"导入尚未完成。Agent 返回码：{exitCode}；Vnite 写入数：{applied}。\n{error}";
            MessageBox.Show(this, text, "压缩包导入结果", MessageBoxButtons.OK,
                applied > 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            if (applied > 0) LoadStatus();
        }
        catch (Exception error) when (error is IOException or JsonException)
        {
            MessageBox.Show(this, $"读取结果失败：{error.Message}", "压缩包导入结果", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ShowArchiveDiscoveryResult()
    {
        var resultPath = Path.Combine(_commandsRoot, "archive-discovery-result.json");
        if (!File.Exists(resultPath))
        {
            MessageBox.Show(this, "尚无自动发现结果。请在 Vnite 插件设置中开启自动发现，并设置 NAS 游戏库根目录。", "压缩包自动发现", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(resultPath));
            var root = document.RootElement;
            var lines = new List<string> { $"扫描目录：{GetString(root, "root")}", $"时间：{GetString(root, "timestamp_utc")}" };
            if (root.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in results.EnumerateArray().Take(20))
                {
                    var status = GetString(item, "status") switch
                    {
                        "imported" => "已自动导入",
                        "needs_confirmation" => "需手动确认主程序",
                        "source_changed_needs_review" => "源包已变化，需单游戏复核",
                        _ => "处理失败"
                    };
                    lines.Add($"{status}：{GetString(item, "archive_path")}");
                }
            }
            MessageBox.Show(this, string.Join(Environment.NewLine, lines), "压缩包自动发现", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception error) when (error is IOException or JsonException)
        {
            MessageBox.Show(this, $"读取自动发现结果失败：{error.Message}", "压缩包自动发现", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
