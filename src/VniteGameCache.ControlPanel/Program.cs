using System.Text.RegularExpressions;
using VniteGameCache.Contracts;

namespace VniteGameCache.ControlPanel;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.SetColorMode(SystemColorMode.System);
        Application.Run(new MainForm(args));
    }
}

internal sealed partial class MainForm : Form
{
    private static readonly string[] MToolBatchNames = ["与工具一同启动.bat", "StartWithTool.bat"];
    private static readonly Regex MToolInjectCommand = new(
        "(?im)^\\s*\"(?<inject>[^\"\\r\\n]*loaders[\\\\/]+inject\\.exe)\"\\s+\"(?<game>[^\"\\r\\n]+\\.exe)\"\\s+\"(?<loader>[^\"\\r\\n]+\\.dll)\"\\s*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly string[] _startupArgs;
    private readonly Label _pluginStatus = new();
    private readonly Label _settingsStatus = new();
    private readonly Label _databaseStatus = new();
    private readonly Label _cacheStatus = new();
    private readonly Label _recentStatus = new();
    private readonly Label _adoptStatus = new();
    private readonly Label _copyProgressStatus = new();
    private readonly DataGridView _gamesGrid = new();
    private readonly TextBox _detailsText = new();
    private CancellationTokenSource? _sizeScanCancellation;
    private readonly TextBox _searchBox = new();
    private readonly ComboBox _viewFilter = new();
    private readonly ComboBox _managedFilter = new();
    private readonly ComboBox _cacheFilter = new();
    private readonly ComboBox _launchFilter = new();
    private readonly Label _selectionStatus = new() { AutoSize = true, Padding = new Padding(0, 10, 8, 0) };
    private readonly FlowLayoutPanel _batchBar = new() { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, AutoSize = true, Visible = false };
    private readonly Button _databaseCard = new();
    private readonly Button _cachedCard = new();
    private readonly Button _pendingCard = new();
    private readonly Button _taskCard = new();
    private readonly Button _failedCard = new();
    private readonly Button _skippedCard = new();
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    private readonly CheckBox _onlyIssues = new() { Text = "只看异常 / 未接管", AutoSize = true };
    private readonly ContextMenuStrip _gameMenu = new();
    private readonly ContextMenuStrip _cleanupDeleteMenu = new();
    private readonly System.Windows.Forms.Timer _progressTimer = new() { Interval = 1000 };
    private readonly System.Windows.Forms.Timer _searchDebounceTimer = new() { Interval = 250 };
    private readonly string _logRoot = VgcSettingsStore.ResolveLogRoot();
    private readonly string _pluginLogRoot = Path.Combine(VgcSettingsStore.LocalAppDataRoot, "plugin");
    private readonly string _diagnosticsRoot = Path.Combine(VgcSettingsStore.LocalAppDataRoot, "diagnostics");
    private readonly string _commandsRoot = VgcSettingsStore.ResolveCommandsRoot();
    private DateTime _archiveDiscoveryLastWriteUtc;
    private readonly string _maintenanceModePath = Path.Combine(VgcSettingsStore.LocalAppDataRoot, "config", "maintenance-mode.json");
    private readonly string _projectRoot = ResolveProjectRoot();
    private readonly string _uiConfigPath = Path.Combine(
        VniteGameCache.Contracts.VgcPaths.DataRoot, "config", "control-panel-ui.json");
    private readonly string _uiPreferencesPath = Path.Combine(
        VniteGameCache.Contracts.VgcPaths.ConfigRoot, "ui-preferences.json");
    private readonly string _stateBackupRoot = Path.Combine(VgcSettingsStore.LocalAppDataRoot, "backups", "state");
    private List<GameRow> _allRows = [];
    private bool _archiveImportPending;
    private int _translationScanVersion;
    private readonly Dictionary<string, DateTimeOffset> _translationScanTimes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _manualTranslationScans = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastUndoBackupPath;

    private readonly bool _useTray;

    public MainForm(string[] args) : this(args, useTray: true) { }

    internal MainForm(string[] args, bool useTray)
    {
        _useTray = useTray;
        _startupArgs = args;
        _handoffFolder = PlayerShellState.ReadHandoffFolder(_uiPreferencesPath);
        Text = "VGC 控制台";
        Width = 1280;
        Height = 760;
        MinimumSize = new Size(1100, 680);
        StartPosition = FormStartPosition.CenterScreen;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(14)
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var title = new Label
        {
            Text = "Vnite 游戏缓存状态",
            Dock = DockStyle.Fill,
            Font = new Font(Font.FontFamily, 16, FontStyle.Bold),
            AutoSize = true
        };

        _gamesGrid.Dock = DockStyle.Fill;
        _gamesGrid.ReadOnly = true;
        _gamesGrid.AllowUserToAddRows = false;
        _gamesGrid.AllowUserToDeleteRows = false;
        _gamesGrid.AutoGenerateColumns = false;
        _gamesGrid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _gamesGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _gamesGrid.MultiSelect = true;
        _gamesGrid.RowHeadersVisible = false;
        _gamesGrid.CellDoubleClick += (_, e) => HandleGridCellDoubleClick(e);
        _gamesGrid.SelectionChanged += (_, _) =>
        {
            UpdateDetailsPanel();
            UpdateBatchBar();
        };
        _gamesGrid.KeyDown += HandleGridKeyDown;
        _gamesGrid.CellToolTipTextNeeded += (_, e) =>
        {
            if (e.RowIndex < 0 || _gamesGrid.Rows[e.RowIndex].DataBoundItem is not GameRow row) return;
            e.ToolTipText = BuildCompactRowTooltip(row);
        };
        ConfigureGameGridColumns();
        ConfigureGameContextMenu();

        root.Controls.Add(CreateStatusPanel());
        root.Controls.Add(CreateTabs());
        InitializePlayerShell(root, title);
        KeyPreview = true;
        KeyDown += HandleShellKeys;
        var tips = new ControlPanelTooltips(this, UpdateHover,
            (_ssdSpace, "缓存盘"), (_ssdLabel, "缓存盘"), (_playerSearchBox, "玩家搜索"),
            (_preview.Cover, "游戏预览"), (_preview.Summary, "游戏预览"),
            (_cachedGames, "玩家列表"), (_queuePicker, "今晚选择"), (_tonightGames, "今晚列表"),
            (_searchBox, "专家搜索"), (_viewFilter, "视图筛选"), (_managedFilter, "管理筛选"),
            (_cacheFilter, "缓存筛选"), (_launchFilter, "模式筛选"));
        if (_tray?.ContextMenuStrip is { } trayMenu) tips.BindMenu(trayMenu);
        foreach (var menu in new[] { _gameMenu, _cleanupDeleteMenu, _playerPinMenu, _playerPolicyMenu,
            _playerListMenu, _moreMenu, _addMenu })
        {
            tips.BindMenu(menu);
            Disposed += (_, _) => menu.Dispose();
        }
        _progressTimer.Tick += (_, _) =>
        {
            _copyProgressStatus.Text = ReadLatestCopyProgress();
            if (_archiveImportPending && IsArchiveImportComplete())
            {
                _archiveImportPending = false;
                LoadStatus();
            }
            var discoveryPath = Path.Combine(_commandsRoot, "archive-discovery-result.json");
            var discoveryWriteUtc = File.Exists(discoveryPath) ? File.GetLastWriteTimeUtc(discoveryPath) : DateTime.MinValue;
            if (discoveryWriteUtc > _archiveDiscoveryLastWriteUtc)
            {
                _archiveDiscoveryLastWriteUtc = discoveryWriteUtc;
                LoadStatus();
            }
        };
        _searchDebounceTimer.Tick += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            ApplyGameFilters();
        };
        FormClosed += (_, _) => { _progressTimer.Stop(); Interlocked.Increment(ref _translationScanVersion); };

        Shown += (_, _) =>
        {
            if (_startupArgs.Any(arg => arg.Equals("--adopt", StringComparison.OrdinalIgnoreCase)))
            {
                _onlyIssues.Checked = true;
            }

            LoadStatus();
            _archiveImportPending = IsArchiveImportPending();
            var discoveryPath = Path.Combine(_commandsRoot, "archive-discovery-result.json");
            _archiveDiscoveryLastWriteUtc = File.Exists(discoveryPath) ? File.GetLastWriteTimeUtc(discoveryPath) : DateTime.MinValue;
            _progressTimer.Start();

            if (_startupArgs.Any(arg => arg.Equals("--cleanup", StringComparison.OrdinalIgnoreCase)))
            {
                ShowCleanupSuggestions();
            }
        };
    }

