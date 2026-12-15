namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private readonly PlayerPreview _preview = new();

    private void RefreshPreview()
    {
        if (Disposing || IsDisposed) return;
        UpdatePlayerActions();
        ShowPreview(_shell.View == ConsoleView.Player && !_playerSplit.Panel2Collapsed ? PlayerSelection() : null);
    }

    private void ShowPreview(GameRow? row)
    {
        if (row == null || string.IsNullOrWhiteSpace(row.GameId))
        {
            _preview.Request(null);
            return;
        }
        var mtool = row.TranslationStatus.StartsWith("MTool：", StringComparison.Ordinal)
            ? row.TranslationStatus.Split('；')[0] : "MTool：" + row.LaunchMode;
        _preview.Request(new(row.GameId, row.VniteId, row.Name, row.CacheRoot, row.PreviewExecutable,
            row.CacheStatus, row.CacheMb, row.LaunchPolicy, row.PinStatus, row.LaunchMode,
            mtool, row.LastPlayed, Application.IsDarkModeEnabled));
    }
}

internal sealed class PlayerPreview : UserControl
{
    internal readonly PictureBox Cover = new() { Size = new Size(116, 156), SizeMode = PictureBoxSizeMode.Zoom };
    internal readonly TableLayoutPanel Summary = new() { Dock = DockStyle.Top, AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, Padding = new Padding(12) };
    internal readonly FlowLayoutPanel Actions = new() { AutoSize = true, Dock = DockStyle.Fill };
    internal readonly FlowLayoutPanel Links = new() { AutoSize = true, Dock = DockStyle.Fill };
    internal Func<PreviewGame, CancellationToken, PreviewResult> LoadPreview =
        new PlayerPreviewReader(new PlayerPreviewFiles()).Load;

    // The worker only hands off ownership under this lock. No image is stranded in a
    // posted window message if the handle disappears before the UI consumes it.
    private readonly object _gate = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 35 };
    private CancellationTokenSource? _active;
    private PreviewResult? _pending;
    private long _ticket;
    private bool _closed;
    private bool _finished;

    internal PlayerPreview()
    {
        Dock = DockStyle.Fill;
        AutoScroll = true;
        Summary.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var hero = new TableLayoutPanel { ColumnCount = 2, RowCount = 2, AutoSize = true, Dock = DockStyle.Fill };
        hero.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        hero.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        hero.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        hero.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        hero.Controls.Add(Cover, 0, 0);
        hero.SetRowSpan(Cover, 2);
        static Label Line() => new() { AutoSize = true, Dock = DockStyle.Fill, UseMnemonic = false,
            Margin = new Padding(10, 7, 6, 7) };
        var title = Line();
        var titleFont = new Font(Font.FontFamily, 15, FontStyle.Bold);
        title.Font = titleFont;
        title.Disposed += (_, _) => titleFont.Dispose();
        var badges = Line();
        var activity = Line();
        var cache = Line();
        var assets = Line();
        hero.Controls.Add(title, 1, 0);
        hero.Controls.Add(badges, 1, 1);
        Summary.Controls.Add(hero);
        Summary.Controls.Add(Actions);
        Summary.Controls.Add(activity);
        Summary.Controls.Add(cache);
        Summary.Controls.Add(assets);
        Summary.Controls.Add(Links);
        Summary.TextChanged += (_, _) =>
        {
            var lines = Summary.Text.ReplaceLineEndings("\n").Split('\n');
            title.Text = lines[0];
            badges.Text = lines.ElementAtOrDefault(1) ?? "";
            activity.Text = string.Join(Environment.NewLine, lines.Skip(2).Take(2));
            cache.Text = lines.ElementAtOrDefault(4) ?? "";
            assets.Text = string.Join(Environment.NewLine, lines.Skip(5));
        };
        Summary.Text = "选择游戏查看本地预览";
        Controls.Add(Summary);
        _timer.Tick += (_, _) => Publish();
    }

    internal void Request(PreviewGame? game)
    {
        if (_closed) return;
        ResetRequest();
        Summary.Text = game == null ? "选择游戏查看本地预览" : game.Title + " · 正在读取本地预览…";
        if (game == null) return;
        _active = new CancellationTokenSource();
        _timer.Start();
        _ = ReadAsync(game, _ticket, _active.Token);
    }

    private async Task ReadAsync(PreviewGame game, long ticket, CancellationToken token)
    {
        PreviewResult? result = null;
        try
        {
            await Task.Delay(125, token).ConfigureAwait(false);
            result = await Task.Run(() => LoadPreview(game, token), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception) { /* Optional preview failures must not break player actions. */ }
        lock (_gate)
        {
            if (ticket != _ticket) result?.Image.Dispose();
            else
            {
                _pending = result;
                _finished = true;
            }
        }
    }

    private void Publish()
    {
        PreviewResult? result;
        lock (_gate)
        {
            if (!_finished || _closed) return;
            result = _pending;
            _pending = null;
            _finished = false;
        }
        _timer.Stop();
        Cover.Image = result?.Image;
        Summary.Text = result?.Summary ?? "本地预览暂不可用";
    }

    private void ResetRequest()
    {
        _timer.Stop();
        lock (_gate)
        {
            _ticket++;
            _pending?.Image.Dispose();
            _pending = null;
            _finished = false;
        }
        _active?.Cancel();
        _active?.Dispose();
        _active = null;
        var previous = Cover.Image;
        Cover.Image = null;
        previous?.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_closed)
        {
            _closed = true;
            ResetRequest();
            _timer.Dispose();
        }
        base.Dispose(disposing);
    }
}
