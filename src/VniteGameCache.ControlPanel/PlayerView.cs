using System.Diagnostics;
using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private readonly PlayerCacheQueue _tonight = new();
    private readonly ListBox _cachedGames = new() { Dock = DockStyle.Fill };
    private readonly ListBox _tonightGames = new() { Dock = DockStyle.Fill };
    private readonly TextBox _playerSearchBox = new() { Width = 280, PlaceholderText = "搜索已缓存游戏（名称 / 状态 / 固定 / 策略）" };
    private readonly ComboBox _queuePicker = new() { DropDownStyle = ComboBoxStyle.DropDown, Width = 240,
        AutoCompleteMode = AutoCompleteMode.SuggestAppend, AutoCompleteSource = AutoCompleteSource.ListItems };
    private readonly ProgressBar _ssdSpace = new() { Dock = DockStyle.Fill };
    private readonly ProgressBar _tonightProgress = new() { Dock = DockStyle.Fill, Height = 16, Visible = false };
    private readonly Label _tonightProgressLabel = new() { AutoSize = true, Text = "" };
    private readonly Label _ssdLabel = new() { AutoSize = true };
    private readonly Label _playerStatus = new() { AutoSize = true };
    private readonly List<Button> _playerActions = [];
    private readonly ContextMenuStrip _playerPinMenu = new();
    private readonly ContextMenuStrip _playerPolicyMenu = new();
    private PlayerShellState _shell = new(ConsoleView.Player);
    private NotifyIcon? _tray;
    private Control? _playerView;
    private Control? _expertView;
    private Button? _switchView;
    private Button? _cancelTonight;
    private CancellationTokenSource? _tonightCancellation;
    private Task? _playerWork;

    private void InitializePlayerShell(Control expert, Label title)
    {
        _shell = new PlayerShellState(PlayerShellState.ReadView(_uiConfigPath));
        if (_startupArgs.Any(arg => arg is "--adopt" or "--cleanup")) _shell = new PlayerShellState(ConsoleView.Expert);
        _tonight.Load(PlayerShellState.ReadTonightQueue(_uiPreferencesPath));
        _expertView = expert;
        var outer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        outer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        outer.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var header = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, Padding = new Padding(14, 8, 14, 0) };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _switchView = CreateButton("", (_, _) =>
        {
            _shell.ToggleView();
            ApplyShellView();
            try { _shell.SaveView(_uiConfigPath); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(this, "当前视图已切换，无法保存视图偏好。", "VGC 控制台");
            }
        });
        header.Controls.Add(title, 0, 0);
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.Controls.Add(CreateButton("？使用说明", (_, _) => ShowGuide()), 1, 0);
        header.Controls.Add(_switchView, 2, 0);
        outer.Controls.Add(header, 0, 0);

        var content = new Panel { Dock = DockStyle.Fill };
        _playerView = CreatePlayerView();
        content.Controls.Add(expert);
        content.Controls.Add(_playerView);
        outer.Controls.Add(content, 0, 1);
        Controls.Add(outer);
        RefreshTonightQueue();
        ApplyShellView();

        if (!_useTray) return;
        try
        {
            var menu = new ContextMenuStrip();
            ControlPanelTooltips.BindMenu(menu);
            menu.Items.Add("打开控制台", null, (_, _) => RestoreFromTray());
            menu.Items.Add("完全退出", null, (_, _) =>
            {
                _shell.RequestExit();
                Close();
            });
            _tray = new NotifyIcon { Text = "VGC 控制台", Icon = SystemIcons.Application, ContextMenuStrip = menu, Visible = true };
            _tray.DoubleClick += (_, _) => RestoreFromTray();
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _tray?.Dispose();
            _tray = null;
        }

        Resize += (_, _) =>
        {
            if (_tray is not null && WindowState == FormWindowState.Minimized && !_shell.ExitRequested) Hide();
        };
        FormClosing += (_, e) =>
        {
            PersistTonightQueueSafe();
            if (_shell.CloseAction(e.CloseReason == CloseReason.UserClosing, _tray is { Visible: true }) == ConsoleCloseAction.HideToTray)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            _tonightCancellation?.Cancel();
            if (e.CloseReason == CloseReason.UserClosing && _playerWork is { IsCompleted: false })
            {
                _shell.RequestExit();
                e.Cancel = true;
                RestoreFromTray();
                Text = "VGC 控制台 · 正在收尾";
                _playerStatus.Text = "正在等待当前操作收尾…";
            }
        };
        FormClosed += (_, _) =>
        {
            if (_tray is null) return;
            _tray.Visible = false;
            _tray.ContextMenuStrip?.Dispose();
            _tray.Dispose();
        };
    }

    private void ApplyShellView()
    {
        var player = _shell.View == ConsoleView.Player;
        _playerView!.Visible = player;
        _expertView!.Visible = !player;
        (player ? _playerView : _expertView).BringToFront();
        _switchView!.Text = player ? "切换到专家视图" : "切换到玩家视图";
        if (player) RefreshPlayerRows();
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
        if (_shell.View == ConsoleView.Player) RefreshSsdSpace();
    }

    private Control CreatePlayerView()
    {
        var player = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 6, Padding = new Padding(14) };
        player.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        player.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        player.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        player.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        player.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        player.RowStyles.Add(new RowStyle(SizeType.Absolute, 164));
        player.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        player.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var spaceHeader = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        spaceHeader.Controls.Add(_ssdLabel);
        spaceHeader.Controls.Add(PlayerButton("一键释放空间", (_, _) =>
        {
            if (_playerWork is not { IsCompleted: false }) _playerWork = ReleasePlayerSpaceAsync();
        }));
        player.Controls.Add(spaceHeader, 0, 0);
        player.SetColumnSpan(spaceHeader, 2);
        player.Controls.Add(_ssdSpace, 0, 1);
        player.SetColumnSpan(_ssdSpace, 2);

        var searchHeader = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(0, 6, 0, 4) };
        _playerSearchBox.TextChanged += (_, _) => RefreshPlayerCachedList();
        searchHeader.Controls.Add(new Label { Text = "本地即时搜索", AutoSize = true, Padding = new Padding(0, 5, 4, 0) });
        searchHeader.Controls.Add(_playerSearchBox);
        player.Controls.Add(searchHeader, 0, 2);
        player.SetColumnSpan(searchHeader, 2);

        BindPreview();
        player.Controls.Add(_preview, 0, 3);
        player.SetColumnSpan(_preview, 2);

        var cachedActions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        GameRow? Selected() => (_cachedGames.SelectedItem as CachedPlayerGame)?.Row;
        cachedActions.Controls.Add(PlayerButton("开始游戏", (_, _) => LaunchGameForRow(Selected())));
        cachedActions.Controls.Add(PlayerButton("停止游戏", (_, _) => StopCurrentSession(Selected())));
        cachedActions.Controls.Add(PlayerButton("固定保留 ▾", (sender, _) =>
        {
            if (sender is Control control) ShowPlayerPinMenu(control, Selected());
        }));
        cachedActions.Controls.Add(PlayerButton("启动策略 ▾", (sender, _) =>
        {
            if (sender is Control control) ShowPlayerPolicyMenu(control, Selected());
        }));
        cachedActions.Controls.Add(PlayerButton("存档雷达与时间线", (_, _) => OpenSaveRadar(Selected())));
        cachedActions.Controls.Add(PlayerButton("薄壳切换", (_, _) => OpenThinShellManagerDialog(Selected()?.GameId)));
        cachedActions.Controls.Add(PlayerButton("发送到 ZScripter", (_, _) => SendToZScripter(Selected())));
        cachedActions.Controls.Add(PlayerButton("接回存档", (_, _) => ImportZScripter(Selected(), undo: false)));
        cachedActions.Controls.Add(PlayerButton("撤销接回", (_, _) => ImportZScripter(Selected(), undo: true)));
        cachedActions.Controls.Add(PlayerButton("启动模式", (_, _) => ChangeLaunchMode(Selected())));
        cachedActions.Controls.Add(PlayerButton("添加目录", (_, _) => AddStandaloneDirectory()));
        cachedActions.Controls.Add(PlayerButton("添加压缩包", async (_, _) => await RequestArchiveImportAsync(true)));

        var queueFooter = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 3 };
        queueFooter.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        queueFooter.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        queueFooter.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var queueActions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        queueActions.Controls.Add(_queuePicker);
        queueActions.Controls.Add(PlayerButton("加入今晚玩", (_, _) =>
        {
            var item = _queuePicker.SelectedItem as PlayerQueueItem;
            if (item is not null && _tonight.Add(item))
            {
                PersistTonightQueueSafe();
                RefreshTonightQueue();
            }
        }));
        queueActions.Controls.Add(PlayerButton("移除", (_, _) =>
        {
            if (_tonightGames.SelectedItem is PlayerQueueItem item)
            {
                _tonight.Remove(item);
                PersistTonightQueueSafe();
                RefreshTonightQueue();
            }
        }));
        queueActions.Controls.Add(PlayerButton("开始预缓存", (_, _) =>
        {
            if (_tonight.Items.Count > 0 && _playerWork is not { IsCompleted: false })
                _playerWork = RunTonightAsync();
        }));
        _cancelTonight = CreateButton("取消预缓存", (_, _) =>
        {
            _tonightCancellation?.Cancel();
            _playerStatus.Text = "正在取消，等待 Agent 清理…";
        });
        _cancelTonight.Enabled = false;
        queueActions.Controls.Add(_cancelTonight);
        queueFooter.Controls.Add(_tonightProgressLabel, 0, 0);
        queueFooter.Controls.Add(_tonightProgress, 0, 1);
        queueFooter.Controls.Add(queueActions, 0, 2);

        player.Controls.Add(PlayerList("已缓存与独立游戏", _cachedGames, cachedActions), 0, 4);
        player.Controls.Add(PlayerList("今晚玩", _tonightGames, queueFooter), 1, 4);
        player.Controls.Add(_playerStatus, 0, 5);
        player.SetColumnSpan(_playerStatus, 2);
        return player;
    }

    private void ShowPlayerPinMenu(Control anchor, GameRow? row)
    {
        BuildPlayerPinMenu(row);
        _playerPinMenu.Show(anchor, new Point(0, anchor.Height));
    }

    internal void BuildPlayerPinMenu(GameRow? row)
    {
        _playerPinMenu.Items.Clear();
        if (row is null || string.IsNullOrWhiteSpace(row.GameId))
        {
            _playerPinMenu.Items.Add(new ToolStripMenuItem("请先选择一款游戏") { Enabled = false });
            return;
        }

        _playerPinMenu.Items.Add("永久固定（免自动清理）", null, (_, _) => ApplyPinRetention(row, permanent: true, days: null));
        _playerPinMenu.Items.Add("临时保留 7 天", null, (_, _) => ApplyPinRetention(row, permanent: false, days: 7));
        _playerPinMenu.Items.Add("临时保留 30 天", null, (_, _) => ApplyPinRetention(row, permanent: false, days: 30));
        _playerPinMenu.Items.Add(new ToolStripSeparator());
        _playerPinMenu.Items.Add("取消固定", null, (_, _) => ApplyPinRetention(row, permanent: false, days: 0));
    }

    private void ApplyPinRetention(GameRow row, bool permanent, int? days)
    {
        try
        {
            var factory = new SqliteConnectionFactory(new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath()));
            new MigrationRunner(factory).Initialize();
            var repository = new GameRepository(factory);
            var now = DateTimeOffset.UtcNow;
            if (permanent)
            {
                PinRetentionStore.SetPermanent(repository, row.GameId, now);
                _playerStatus.Text = $"已将「{row.Name}」设为永久固定。";
            }
            else if (days is > 0)
            {
                var expires = PinRetentionStore.SetTemporary(repository, row.GameId, TimeSpan.FromDays(days.Value), now);
                _playerStatus.Text = $"已将「{row.Name}」保留至 {expires.ToLocalTime():MM-dd}（{days} 天）。";
            }
            else
            {
                PinRetentionStore.Unpin(repository, row.GameId, now);
                _playerStatus.Text = $"已取消「{row.Name}」的固定保留。";
            }

            LoadStatus();
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"更新固定保留状态失败：{error.Message}", "固定保留", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ShowPlayerPolicyMenu(Control anchor, GameRow? row)
    {
        BuildPlayerPolicyMenu(row);
        _playerPolicyMenu.Show(anchor, new Point(0, anchor.Height));
    }

    internal void BuildPlayerPolicyMenu(GameRow? row)
    {
        _playerPolicyMenu.Items.Clear();
        if (row is not null && !string.IsNullOrWhiteSpace(row.GameId))
        {
            _playerPolicyMenu.Items.Add("纯本地离线（OfflineLaunch · 零 NAS 访问）", null, (_, _) => SetGameLaunchPolicy(row, LaunchPolicy.OfflineLaunch));
            _playerPolicyMenu.Items.Add("智能 / 跟随全局（FastLaunch）", null, (_, _) => SetGameLaunchPolicy(row, LaunchPolicy.FastLaunch));
            _playerPolicyMenu.Items.Add("严格校验（StrictLaunch）", null, (_, _) => SetGameLaunchPolicy(row, LaunchPolicy.StrictLaunch));
            _playerPolicyMenu.Items.Add(new ToolStripSeparator());
        }

        _playerPolicyMenu.Items.Add("设置全局默认启动策略…", null, (_, _) => ChangeGlobalLaunchPolicy());
    }

    private Button PlayerButton(string label, EventHandler handler)
    {
        var button = CreateButton(label, handler);
        _playerActions.Add(button);
        return button;
    }

    private static Control PlayerList(string title, ListBox list, Control actions)
    {
        var box = new GroupBox { Text = title, Dock = DockStyle.Fill };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(6) };
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(list, 0, 0);
        layout.Controls.Add(actions, 0, 1);
        box.Controls.Add(layout);
        return box;
    }

    private sealed record CachedPlayerGame(GameRow Row)
    {
        public override string ToString()
        {
            var badges = new List<string>();
            if (!string.IsNullOrWhiteSpace(Row.PinStatus)) badges.Add($"[{Row.PinStatus}]");
            if (!string.IsNullOrWhiteSpace(Row.LaunchPolicy) && Row.LaunchPolicy != "智能") badges.Add($"[{Row.LaunchPolicy}]");
            var badgeText = badges.Count == 0 ? "" : " " + string.Join(" ", badges);
            return $"{Row.Name} · {Row.CacheStatus} · {Row.CacheMb:N0} MB{badgeText}";
        }
    }

    private void RefreshPlayerRows()
    {
        if (_playerView is null || _shell.View != ConsoleView.Player) return;
        RefreshPlayerCachedList();

        var choice = (_queuePicker.SelectedItem as PlayerQueueItem)?.Id;
        var choices = _allRows.Where(row => (row.ManagedStatus is "已接管" or "独立") && !string.IsNullOrWhiteSpace(row.GameId))
            .Select(row => new PlayerQueueItem(row.GameId, row.Name)).OrderBy(item => item.Name).ToArray();
        _queuePicker.Items.Clear();
        _queuePicker.Items.AddRange(choices);
        _queuePicker.SelectedIndex = Array.FindIndex(choices, item => item.Id == choice);
        RefreshSsdSpace();
    }

    private void RefreshPlayerCachedList()
    {
        if (_playerView is null) return;
        var selected = (_cachedGames.SelectedItem as CachedPlayerGame)?.Row.GameId;
        var cachedRows = _allRows
            .Where(row => row.ManagedStatus == "独立" || row.CacheStatus is "已缓存" or "缓存就绪" or "运行中")
            .ToArray();
        var filteredIds = PlayerShellState.FilterCachedGames(
                cachedRows.Select(row => new PlayerCachedDisplayItem(row.GameId, row.Name, row.CacheStatus, row.PinStatus, row.LaunchPolicy)),
                _playerSearchBox.Text)
            .Select(item => item.GameId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var visible = cachedRows.Where(row => filteredIds.Contains(row.GameId)).ToArray();

        _cachedGames.Items.Clear();
        foreach (var row in visible) _cachedGames.Items.Add(new CachedPlayerGame(row));
        var index = Array.FindIndex(visible, row => row.GameId == selected);
        if (visible.Length > 0) _cachedGames.SelectedIndex = Math.Max(0, index);
        else ShowPreview(null);
    }

    private void RefreshSsdSpace()
    {
        try
        {
            var root = VgcSettingsStore.Load().DefaultCacheRoot ??
                _allRows.FirstOrDefault(row => Path.IsPathFullyQualified(row.CacheRoot))?.CacheRoot;
            if (!string.IsNullOrWhiteSpace(root) && Path.GetPathRoot(root) is { Length: > 0 } driveRoot)
            {
                var drive = new DriveInfo(driveRoot);
                if (drive.DriveType == DriveType.Fixed && drive.IsReady && drive.TotalSize > 0)
                {
                    var used = drive.TotalSize - drive.AvailableFreeSpace;
                    _ssdSpace.Value = (int)Math.Clamp(100d * used / drive.TotalSize, 0, 100);
                    _ssdLabel.Text = $"{drive.Name} 剩余 {drive.AvailableFreeSpace / 1073741824d:N1} GiB / {drive.TotalSize / 1073741824d:N1} GiB";
                    return;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        _ssdSpace.Value = 0;
        _ssdLabel.Text = "缓存盘空间暂不可读取";
    }

    private void RefreshTonightQueue()
    {
        _tonightGames.Items.Clear();
        foreach (var item in _tonight.Items) _tonightGames.Items.Add(item);
        if (_tonightGames.Items.Count > 0) _tonightGames.SelectedIndex = 0;
    }

    private void PersistTonightQueueSafe()
    {
        try
        {
            PlayerShellState.SaveTonightQueue(_uiPreferencesPath, _tonight.Items);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void SetPlayerBusy(bool busy, bool cancellable = false)
    {
        foreach (var button in _playerActions) button.Enabled = !busy;
        _cancelTonight!.Enabled = cancellable;
    }

    private async Task RunTonightAsync()
    {
        using var cancellation = new CancellationTokenSource();
        _tonightCancellation = cancellation;
        SetPlayerBusy(true, cancellable: true);
        _tonightProgress.Visible = true;
        _tonightProgress.Minimum = 0;
        _tonightProgress.Maximum = Math.Max(1, _tonight.Items.Count);
        _tonightProgress.Value = 0;
        try
        {
            var summary = await _tonight.RunWithOutcomesAsync(
                async (item, index, total, token) =>
                {
                    RefreshTonightQueue();
                    _tonightProgress.Maximum = Math.Max(1, total);
                    _tonightProgress.Value = Math.Clamp(index - 1, 0, _tonightProgress.Maximum);
                    _tonightProgressLabel.Text = $"正在预缓存 ({index}/{total})：{item.Name}";
                    _playerStatus.Text = $"正在准备 ({index}/{total})：{item.Name}";
                    var result = await GameSessions.PrepareGameAsync(item.Id, token);
                    if (result.ExitCode == 0)
                    {
                        _tonightProgress.Value = Math.Clamp(index, 0, _tonightProgress.Maximum);
                        return new PlayerQueueItemOutcome(Succeeded: true);
                    }
                    if (result.ExitCode == 50 || token.IsCancellationRequested)
                    {
                        return new PlayerQueueItemOutcome(Succeeded: false, Cancelled: true);
                    }

                    _playerStatus.Text = $"已跳过失败项：{item.Name} · {result.Detail}";
                    _tonightProgress.Value = Math.Clamp(index, 0, _tonightProgress.Maximum);
                    return new PlayerQueueItemOutcome(Succeeded: false, Cancelled: false, Reason: result.Detail);
                },
                cancellation.Token,
                onItemSettled: () =>
                {
                    PersistTonightQueueSafe();
                    RefreshTonightQueue();
                });

            if (summary.Cancelled)
            {
                _playerStatus.Text = $"已取消：已完成 {summary.SucceededCount}，失败 {summary.FailedCount}，未完成项仍在队列中。";
            }
            else if (summary.FailedCount > 0)
            {
                _playerStatus.Text = $"预缓存结束：成功 {summary.SucceededCount}，失败 {summary.FailedCount}（失败项已留在队列并标明原因）。";
            }
            else
            {
                _playerStatus.Text = "今晚玩的游戏已全部准备好。";
            }
        }
        catch (Exception error) { _playerStatus.Text = $"预缓存暂不可用：{error.Message}"; }
        finally
        {
            _tonightCancellation = null;
            _tonightProgress.Visible = false;
            _tonightProgressLabel.Text = "";
            PersistTonightQueueSafe();
            RefreshTonightQueue();
            if (!IsDisposed) LoadStatus();
            FinishPlayerWork();
        }
    }

    private async Task ReleasePlayerSpaceAsync()
    {
        SetPlayerBusy(true);
        try
        {
            var settings = VgcSettingsStore.LoadRequired();
            var options = ReadCleanupOptions(settings);
            if (!await ShowLruPreviewAsync(options, allowApply: true) || _shell.ExitRequested) return;
            _playerStatus.Text = "正在释放缓存空间…";
            var result = await Task.Run(() =>
            {
                var factory = new SqliteConnectionFactory(new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath()));
                var management = new CacheManagementService(factory, CreateCacheService(factory), settings.ProtectConfigFiles);
                return management.ApplyLruCleanup(options with { AutoApply = true });
            });
            _playerStatus.Text = result.Status == "not_needed" ? "当前无需释放空间。" :
                $"已处理 {result.Deleted.Count} 个游戏，实际释放 {result.ActualFreeSpaceIncreaseBytes / 1048576d:N0} MiB" +
                (result.SkippedOrFailed.Count > 0 ? $"，跳过或失败 {result.SkippedOrFailed.Count} 项。" : "。");
            LoadStatus();
        }
        catch (Exception error) { _playerStatus.Text = $"释放空间失败：{error.Message}"; }
        finally { FinishPlayerWork(); }
    }

    private void FinishPlayerWork()
    {
        if (IsDisposed) return;
        SetPlayerBusy(false);
        if (_shell.ExitRequested) BeginInvoke(new Action(Close));
    }
}
