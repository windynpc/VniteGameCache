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
    private readonly ComboBox _queuePicker = new() { DropDownStyle = ComboBoxStyle.DropDown, Width = 280,
        AutoCompleteMode = AutoCompleteMode.SuggestAppend, AutoCompleteSource = AutoCompleteSource.ListItems };
    private readonly ProgressBar _ssdSpace = new() { Dock = DockStyle.Fill };
    private readonly Label _ssdLabel = new() { AutoSize = true };
    private readonly Label _playerStatus = new() { AutoSize = true };
    private readonly List<Button> _playerActions = [];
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
        _expertView = expert;
        var outer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        outer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        outer.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var header = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, Padding = new Padding(14, 8, 14, 0) };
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
        header.Controls.Add(_switchView, 1, 0);
        outer.Controls.Add(header, 0, 0);

        var content = new Panel { Dock = DockStyle.Fill };
        _playerView = CreatePlayerView();
        content.Controls.Add(expert);
        content.Controls.Add(_playerView);
        outer.Controls.Add(content, 0, 1);
        Controls.Add(outer);
        ApplyShellView();

        try
        {
            var menu = new ContextMenuStrip();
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
        var player = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 4, Padding = new Padding(14) };
        player.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        player.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        player.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        player.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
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

        var cachedActions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        cachedActions.Controls.Add(PlayerButton("启动", (_, _) => LaunchGameForRow((_cachedGames.SelectedItem as CachedPlayerGame)?.Row)));
        var queueActions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        queueActions.Controls.Add(_queuePicker);
        queueActions.Controls.Add(PlayerButton("加入今晚玩", (_, _) =>
        {
            var item = _queuePicker.SelectedItem as PlayerQueueItem;
            if (item is not null && _tonight.Add(item)) RefreshTonightQueue();
        }));
        queueActions.Controls.Add(PlayerButton("移除", (_, _) =>
        {
            if (_tonightGames.SelectedItem is PlayerQueueItem item) { _tonight.Remove(item); RefreshTonightQueue(); }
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
        player.Controls.Add(PlayerList("已缓存游戏", _cachedGames, cachedActions), 0, 2);
        player.Controls.Add(PlayerList("今晚玩", _tonightGames, queueActions), 1, 2);
        player.Controls.Add(_playerStatus, 0, 3);
        player.SetColumnSpan(_playerStatus, 2);
        return player;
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
        public override string ToString() => $"{Row.Name} · {Row.CacheStatus} · {Row.CacheMb:N0} MB";
    }

    private void RefreshPlayerRows()
    {
        if (_playerView is null || _shell.View != ConsoleView.Player) return;
        var selected = (_cachedGames.SelectedItem as CachedPlayerGame)?.Row.GameId;
        var cached = _allRows.Where(row => row.CacheStatus is "已缓存" or "缓存就绪" or "运行中").ToArray();
        _cachedGames.Items.Clear();
        foreach (var row in cached) _cachedGames.Items.Add(new CachedPlayerGame(row));
        var index = Array.FindIndex(cached, row => row.GameId == selected);
        if (cached.Length > 0) _cachedGames.SelectedIndex = Math.Max(0, index);

        var choice = (_queuePicker.SelectedItem as PlayerQueueItem)?.Id;
        var choices = _allRows.Where(row => row.ManagedStatus == "已接管" && !string.IsNullOrWhiteSpace(row.GameId))
            .Select(row => new PlayerQueueItem(row.GameId, row.Name)).OrderBy(item => item.Name).ToArray();
        _queuePicker.Items.Clear();
        _queuePicker.Items.AddRange(choices);
        _queuePicker.SelectedIndex = Array.FindIndex(choices, item => item.Id == choice);
        RefreshSsdSpace();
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
        try
        {
            await _tonight.RunAsync(async (item, token) =>
            {
                RefreshTonightQueue();
                _playerStatus.Text = $"正在准备：{item.Name}";
                var result = await PreparePlayerGameAsync(item.Id, token);
                if (result.ExitCode is not (0 or 50))
                    _playerStatus.Text = $"准备未完成：{item.Name} · {result.Detail}";
                return result.ExitCode == 0;
            }, cancellation.Token);
            if (cancellation.IsCancellationRequested) _playerStatus.Text = "已取消，未完成项目仍在队列中。";
            else if (_tonight.Items.Count == 0) _playerStatus.Text = "今晚玩的游戏已准备好。";
        }
        catch (Exception error) { _playerStatus.Text = $"预缓存暂不可用：{error.Message}"; }
        finally
        {
            _tonightCancellation = null;
            RefreshTonightQueue();
            if (!IsDisposed) LoadStatus();
            FinishPlayerWork();
        }
    }

    private static async Task<(int ExitCode, string Detail)> PreparePlayerGameAsync(string id, CancellationToken cancellation)
    {
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "VniteGameCache.Agent.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "prepare-cache", "--game-id", id, "--cancel-stdin" }) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("无法启动缓存 Agent。");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        var exited = process.WaitForExitAsync();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellation.Register(() => cancelled.TrySetResult());
        if (await Task.WhenAny(exited, cancelled.Task) == cancelled.Task)
        {
            try
            {
                await process.StandardInput.WriteLineAsync(Protocol.CancelPreparation);
                await process.StandardInput.FlushAsync();
            }
            catch (IOException) when (process.HasExited) { }
        }
        await exited;
        var detail = (await stderr).Trim().Split('\n').LastOrDefault();
        var payload = await stdout;
        if (string.IsNullOrWhiteSpace(detail) && process.ExitCode != 0)
        {
            try
            {
                using var result = System.Text.Json.JsonDocument.Parse(payload);
                if (result.RootElement.TryGetProperty("error_message", out var error)) detail = error.GetString();
            }
            catch (System.Text.Json.JsonException) { }
        }
        return (process.ExitCode, string.IsNullOrWhiteSpace(detail) ? $"退出码 {process.ExitCode}" : detail);
    }

    private async Task ReleasePlayerSpaceAsync()
    {
        if (MessageBox.Show(this, "按当前缓存上限和最低剩余空间释放 SSD 空间？", "释放空间",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        SetPlayerBusy(true);
        _playerStatus.Text = "正在释放缓存空间…";
        try
        {
            var result = await Task.Run(() =>
            {
                var settings = VgcSettingsStore.LoadRequired();
                var factory = new SqliteConnectionFactory(new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath()));
                var management = new CacheManagementService(factory, CreateCacheService(factory), settings.ProtectConfigFiles);
                return management.ApplyLruCleanup(new CacheCleanupOptions(settings.CacheMaxTotalBytes,
                    settings.MinimumFreeSpaceBytes ?? CachePathSafety.DefaultMinimumFreeSpaceBytes, AutoApply: true));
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
