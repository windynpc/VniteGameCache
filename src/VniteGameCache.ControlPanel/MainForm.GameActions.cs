using System.Diagnostics;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private void HandleGridKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Control && e.KeyCode == Keys.A)
        {
            _gamesGrid.SelectAll();
            e.Handled = true;
            return;
        }
        if (e.Control && e.KeyCode == Keys.F)
        {
            _searchBox.Focus();
            e.Handled = true;
            return;
        }
        if (e.KeyCode == Keys.F5)
        {
            LoadStatus();
            e.Handled = true;
            return;
        }
        if (e.KeyCode == Keys.Delete)
        {
            ShowDeleteActionPicker();
            e.Handled = true;
        }
    }

    private void ShowDeleteActionPicker()
    {
        if (GetSelectedRow() is not { } row)
        {
            MessageBox.Show(this, "请先选择一个游戏。", "删除/清理", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var choice = MessageBox.Show(
            this,
            $"你按下了 Delete。\n\n当前游戏：{row.Name}\n\n" +
            "是：清除本地缓存（不删 VGC 记录）\n" +
            "否：解除 VGC 接管并删除记录（不删缓存、存档、Vnite 条目或源游戏；有 Save Profile 时会阻止）\n" +
            "取消：不操作\n\n" +
            "注意：永久忽略是单独操作，不等于删除记录。",
            "选择删除动作",
            MessageBoxButtons.YesNoCancel,
            MessageBoxIcon.Warning);
        if (choice == DialogResult.Yes) ClearSelectedCache();
        else if (choice == DialogResult.No) RequestClearTakeoverProperties(readopt: false, deletePluginRecord: true, dryRun: false);
    }

    private void HandleGridCellDoubleClick(DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0 || e.ColumnIndex < 0) return;
        if (_gamesGrid.Rows[e.RowIndex].DataBoundItem is not GameRow row) return;
        var propertyName = _gamesGrid.Columns[e.ColumnIndex].DataPropertyName;
        switch (propertyName)
        {
            case nameof(GameRow.CacheStatus):
            case nameof(GameRow.CacheRoot):
                if (Directory.Exists(row.CacheRoot)) OpenFolder(row.CacheRoot);
                else PrepareCacheForRow(row);
                break;
            case nameof(GameRow.SourceRoot):
                if (Directory.Exists(row.SourceRoot)) OpenFolder(row.SourceRoot);
                else ChooseSourceRoot(row);
                break;
            case nameof(GameRow.ExecutablePath):
            case nameof(GameRow.CandidatePrograms):
                OpenExecutableManager(row);
                break;
            case nameof(GameRow.ShortcutPath):
                if (File.Exists(row.ShortcutPath)) OpenFileLocation(row.ShortcutPath);
                else RequestAdoptRepair();
                break;
            case nameof(GameRow.GameId):
            case nameof(GameRow.VniteId):
                Clipboard.SetText(propertyName == nameof(GameRow.VniteId) ? row.VniteId : row.GameId);
                MessageBox.Show(this, "已复制 ID。", "VGC 控制台", MessageBoxButtons.OK, MessageBoxIcon.Information);
                break;
            case nameof(GameRow.LaunchStatus):
                OpenLatestLaunchDetail();
                break;
            default:
                ShowManualRepairGuide(row);
                break;
        }
    }

    private void ManualRepairSelectedGame()
    {
        if (GetSelectedRow() is { } row)
        {
            ShowManualRepairGuide(row);
            return;
        }

        MessageBox.Show(this, "请先选择一个游戏。", "手动修复", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void DiagnoseSelectedGame()
    {
        if (GetSelectedRow() is { } row)
        {
            MessageBox.Show(this, _detailsText.Text, $"诊断 - {row.Name}", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        OpenHealthCheckReport();
    }

    private async void ExportSelectedCopyDiagnostics()
    {
        if (GetSelectedRow() is not { } row || string.IsNullOrWhiteSpace(row.GameId))
        {
            MessageBox.Show(this, "请先选择一个有数据库记录的游戏。", "导出复制诊断", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        using var dialog = new SaveFileDialog
        {
            Filter = "ZIP 文件 (*.zip)|*.zip",
            FileName = $"vgc-cache-{row.GameId}-{DateTime.UtcNow:yyyyMMddHHmmss}.zip"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            var outputPath = dialog.FileName;
            var snapshot = new CopyDiagnosticSnapshot(row.Name, row.GameId, row.VniteId, row.SourceRoot,
                row.CacheRoot, row.ExecutablePath, row.CacheStatus, row.LaunchStatus, row.Issue);
            await Task.Run(() => CopyDiagnosticArchive.Export(outputPath, _logRoot, snapshot));
            MessageBox.Show(this, $"已导出：{outputPath}\n\n压缩包包含本机路径和原始日志，分享前请检查隐私信息。", "导出复制诊断", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"导出失败：{error.Message}", "导出复制诊断", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void PreviewSelectedLaunch()
    {
        if (GetSelectedRow() is not { } row || string.IsNullOrWhiteSpace(row.GameId))
        {
            MessageBox.Show(this, "请先选择一个有数据库记录的游戏。", "启动前预检", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        try
        {
            var factory = new SqliteConnectionFactory(new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath()));
            var game = new GameRepository(factory).GetById(row.GameId);
            var result = game is null ? "数据库中找不到该游戏，无法预检。" : LaunchPreflight.Describe(game, VgcSettingsStore.LoadRequired());
            MessageBox.Show(this, result, $"启动前预检 - {row.Name}", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"预检失败：{error.Message}", "启动前预检", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void OpenOnboardingWizard()
    {
        var diagnostics = ReadAdoptDiagnostics();
        var rows = _allRows
            .Where(row => row.ManagedStatus != "已接管" || row.AdoptStatus == "待接管")
            .Take(500)
            .ToList();
        var lines = new List<string>
        {
            "待接管向导",
            "",
            "用途：集中处理自动扫描到但尚未写入 Wrapper 启动链路的游戏。",
            "安全边界：不改标题、封面、标签；只通过现有接管请求让 Vnite 插件写启动字段。",
            "",
            $"诊断状态：{diagnostics?.Status ?? "无诊断文件"}",
            $"候选：{diagnostics?.CandidateCount ?? 0}；已接管：{diagnostics?.AdoptedCount ?? 0}；剩余：{diagnostics?.RemainingCount ?? 0}",
            "",
            "当前列表预览："
        };
        lines.AddRange(rows.Select(row => $"- {row.Name} | {row.Issue} | {row.SourceRoot} | {row.CandidatePrograms}"));
        lines.Add("");
        lines.Add("是否现在写入接管请求？");
        var confirm = MessageBox.Show(this, string.Join(Environment.NewLine, lines.Take(80)), "待接管向导", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes) return;

        WriteAdoptRequest(rows.Select(row => row.GameId).Where(id => !string.IsNullOrWhiteSpace(id)).ToList(), Math.Max(rows.Count, 100));
        RecordOperation("onboarding_wizard_request", null, rows, "已从待接管向导写入请求", []);
        MessageBox.Show(this, "已写入接管请求。", "待接管向导", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void OpenSkippedProblemCenter()
    {
        var diagnostics = ReadAdoptDiagnostics();
        Directory.CreateDirectory(_diagnosticsRoot);
        var path = Path.Combine(_diagnosticsRoot, $"skipped-problem-center-{DateTimeOffset.Now:yyyyMMddHHmmss}.txt");
        var lines = new List<string>
        {
            "跳过问题中心",
            "",
            "处理方式：",
            "- 目录无候选：双击“游戏根目录”确认目录，再双击“启动程序/候选启动程序”手动选择。",
            "- 候选多个：优先选择翻译 exe 或与工具一同启动 bat。",
            "- 根目录不存在：先在 Vnite 属性里修正根目录，再回控制台一键修复接管。",
            ""
        };
        if (diagnostics?.Skipped.Count > 0)
        {
            lines.AddRange(diagnostics.Skipped
                .GroupBy(item => TranslateSkipReason(item.Reason, item.Candidates.Count))
                .SelectMany(group => new[] { $"## {group.Key}" }.Concat(group.Take(200).Select(item => $"- {item.Name} | {item.SourceRoot} | {string.Join("; ", item.Candidates.Take(8))}"))));
        }
        else
        {
            lines.Add("无跳过诊断记录。");
        }

        File.WriteAllLines(path, lines);
        Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
    }

    private void PrepareSelectedGameCache()
    {
        if (GetSelectedRow() is { } row)
        {
            PrepareCacheForRow(row);
            return;
        }

        MessageBox.Show(this, "请先选择一个游戏。", "立即缓存", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void LaunchSelectedGame()
    {
        LaunchGameForRow(GetSelectedRow());
    }

    private void LaunchGameForRow(GameRow? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.GameId))
        {
            MessageBox.Show(this, "请先选择一个已接管游戏。", "启动", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var wrapperPath = Path.Combine(AppContext.BaseDirectory, "VniteGameCache.Wrapper.exe");
        if (!File.Exists(wrapperPath))
        {
            MessageBox.Show(this, $"找不到 Wrapper：{wrapperPath}", "启动", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        string launchArguments;
        try
        {
            launchArguments = LaunchArgumentCodec.Build(row.GameId);
            var databaseOptions = new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath());
            var factory = new SqliteConnectionFactory(databaseOptions);
            new MigrationRunner(factory).Initialize();
            _ = WrapperGameResolver.Resolve(new GameRepository(factory), LaunchArgumentCodec.Parse(launchArguments).GameId);
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"启动参数或数据库记录不可解析：\n\n{error.Message}", "启动", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        var confirm = MessageBox.Show(
            this,
            $"将通过 Wrapper 启动此游戏，并进入缓存链路。\n\n游戏：{row.Name}\nGame ID：{row.GameId}\n\n是否继续？",
            "启动游戏",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes) return;

        Process.Start(new ProcessStartInfo
        {
            FileName = wrapperPath,
            Arguments = launchArguments,
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }
}
