using System.Text.Json;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private void OpenThinShellManagerDialog(string? focusGameId = null)
    {
        var changed = false;
        using var dialog = BuildThinShellDialog(focusGameId, () => changed = true);
        dialog.ShowDialog(this);
        if (changed && !IsDisposed) LoadStatus();
    }

    internal Form BuildThinShellDialog(string? focusGameId, Action onChanged)
    {
        var dataRoot = VgcPaths.DataRoot;
        var defaultMode = VgcSettingsStore.ParseLaunchMode(VgcSettingsStore.Load().DefaultLaunchMode);
        var allCandidates = _allRows
            .Where(row => row.ManagedStatus == "已接管" && ThinShellRouting.TryNormalizeVniteId(row.VniteId, out _))
            .Select(row => new ThinShellCandidate(
                row.GameId,
                row.VniteId.Trim().ToLowerInvariant(),
                row.Name,
                ThinShellRouting.ScanRoute(dataRoot, row.VniteId),
                row.ModeOverride,
                defaultMode,
                row.CacheStatus,
                IsRowRunning(row)))
            .OrderBy(item => item.Route == ThinShellRouteKind.V2Thin)
            .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var dialog = new Form
        {
            Text = "薄壳路由管理 (117 KiB v2)",
            Width = 920,
            Height = 600,
            StartPosition = FormStartPosition.CenterParent
        };

        var rootLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(10) };
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rootLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var filterBar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        var filterCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 180 };
        filterCombo.Items.AddRange(["全部已接管 Vnite 游戏", "未迁 v2 游戏", "未迁 MTool 游戏", "已迁 v2 薄壳"]);
        filterCombo.SelectedIndex = 0;
        var searchBox = new TextBox { Width = 220, PlaceholderText = "搜索游戏名或启动模式" };
        var selectAllBtn = new Button { Text = "全选当前", AutoSize = true };
        var clearSelBtn = new Button { Text = "清空选择", AutoSize = true };
        filterBar.Controls.AddRange([new Label { Text = "筛选", AutoSize = true, Padding = new Padding(0, 6, 4, 0) }, filterCombo, searchBox, selectAllBtn, clearSelBtn]);

        var listView = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            CheckBoxes = true,
            FullRowSelect = true,
            GridLines = true
        };
        listView.Columns.Add("游戏名称", 260);
        listView.Columns.Add("当前路由", 110);
        listView.Columns.Add("启动模式", 180);
        listView.Columns.Add("缓存状态", 95);
        listView.Columns.Add("执行结果", 280);

        var estimateLabel = new Label { AutoSize = true, Padding = new Padding(0, 4, 0, 4) };
        var progressBar = new ProgressBar { Dock = DockStyle.Fill, Height = 18, Visible = false };
        var statusLabel = new Label { AutoSize = true, Text = "就绪：所有操作通过 Vnite 插件单条串行处理，保留每款首次回滚快照。" };

        var actionBar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        var migrateBtn = new Button { Text = "批量切 v2 薄壳", AutoSize = true };
        var rollbackBtn = new Button { Text = "批量回滚 Legacy", AutoSize = true };
        var statusBtn = new Button { Text = "查选中状态", AutoSize = true };
        var cancelBtn = new Button { Text = "取消执行", AutoSize = true, Enabled = false };
        var closeBtn = new Button { Text = "关闭", AutoSize = true, DialogResult = DialogResult.OK };
        actionBar.Controls.AddRange([migrateBtn, rollbackBtn, statusBtn, cancelBtn, closeBtn]);

        var resultsByGame = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var routeByGame = allCandidates.ToDictionary(c => c.GameId, c => c.Route, StringComparer.OrdinalIgnoreCase);

        void UpdateEstimate()
        {
            var checkedCount = listView.CheckedItems.Count;
            var toV2Count = listView.CheckedItems.Cast<ListViewItem>()
                .Select(i => (ThinShellCandidate)i.Tag!)
                .Count(c => routeByGame.GetValueOrDefault(c.GameId, c.Route) != ThinShellRouteKind.V2Thin);
            var kib = ThinShellRouting.EstimateSpaceKiB(toV2Count);
            estimateLabel.Text = $"已勾选 {checkedCount} 款（其中待迁 v2：{toV2Count} 款，预计新增薄壳占用约 {kib:N0} KiB = {kib / 1024d:N2} MiB；每款保留首次回滚快照）";
        }

        var selectedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(focusGameId)) selectedIds.Add(focusGameId);

        void PopulateList()
        {
            foreach (ListViewItem previous in listView.Items)
            {
                var id = ((ThinShellCandidate)previous.Tag!).GameId;
                if (previous.Checked) selectedIds.Add(id);
                else selectedIds.Remove(id);
            }
            var currentItems = allCandidates
                .Select(c => c with { Route = routeByGame.GetValueOrDefault(c.GameId, c.Route) })
                .ToList();
            var visible = ThinShellRouting.FilterCandidates(currentItems, filterCombo.SelectedItem?.ToString() ?? "全部已接管 Vnite 游戏", searchBox.Text);
            listView.BeginUpdate();
            listView.Items.Clear();
            foreach (var candidate in visible)
            {
                var item = new ListViewItem(candidate.Name) { Tag = candidate };
                item.SubItems.Add(ThinShellRouting.DescribeRoute(candidate.Route));
                item.SubItems.Add(candidate.LaunchMode);
                item.SubItems.Add(candidate.CacheStatus);
                item.SubItems.Add(resultsByGame.GetValueOrDefault(candidate.GameId, candidate.IsRunning ? "运行中（将自动跳过）" : ""));
                item.Checked = selectedIds.Contains(candidate.GameId);
                listView.Items.Add(item);
            }
            listView.EndUpdate();
            UpdateEstimate();
        }

        filterCombo.SelectedIndexChanged += (_, _) => PopulateList();
        searchBox.TextChanged += (_, _) => PopulateList();
        listView.ItemChecked += (_, _) => UpdateEstimate();
        selectAllBtn.Click += (_, _) =>
        {
            foreach (ListViewItem item in listView.Items) item.Checked = true;
            UpdateEstimate();
        };
        clearSelBtn.Click += (_, _) =>
        {
            selectedIds.Clear();
            foreach (ListViewItem item in listView.Items) item.Checked = false;
            UpdateEstimate();
        };

        CancellationTokenSource? batchCts = null;

        async Task RunBatchAsync(string action, string title)
        {
            var targets = listView.CheckedItems.Cast<ListViewItem>()
                .Select(i => (ThinShellCandidate)i.Tag!)
                .ToList();
            if (targets.Count == 0)
            {
                MessageBox.Show(dialog, "请先勾选至少一款游戏。", title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (action is "migrate" or "rollback")
            {
                var kib = ThinShellRouting.EstimateSpaceKiB(targets.Count);
                var summary = action == "migrate"
                    ? $"即将串行把 {targets.Count} 款游戏切换为 117 KiB 原生薄壳 (v2)，预计占用约 {kib:N0} KiB。\n运行中游戏将自动跳过，且保留每款首次回滚快照。\n\n确认继续？"
                    : $"即将串行把 {targets.Count} 款游戏回滚为 Legacy 共享路由。\n运行中游戏将自动跳过。\n\n确认继续？";
                if (MessageBox.Show(dialog, summary, title, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                {
                    return;
                }
            }

            batchCts = new CancellationTokenSource();
            migrateBtn.Enabled = rollbackBtn.Enabled = statusBtn.Enabled = closeBtn.Enabled = false;
            cancelBtn.Enabled = true;
            progressBar.Visible = true;
            progressBar.Minimum = 0;
            progressBar.Maximum = targets.Count;
            progressBar.Value = 0;

            var succeeded = 0;
            var skipped = 0;
            var failed = 0;
            try
            {
                for (var i = 0; i < targets.Count; i++)
                {
                    if (batchCts.IsCancellationRequested) break;
                    var target = targets[i];
                    statusLabel.Text = $"正在处理 ({i + 1}/{targets.Count})：{target.Name}";
                    if (target.IsRunning || RuntimeGameLock.IsHeld(target.GameId))
                    {
                        skipped++;
                        resultsByGame[target.GameId] = "运行中已跳过";
                        progressBar.Value = i + 1;
                        PopulateList();
                        continue;
                    }

                    var result = await SendPerGameWrapperCommandAsync(
                        target.VniteId,
                        action,
                        action == "migrate" ? "v2" : null,
                        batchCts.Token);
                    if (result.Success)
                    {
                        succeeded++;
                        onChanged();
                        routeByGame[target.GameId] = ThinShellRouting.ScanRoute(dataRoot, target.VniteId);
                        resultsByGame[target.GameId] = action == "status"
                            ? $"路由={result.Route ?? "unknown"}，回滚快照={(result.HasBackup ? "有" : "无")}"
                            : $"成功（{result.Status ?? result.Route ?? "ok"}）";
                    }
                    else
                    {
                        failed++;
                        resultsByGame[target.GameId] = $"失败：{result.Error ?? result.Code ?? "未知错误"}";
                    }

                    progressBar.Value = i + 1;
                    PopulateList();
                }

                statusLabel.Text = batchCts.IsCancellationRequested
                    ? $"已取消：成功 {succeeded}，跳过 {skipped}，失败 {failed}"
                    : $"完成：成功 {succeeded}，跳过 {skipped}，失败 {failed}";
            }
            finally
            {
                batchCts.Dispose();
                batchCts = null;
                migrateBtn.Enabled = rollbackBtn.Enabled = statusBtn.Enabled = closeBtn.Enabled = true;
                cancelBtn.Enabled = false;
                progressBar.Visible = false;
            }
        }

        dialog.FormClosing += (_, e) =>
        {
            if (batchCts is null) return;
            e.Cancel = true;
            batchCts.Cancel();
        };
        migrateBtn.Click += async (_, _) => await RunBatchAsync("migrate", "批量切 v2 薄壳");
        rollbackBtn.Click += async (_, _) => await RunBatchAsync("rollback", "批量回滚 Legacy");
        statusBtn.Click += async (_, _) => await RunBatchAsync("status", "查选中状态");
        cancelBtn.Click += (_, _) =>
        {
            batchCts?.Cancel();
            statusLabel.Text = "正在取消，等待当前条目收尾…";
        };

        rootLayout.Controls.Add(filterBar, 0, 0);
        rootLayout.Controls.Add(listView, 0, 1);
        rootLayout.Controls.Add(estimateLabel, 0, 2);
        rootLayout.Controls.Add(progressBar, 0, 3);
        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, AutoSize = true };
        footer.Controls.Add(statusLabel, 0, 0);
        footer.Controls.Add(actionBar, 0, 1);
        rootLayout.Controls.Add(footer, 0, 4);

        dialog.Controls.Add(rootLayout);
        PopulateList();
        _ = new ControlPanelTooltips(dialog, (filterCombo, "路由筛选"), (searchBox, "路由搜索"), (listView, "路由勾选"));
        return dialog;
    }

    private async Task ExecuteSingleThinShellActionAsync(GameRow? row, string action)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.GameId) || !ThinShellRouting.TryNormalizeVniteId(row.VniteId, out var canonicalVniteId))
        {
            MessageBox.Show(this, "请先选择一款已接管的 Vnite 游戏。", "薄壳路由 (117 KiB v2)", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (action is "migrate" or "rollback" && (IsRowRunning(row) || RuntimeGameLock.IsHeld(row.GameId)))
        {
            MessageBox.Show(this, "该游戏正在运行，请停止后再切换或回滚薄壳路由。", "薄壳路由 (117 KiB v2)", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var actionTitle = action switch
        {
            "migrate" => "切换为 117 KiB v2 薄壳",
            "rollback" => "回滚为 Legacy 共享路由",
            _ => "查询薄壳路由状态"
        };
        if (action is "migrate" or "rollback")
        {
            var prompt = action == "migrate"
                ? $"将「{row.Name}」切换为 117 KiB 原生薄壳 (v2)，预计占用约 117 KiB，保留首次回滚快照。\n\n是否继续？"
                : $"将「{row.Name}」回滚为 Legacy 共享路由。\n\n是否继续？";
            if (MessageBox.Show(this, prompt, actionTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            {
                return;
            }
        }

        UseWaitCursor = true;
        try
        {
            var result = await SendPerGameWrapperCommandAsync(
                canonicalVniteId,
                action,
                action == "migrate" ? "v2" : null,
                CancellationToken.None);
            var message = result.Success
                ? action == "status"
                    ? $"游戏：{row.Name}\n当前路由：{result.Route ?? "unknown"}\n状态：{result.Status ?? "ok"}\n首次回滚快照：{(result.HasBackup ? "存在" : "无")}"
                    : $"操作成功：{row.Name}（{result.Status ?? result.Route ?? "ok"}）"
                : $"操作失败：{result.Error ?? result.Code ?? "未知错误"}";
            MessageBox.Show(this, message, actionTitle, MessageBoxButtons.OK, result.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            if (result.Success && action is "migrate" or "rollback")
            {
                LoadStatus();
            }
        }
        finally
        {
            if (!IsDisposed) UseWaitCursor = false;
        }
    }

    private async Task<ThinShellCommandResult> SendPerGameWrapperCommandAsync(
        string canonicalVniteId,
        string action,
        string? route,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_commandsRoot);
        var requestId = Guid.NewGuid().ToString("N");
        var requestPath = Path.Combine(_commandsRoot, ThinShellRouting.BuildRequestFileName(requestId));
        var resultPath = Path.Combine(_commandsRoot, ThinShellRouting.BuildResultFileName(requestId));
        var payload = ThinShellRouting.BuildRequestPayload(requestId, action, canonicalVniteId, route);
        AtomicFile.WriteAllText(requestPath, payload, overwrite: false);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        try
        {
            while (DateTimeOffset.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (File.Exists(resultPath))
                {
                    try
                    {
                        var text = await File.ReadAllTextAsync(resultPath, cancellationToken);
                        var parsed = ThinShellRouting.ParseResult(text);
                        try { File.Delete(resultPath); } catch (IOException) { }
                        return parsed;
                    }
                    catch (Exception error) when (error is IOException or JsonException)
                    {
                    }
                }

                await Task.Delay(150, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            ThinShellRouting.TryWithdrawRequest(requestPath, payload);
            return new ThinShellCommandResult(false, requestId, "cancelled", null, false, "用户取消等待", "cancelled");
        }

        ThinShellRouting.TryWithdrawRequest(requestPath, payload);
        return new ThinShellCommandResult(false, requestId, "timeout", null, false, "等待 Vnite 插件响应超时（请确认 Vnite 正在运行）", "timeout");
    }

    private void ChangeGlobalLaunchPolicy()
    {
        var current = VgcSettingsStore.Load().DefaultLaunchPolicy ?? "FastLaunch";
        using var dialog = new Form
        {
            Text = "全局默认启动策略",
            Width = 420,
            Height = 200,
            StartPosition = FormStartPosition.CenterParent
        };
        var info = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            Padding = new Padding(12, 10, 12, 6),
            Text = "未单设启动策略的游戏将跟随此全局默认策略（写入 settings.json，不升 Schema）："
        };
        var combo = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(12) };
        combo.Items.AddRange([
            "智能（FastLaunch：默认，有源探测、断网回退）",
            "纯本地离线（OfflineLaunch：已缓存就绪时零 NAS 访问）",
            "严格校验（StrictLaunch：强制探源且至少 Standard 校验）"
        ]);
        combo.SelectedIndex = current switch
        {
            "OfflineLaunch" => 1,
            "StrictLaunch" => 2,
            _ => 0
        };
        var ok = new Button { Text = "保存", DialogResult = DialogResult.OK, Dock = DockStyle.Bottom };
        dialog.Controls.Add(combo);
        dialog.Controls.Add(info);
        dialog.Controls.Add(ok);
        dialog.AcceptButton = ok;
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        var selectedPolicy = combo.SelectedIndex switch
        {
            1 => "OfflineLaunch",
            2 => "StrictLaunch",
            _ => "FastLaunch"
        };
        try
        {
            VgcSettingsStore.UpdateDefaultLaunchPolicy(selectedPolicy);
            MessageBox.Show(this, $"已更新全局默认启动策略为：{TranslateLaunchPolicyName(selectedPolicy)}。", "全局启动策略", MessageBoxButtons.OK, MessageBoxIcon.Information);
            LoadStatus();
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"保存全局启动策略失败：{error.Message}", "全局启动策略", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ChangeSelectedLaunchPolicy() => ChangeLaunchPolicy(GetSelectedRow());

    private void ChangeLaunchPolicy(GameRow? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.GameId) || IsRowRunning(row))
        {
            MessageBox.Show(this, "请先选择已登记且未运行的游戏。", "启动策略", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        using var dialog = new Form
        {
            Text = $"修改启动策略 - {row.Name}",
            Width = 420,
            Height = 190,
            StartPosition = FormStartPosition.CenterParent
        };
        var combo = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(12) };
        combo.Items.AddRange([
            "智能 / 跟随全局默认（FastLaunch）",
            "纯本地离线（OfflineLaunch：零 NAS 访问）",
            "严格校验（StrictLaunch：强探源 + Standard）"
        ]);
        combo.SelectedIndex = row.LaunchPolicy.Contains("纯本地") && !row.LaunchPolicy.Contains("跟随全局")
            ? 1
            : row.LaunchPolicy.Contains("严格") && !row.LaunchPolicy.Contains("跟随全局")
                ? 2
                : 0;
        var ok = new Button { Text = "确定", DialogResult = DialogResult.OK, Dock = DockStyle.Bottom };
        dialog.Controls.Add(combo);
        dialog.Controls.Add(ok);
        dialog.AcceptButton = ok;
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        var policy = combo.SelectedIndex switch
        {
            1 => LaunchPolicy.OfflineLaunch,
            2 => LaunchPolicy.StrictLaunch,
            _ => LaunchPolicy.FastLaunch
        };
        SetGameLaunchPolicy(row, policy);
    }

    private void SetGameLaunchPolicy(GameRow? row, LaunchPolicy policy)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.GameId) || IsRowRunning(row))
        {
            MessageBox.Show(this, "请先选择已登记且未运行的游戏。", "启动策略", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        UpdateManagedGamePartial(
            row.GameId,
            (repository, game) => repository.UpdateLaunchPolicy(game.GameId, policy, DateTimeOffset.UtcNow),
            $"已更新「{row.Name}」的启动策略为：{TranslateLaunchPolicyName(policy.ToString())}。");
    }

    internal static string TranslateLaunchPolicyName(string? policy) => policy?.Trim() switch
    {
        "OfflineLaunch" => "纯本地离线 (OfflineLaunch)",
        "StrictLaunch" => "严格校验 (StrictLaunch)",
        _ => "智能 (FastLaunch)"
    };

    internal static string FormatEffectiveLaunchPolicyBadge(LaunchPolicy gamePolicy, string? globalDefaultPolicy)
    {
        if (gamePolicy == LaunchPolicy.OfflineLaunch) return "纯本地";
        if (gamePolicy == LaunchPolicy.StrictLaunch) return "严格";
        return globalDefaultPolicy?.Trim() switch
        {
            "OfflineLaunch" => "跟随全局(纯本地)",
            "StrictLaunch" => "跟随全局(严格)",
            _ => "智能"
        };
    }
}
