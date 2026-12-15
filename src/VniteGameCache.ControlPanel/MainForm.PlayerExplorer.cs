using VniteGameCache.Contracts;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    internal const string HoverDefault = "悬停任意按钮查看功能说明 · 选中游戏右侧预览 · Ctrl+F 搜索 · Alt+P 开关预览 · F1 使用说明";
    private readonly Label _hoverLine = new()
    {
        Text = HoverDefault, UseMnemonic = false, Dock = DockStyle.Fill, AutoSize = true,
        Padding = new Padding(14, 6, 14, 6), Margin = Padding.Empty
    };
    private readonly ContextMenuStrip _playerListMenu = new(), _moreMenu = new(), _addMenu = new();
    private readonly SplitContainer _playerSplit = new()
    {
        Size = new Size(1020, 480), Dock = DockStyle.Fill, SplitterWidth = 7,
        SplitterDistance = 440, Panel1MinSize = 320, Panel2MinSize = 420
    };
    private readonly RadioButton _cachedTab = PlayerTab("已缓存与独立游戏");
    private readonly RadioButton _tonightTab = PlayerTab("今晚玩 (0)");
    private Button _previewToggle = null!, _play = null!;
    private bool _playerBusy;

    private static RadioButton PlayerTab(string text) => new()
    {
        Text = text, Appearance = Appearance.Button, AutoSize = true, FlatStyle = FlatStyle.System,
        Padding = new Padding(8, 4, 8, 4)
    };

    private void UpdateHover(string? name, string? text) =>
        _hoverLine.Text = string.IsNullOrEmpty(text) ? HoverDefault : $"【{name}】{text}";

    private void HandleShellKeys(object? sender, KeyEventArgs e)
    {
        switch (e.KeyData)
        {
            case Keys.F1:
                e.SuppressKeyPress = true;
                ShowGuide();
                break;
            case Keys.Control | Keys.F:
                e.SuppressKeyPress = true;
                var player = _shell.View == ConsoleView.Player;
                if (player) _cachedTab.Checked = true;
                else _tabs.SelectedIndex = 0;
                var box = player ? _playerSearchBox : _searchBox;
                box.Focus();
                box.SelectAll();
                break;
            case Keys.Alt | Keys.P when _shell.View == ConsoleView.Player:
                e.SuppressKeyPress = true;
                TogglePreview();
                break;
        }
    }

    private void TogglePreview()
    {
        var visible = _playerSplit.Panel2Collapsed;
        SetPreviewVisible(visible);
        try { PlayerShellState.SavePreviewVisible(_uiPreferencesPath, visible); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { _playerStatus.Text = "预览已切换，未能保存显示偏好。"; }
    }

    private void SetPreviewVisible(bool visible)
    {
        _playerSplit.Panel2Collapsed = !visible;
        _previewToggle.Text = visible ? "隐藏预览" : "显示预览";
        RefreshPreview();
    }

    private Control CreateExplorer(Control queueFooter)
    {
        if (!SystemInformation.HighContrast)
        {
            _hoverLine.BackColor = Application.IsDarkModeEnabled ? Color.FromArgb(39, 43, 49) : Color.FromArgb(238, 243, 249);
            _hoverLine.ForeColor = Application.IsDarkModeEnabled ? Color.Gainsboro : Color.FromArgb(37, 50, 68);
        }
        var left = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var tabs = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        tabs.Controls.AddRange([_cachedTab, _tonightTab]);
        left.Controls.Add(tabs, 0, 0);
        var pages = new Panel { Dock = DockStyle.Fill };
        var queue = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1 };
        queue.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        queue.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        queue.Controls.Add(_tonightGames, 0, 0);
        queue.Controls.Add(queueFooter, 0, 1);
        pages.Controls.AddRange([_cachedGames, queue]);
        left.Controls.Add(pages, 0, 1);
        _playerSplit.Panel1.Controls.Add(left);
        _playerSplit.Panel2.Controls.Add(_preview);
        _cachedTab.Checked = true;
        queue.Visible = false;
        _tonightTab.CheckedChanged += (_, _) =>
        {
            queue.Visible = _tonightTab.Checked;
            _cachedGames.Visible = !_tonightTab.Checked;
            RefreshPreview();
        };
        _playerSearchBox.Enter += (_, _) => _cachedTab.Checked = true;
        _cachedGames.SelectedIndexChanged += (_, _) => { if (!_tonightTab.Checked) RefreshPreview(); };
        _tonightGames.SelectedIndexChanged += (_, _) => { if (_tonightTab.Checked) RefreshPreview(); };
        _cachedGames.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left && _cachedGames.IndexFromPoint(e.Location) >= 0) StartSelected();
        };
        _cachedGames.KeyDown += (_, e) =>
        {
            if (e.KeyData != Keys.Enter) return;
            e.SuppressKeyPress = true;
            StartSelected();
        };
        _cachedGames.MouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Right) _cachedGames.SelectedIndex = _cachedGames.IndexFromPoint(e.Location);
        };
        _cachedGames.ContextMenuStrip = _playerListMenu;
        _playerListMenu.Opening += (_, e) =>
        {
            BuildPlayerListMenu(PlayerSelection());
            e.Cancel = _playerBusy || _tonightTab.Checked;
        };
        _play = PlayerButton("开始游戏", (_, _) =>
        {
            if (Running(PlayerSelection())) StopCurrentSession(PlayerSelection());
            else StartSelected();
        });
        var playFont = new Font(Font, FontStyle.Bold);
        _play.Font = playFont;
        _play.Disposed += (_, _) => playFont.Dispose();
        _preview.Actions.Controls.AddRange([_play,
            PlayerButton("固定保留 ▾", (s, _) => ShowPlayerPinMenu((Control)s!, PlayerSelection())),
            PlayerButton("启动策略 ▾", (s, _) => ShowPlayerPolicyMenu((Control)s!, PlayerSelection())),
            PlayerButton("更多操作 ▾", (s, _) =>
            {
                if (PlayerSelection() is not { } row) return;
                _moreMenu.Items.Clear();
                AddMoreActions(_moreMenu, row);
                Below(_moreMenu, (Control)s!);
            })]);
        _preview.Links.Controls.AddRange([
            PlayerButton("存档时间线", (_, _) => OpenSaveRadar(PlayerSelection())),
            PlayerButton("本地补丁", (_, _) => OpenLocalPatchesFor(PlayerSelection())),
            PlayerButton("打开缓存目录", (_, _) => OpenPlayerCache(PlayerSelection()))]);
        SetPreviewVisible(PlayerShellState.ReadPreviewVisible(_uiPreferencesPath));
        return _playerSplit;
    }

    private GameRow? PlayerSelection() => _tonightTab.Checked
        ? _tonightGames.SelectedItem is PlayerQueueItem item ? _allRows.FirstOrDefault(row => row.GameId == item.Id) : null
        : (_cachedGames.SelectedItem as CachedPlayerGame)?.Row;

    private bool Running(GameRow? row) => row != null &&
        (_launches.TryGetValue(row.GameId, out var launch) ? launch.CanStop :
            row.CacheStatus == "运行中" || row.LaunchExitStatus == SessionExitStatus.Running);

    private bool CanStart(GameRow row) => !_launches.ContainsKey(row.GameId) && !Running(row);

    private void StartSelected()
    {
        if (!_playerBusy && PlayerSelection() is { } row && CanStart(row) && !string.IsNullOrWhiteSpace(row.GameId))
            LaunchGameForRow(row);
    }

    private void UpdatePlayerActions()
    {
        var row = PlayerSelection();
        if (_playerStatus.Text == _launchStatusText) _playerStatus.Text = "";
        _launchStatusText = null;
        if (!_playerBusy && row != null && _launches.TryGetValue(row.GameId, out var launch))
            _playerStatus.Text = _launchStatusText = launch.Status;
        _play.Text = Running(row) ? "停止游戏" : "开始游戏";
        foreach (var panel in new[] { _preview.Actions, _preview.Links })
            foreach (Button action in panel.Controls)
                action.Enabled = !_playerBusy && !string.IsNullOrWhiteSpace(row?.GameId) && AllowsAction(action.Text);
        if (row != null && !Running(row) && !CanStart(row)) _play.Enabled = false;
        if (_playerListMenu.Visible && _playerListMenu.Items.Count >= 2)
        {
            if (row == null || _playerListMenu.Tag as string != row.GameId) _playerListMenu.Close();
            else
            {
                _playerListMenu.Items[0].Enabled = !_playerBusy && CanStart(row);
                _playerListMenu.Items[1].Enabled = !_playerBusy && Running(row);
            }
        }
    }

    private static void Below(ContextMenuStrip menu, Control anchor) => menu.Show(anchor, new Point(0, anchor.Height));

    internal void BuildPlayerListMenu(GameRow? row)
    {
        var items = _playerListMenu.Items;
        _playerListMenu.Tag = row?.GameId;
        items.Clear();
        if (row == null || string.IsNullOrWhiteSpace(row.GameId))
        {
            items.Add("请先选择一款游戏").Enabled = false;
            return;
        }
        items.Add("开始游戏", null, (_, _) => StartSelected()).Enabled = CanStart(row);
        items.Add("停止游戏", null, (_, _) => StopCurrentSession(row)).Enabled = Running(row);
        var pin = new ToolStripMenuItem("固定保留 ▾");
        var policy = new ToolStripMenuItem("启动策略 ▾");
        FillPinMenu(pin.DropDownItems, row);
        FillPolicyMenu(policy.DropDownItems, row);
        items.Add(pin);
        items.Add(policy);
        items.Add(new ToolStripSeparator());
        AddMoreActions(_playerListMenu, row);
    }

    private void AddMoreActions(ContextMenuStrip menu, GameRow row)
    {
        void Add(string text, Action run) => menu.Items.Add(text, null, (_, _) =>
        {
            if (!_playerBusy) run();
        }).Enabled = AllowsAction(text);
        Add("存档雷达与时间线", () => OpenSaveRadar(row));
        Add("本地差异与补丁", () => OpenLocalPatchesFor(row));
        Add("薄壳切换", () => OpenThinShellManagerDialog(row.GameId));
        Add("启动模式", () => ChangeLaunchMode(row));
        Add("加入今晚玩", () =>
        {
            if (_tonight.Add(new PlayerQueueItem(row.GameId, row.Name)))
            {
                PersistTonightQueueSafe();
                RefreshTonightQueue();
                _playerStatus.Text = "已加入今晚玩。";
            }
            else _playerStatus.Text = "游戏已在今晚玩队列中。";
        });
        menu.Items.Add(new ToolStripSeparator());
        Add("发送到 ZScripter", () => SendToZScripter(row));
        Add("接回存档", () => ImportZScripter(row, undo: false));
        Add("撤销接回", () => ImportZScripter(row, undo: true));
        menu.Items.Add(new ToolStripSeparator());
        Add("打开本地缓存目录", () => OpenPlayerCache(row));
    }

    private void OpenPlayerCache(GameRow? row)
    {
        try
        {
            if (row != null && new PlayerPreviewFiles().Check(row.CacheRoot, directory: true))
            {
                OpenFolder(row.CacheRoot);
                return;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
        _playerStatus.Text = "缓存目录不可用，仅支持未链接的本机固定盘目录。";
    }
}
