using System.Text.Json;
using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;
using VniteGameCache.Indexing;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private void OpenSelectedSourceRoot()
    {
        if (GetSelectedRow() is not { } row || string.IsNullOrWhiteSpace(row.SourceRoot))
        {
            MessageBox.Show(this, "请先选择一个游戏。", "VGC 控制台", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (string.IsNullOrWhiteSpace(row.ArchivePath)) OpenFolder(row.SourceRoot);
        else OpenFileLocation(row.ArchivePath);
    }

    private GameRow? GetSelectedRow()
    {
        if (_gamesGrid.CurrentRow?.DataBoundItem is GameRow current) return current;
        return _gamesGrid.SelectedRows
            .Cast<DataGridViewRow>()
            .Select(row => row.DataBoundItem)
            .OfType<GameRow>()
            .FirstOrDefault();
    }

    private List<GameRow> GetSelectedRows()
    {
        var selected = _gamesGrid.SelectedRows
            .Cast<DataGridViewRow>()
            .Select(row => row.DataBoundItem)
            .OfType<GameRow>()
            .ToList();
        if (selected.Count == 0 && _gamesGrid.CurrentRow?.DataBoundItem is GameRow current)
        {
            selected.Add(current);
        }

        return selected
            .GroupBy(row => row.GameId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
    }

    private void UpdateBatchBar()
    {
        var selected = GetSelectedRows();
        _batchBar.Visible = selected.Count > 1;
        _selectionStatus.Text = selected.Count > 1
            ? $"已选择 {selected.Count:N0} 个游戏"
            : "";
    }

    private void UpdateDetailsPanel()
    {
        if (GetSelectedRow() is not { } row)
        {
            _detailsText.Text = "选择一个游戏查看详情。";
            return;
        }

        var recommended = BuildRecommendedActions(row, _sourcesProbed);
        _detailsText.Text =
            $"游戏名称：{row.Name}\r\n" +
            $"管理状态：{row.ManagedStatus}\r\n" +
            $"接管状态：{row.AdoptStatus}\r\n" +
            $"管理意图：{TranslateManagementIntent(row.ManagementIntent)}\r\n" +
            $"缓存状态：{row.CacheStatus}\r\n" +
            (string.IsNullOrWhiteSpace(row.ArchivePath) ? "" : DescribeArchiveSourceSummary(row, _sourcesProbed) + "\r\n") +
            (string.IsNullOrWhiteSpace(row.ArchivePath) ? "" : $"压缩包准备耗时：{DescribeArchivePreparation(row.CacheRoot)}\r\n") +
            $"启动模式：{row.LaunchMode}\r\n" +
            $"启动策略：{row.LaunchPolicy}\r\n" +
            $"启动状态：{row.LaunchStatus}\r\n" +
            $"最近启动证据：{row.LaunchEvidence}\r\n" +
            DescribeLaunchHistory(row.GameId) +
            DescribeEngineFingerprint(row.GameId) +
            DescribeSaveRadar(row.VniteId, row.GameId) +
            $"运行锁：{DescribeRuntimeLock(row.GameId)}\r\n" +
            "说明：运行锁和最近日志只是线索，不能单独证明游戏进程已退出。\r\n" +
            $"问题：{(string.IsNullOrWhiteSpace(row.Issue) ? "无" : row.Issue)}\r\n" +
            $"最近游玩：{row.LastPlayed}\r\n" +
            DescribeGameSpaceUsage(row, _sourcesProbed) + "\r\n" +
            "\r\n身份\r\n" +
            $"Game ID：{row.GameId}\r\n" +
            $"Vnite ID：{row.VniteId}\r\n" +
            "\r\n路径\r\n" +
            $"游戏源：{(string.IsNullOrWhiteSpace(row.ArchivePath) ? "目录" : "压缩包")}\r\n" +
            $"游戏根目录：{row.SourceRoot}\r\n" +
            (string.IsNullOrWhiteSpace(row.ArchivePath) ? "" : $"压缩包：{row.ArchivePath}\r\n") +
            $"缓存目录：{row.CacheRoot}\r\n" +
            $"启动程序：{row.ExecutablePath}\r\n" +
            $"启动快捷方式：{row.ShortcutPath}\r\n" +
            $"候选启动程序：{row.CandidatePrograms}\r\n" +
            $"可翻译状态：{row.TranslationStatus}\r\n" +
            $"状态扫描时间：{(_translationScanTimes.TryGetValue(row.GameId, out var scannedUtc) ? scannedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "未完成")}\r\n" +
            "提示：游戏目录变化后，此结果可能过期；右键可仅重新扫描这个游戏。\r\n" +
            "\r\nMTool\r\n" +
            BuildMToolDetail(row, _sourcesProbed) +
            "\r\n\r\n建议操作\r\n" +
            string.Join("\r\n", recommended.Select(item => $"- {item}"));
    }

    private async Task MeasureSelectedGameSizeAsync()
    {
        if (_sizeScanCancellation is not null)
        {
            _sizeScanCancellation.Cancel();
            return;
        }
        if (GetSelectedRow() is not { } row || string.IsNullOrWhiteSpace(row.GameId))
        {
            MessageBox.Show(this, "请先选择一个 VGC 游戏。", "核算实际占用", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var cancellation = new CancellationTokenSource();
        _sizeScanCancellation = cancellation;
        _detailsText.AppendText("\r\n正在核算选中游戏的缓存与隔离目录；再次点击“核算实际占用”可取消。\r\n");
        try
        {
            var factory = new SqliteConnectionFactory(new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath()));
            var quarantinePaths = ActiveQuarantineForGame(factory, row.GameId)
                .Select(entry => entry.QuarantinePath).ToArray();
            var result = await Task.Run(() =>
            {
                var cache = DirectorySizeProbe.Measure(row.CacheRoot, cancellation.Token);
                long quarantineBytes = 0;
                long quarantineFiles = 0;
                foreach (var path in quarantinePaths)
                {
                    var item = DirectorySizeProbe.Measure(path, cancellation.Token);
                    quarantineBytes = checked(quarantineBytes + item.Bytes);
                    quarantineFiles = checked(quarantineFiles + item.Files);
                }
                return (Cache: cache, QuarantineBytes: quarantineBytes, QuarantineFiles: quarantineFiles);
            }, cancellation.Token);
            if (IsDisposed) return;
            MessageBox.Show(this,
                $"游戏：{row.Name}\n\n缓存目录：{row.CacheRoot}\n实际文件大小：{result.Cache.Bytes / 1024d / 1024d:N1} MB（{result.Cache.Files:N0} 个文件）\n数据库记录：{row.CacheMb:N0} MB\n\n活动隔离缓存：{result.QuarantineBytes / 1024d / 1024d:N1} MB（{result.QuarantineFiles:N0} 个文件，{quarantinePaths.Length} 份）\n\n只统计普通文件，不进入目录链接；未修改游戏或数据库。",
                "实际占用核算", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (OperationCanceledException)
        {
            if (!IsDisposed) MessageBox.Show(this, "已取消核算；未修改任何文件。", "核算实际占用", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception error)
        {
            if (!IsDisposed) MessageBox.Show(this, $"核算未完成，不能将部分结果当作实际占用：{error.Message}", "核算实际占用", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _sizeScanCancellation = null;
            cancellation.Dispose();
        }
    }

    internal static string RadarId(string vniteId, string gameId) => !string.IsNullOrWhiteSpace(gameId) ? gameId : vniteId;

    private static string DescribeSaveRadar(string vniteId, string gameId)
    {
        try
        {
            var result = SaveRadar.ReadCompatible<RadarResult>(SaveRadar.ResultPath, RadarId(vniteId, gameId), vniteId);
            return result is null ? "" :
                $"存档雷达：{result.Candidates.Count} 个候选{(result.Diagnostic is null ? "" : $" · {result.Diagnostic}")}\r\n";
        }
        catch (Exception) { return ""; }
    }

    private void OpenSaveRadar()
    {
        if (GetSelectedRow() is not { } row) return;
        try
        {
            var id = RadarId(row.VniteId, row.GameId);
            var result = SaveRadar.ReadCompatible<RadarResult>(SaveRadar.ResultPath, id, row.VniteId);
            using var dialog = new Form { Text = "存档雷达", Width = 850, Height = 300, StartPosition = FormStartPosition.CenterParent };
            using var list = new ListBox { Dock = DockStyle.Fill, HorizontalScrollbar = true };
            var candidates = result?.Candidates ?? [];
            foreach (var candidate in candidates)
                list.Items.Add($"{candidate.ModifiedUtc.ToLocalTime():g} · {candidate.Reason} · {candidate.Path}");
            if (list.Items.Count > 0) list.SelectedIndex = 0;
            var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true };
            var automatic = new CheckBox { Text = "启用此 Profile 的退出后本地快照", AutoSize = true };
            var keep = new NumericUpDown { Minimum = 1, Maximum = 10, Value = 3, Width = 45 };
            var confirm = CreateButton("确认为 Save Profile", (_, _) =>
            {
                if (list.SelectedIndex < 0) return;
                try
                {
                    var factory = new SqliteConnectionFactory(new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath()));
                    var profile = SaveRadar.Confirm(factory, row.GameId, candidates[list.SelectedIndex].Path);
                    if (automatic.Checked)
                        SaveRadar.Write(SaveRadar.OptionsPath(id), new RadarProfileOptions(profile.SaveProfileId, (int)keep.Value));
                    dialog.Close();
                }
                catch (Exception error) { MessageBox.Show(dialog, $"存档候选暂无法登记：{error.Message}", "存档雷达"); }
            });
            actions.Controls.Add(confirm);
            actions.Controls.Add(automatic);
            actions.Controls.Add(new Label { Text = "保留份数", AutoSize = true });
            actions.Controls.Add(keep);
            actions.Controls.Add(CreateButton("停用自动快照", (_, _) =>
            {
                try { SaveRadar.Write<RadarProfileOptions?>(SaveRadar.OptionsPath(id), null); dialog.Close(); }
                catch (Exception error) { MessageBox.Show(dialog, error.Message, "存档雷达"); }
            }));
            dialog.Controls.Add(list);
            dialog.Controls.Add(actions);
            dialog.ShowDialog(this);
            UpdateDetailsPanel();
        }
        catch (Exception error) { MessageBox.Show(this, $"存档雷达暂不可用：{error.Message}", "存档雷达"); }
    }

    private static string DescribeEngineFingerprint(string gameId)
    {
        try
        {
            var factory = new SqliteConnectionFactory(new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath(),
                BusyTimeoutMilliseconds: 100, ReadOnly: true));
            var fingerprint = EngineFingerprint.FromIndex(factory, gameId);
            var candidates = string.Join("、", fingerprint.Candidates.Select(candidate => candidate.Engine));
            return $"引擎指纹（仅供参考）：{fingerprint.PrimaryEngine}" +
                (candidates.Length == 0 ? "（暂无有效索引证据）\r\n" : $"（候选：{candidates}）\r\n");
        }
        catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or PersistenceException)
        {
            return "引擎指纹暂不可读取。\r\n";
        }
    }

    private static string DescribeLaunchHistory(string gameId)
    {
        try
        {
            var factory = new SqliteConnectionFactory(new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath(),
                BusyTimeoutMilliseconds: 100, ReadOnly: true));
            var history = new LaunchHistoryRepository(factory);
            var lastSuccess = history.LastSuccess(gameId);
            var latest = new GameSessions(factory).GetLaunchReceipt(gameId);
            var entry = lastSuccess is { } success ? $"{success.Recipe.RelativePath}（{success.Mode}）" : "暂无记录";
            return $"上次成功入口：{entry}\r\n最近一行短回执：{latest?.Line ?? "暂无记录"}\r\n" +
                (latest?.Diagnostic is { } diagnostic ? $"启动诊断：{diagnostic}\r\n" : "");
        }
        catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or PersistenceException or JsonException)
        {
            return "启动历史暂不可读取。\r\n";
        }
    }

    private static string DescribeRuntimeLock(string gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId)) return "无 Game ID";
        try
        {
            return RuntimeGameLock.IsHeld(gameId) ? "存在" : "未发现";
        }
        catch
        {
            return "无法读取";
        }
    }

    private static string TranslateManagementIntent(ManagementIntent intent) => intent switch
    {
        ManagementIntent.Managed => "正常管理",
        ManagementIntent.Unmanaged => "未接管",
        ManagementIntent.Ignored => "已忽略",
        ManagementIntent.Suspended => "已暂停",
        _ => intent.ToString()
    };

    private static List<string> BuildRecommendedActions(GameRow row, bool allowSourceProbe = true)
    {
        var actions = new List<string>();
        if (row.Issue == "游戏压缩包不存在或不可访问")
        {
            actions.Add($"原压缩包不可访问：{row.SourceRoot}。请先检查磁盘连接并恢复原路径；若包已移动，确认现有缓存和存档后解除接管，再从新路径导入。");
            actions.Add("已有缓存可能仍能启动，但清除缓存后无法从原路径重新准备游戏。");
            return actions;
        }
        if (row.ManagedStatus != "已接管") actions.Add("点击“自动修复”接管；若候选不明确，右键“手动修复”。");
        if (string.IsNullOrWhiteSpace(row.ExecutablePath) && !string.IsNullOrWhiteSpace(row.CandidatePrograms)) actions.Add("双击“问题”或右键“手动修复”，人工选择启动程序。");
        if (!string.IsNullOrWhiteSpace(row.Issue)) actions.Add("先处理“问题”列，再启动。");
        if (row.CacheStatus is "" or "未缓存") actions.Add("点击“立即缓存”，确认缓存链路。");
        if (!string.IsNullOrWhiteSpace(row.CacheRoot)) actions.Add("右键可打开缓存目录或清除缓存。");
        if (DetectMToolArtifact(row.CacheRoot, allowSourceProbe ? ContentSourceRoot(row) : "")?.Kind == "bat" && row.LaunchMode != "MTool") actions.Add("检测到可解析的 MTool 模板；可右键“修改启动模式”设为 MTool 启动优先。");
        if (actions.Count == 0) actions.Add("状态正常，可从 Vnite 或控制台启动。");
        return actions;
    }

    private static string BuildCompactRowTooltip(GameRow row) =>
        $"Game ID: {row.GameId}\nVnite ID: {row.VniteId}\nSource: {row.SourceRoot}\nCache: {row.CacheRoot}\nExe: {row.ExecutablePath}\n可翻译状态: {row.TranslationStatus}";
}