    private Control CreateStatusPanel()
    {
        var statusPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            AutoSize = true,
            Padding = new Padding(0, 8, 0, 8)
        };
        statusPanel.Controls.Add(CreateStatusCards());
        statusPanel.Controls.Add(CreateStatusRow("插件状态", _pluginStatus));
        statusPanel.Controls.Add(CreateStatusRow("配置状态", _settingsStatus));
        statusPanel.Controls.Add(CreateStatusRow("数据库状态", _databaseStatus));
        statusPanel.Controls.Add(CreateStatusRow("缓存状态", _cacheStatus));
        statusPanel.Controls.Add(CreateStatusRow("最近活动", _recentStatus));
        statusPanel.Controls.Add(CreateStatusRow("接管诊断", _adoptStatus));
        statusPanel.Controls.Add(CreateStatusRow("复制进度", _copyProgressStatus));
        return statusPanel;
    }

    private Control CreateTabs()
    {
        _tabs.TabPages.Add(CreateGameManagementPage());
        _tabs.TabPages.Add(CreateTaskPage());
        _tabs.TabPages.Add(CreateRepairPage());
        _tabs.TabPages.Add(CreateOperationPage());
        _tabs.TabPages.Add(CreateSettingsPage());
        return _tabs;
    }

    private Control CreateStatusCards()
    {
        var cards = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            AutoSize = true,
            Padding = new Padding(0, 0, 0, 6)
        };
        ConfigureStatusCard(_databaseCard, "数据库\n读取中", () => ApplyQuickView("全部游戏"));
        ConfigureStatusCard(_cachedCard, "已缓存\n读取中", () => ApplyQuickView("已缓存"));
        ConfigureStatusCard(_pendingCard, "待处理\n读取中", () => ApplyQuickView("需要处理"));
        ConfigureStatusCard(_taskCard, "后台任务\n读取中", () => _tabs.SelectedIndex = 1);
        ConfigureStatusCard(_failedCard, "启动失败\n读取中", () => ApplyQuickView("启动失败"));
        ConfigureStatusCard(_skippedCard, "跳过\n读取中", OpenSkippedProblemCenter);
        cards.Controls.AddRange([_databaseCard, _cachedCard, _pendingCard, _taskCard, _failedCard, _skippedCard]);
        return cards;
    }

    private static void ConfigureStatusCard(Button button, string text, Action action)
    {
        button.Text = text;
        button.Width = 132;
        button.Height = 54;
        button.TextAlign = ContentAlignment.MiddleCenter;
        button.Margin = new Padding(0, 0, 8, 4);
        button.Click += (_, _) => action();
        button.TabStop = true;
    }
}
