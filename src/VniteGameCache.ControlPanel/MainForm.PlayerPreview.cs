namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private readonly PlayerPreview _preview = new();

    private void BindPreview()
    {
        void Cached() => ShowPreview((_cachedGames.SelectedItem as CachedPlayerGame)?.Row);
        void Tonight() => ShowPreview(_tonightGames.SelectedItem is PlayerQueueItem item
            ? _allRows.FirstOrDefault(row => row.GameId == item.Id) : null);
        _cachedGames.SelectedIndexChanged += (_, _) => { if (!_tonightGames.Focused) Cached(); };
        _cachedGames.Enter += (_, _) => Cached();
        _tonightGames.SelectedIndexChanged += (_, _) => { if (_tonightGames.Focused) Tonight(); };
        _tonightGames.Enter += (_, _) => Tonight();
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
    internal readonly Label Summary = new() { Dock = DockStyle.Fill, UseMnemonic = false, AutoEllipsis = true,
        Text = "选择游戏查看本地预览", TextAlign = ContentAlignment.MiddleLeft };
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
        MinimumSize = new Size(0, 156);
        var left = new Panel { Dock = DockStyle.Left, Width = 130 };
        left.Controls.Add(Cover);
        Controls.Add(Summary);
        Controls.Add(left);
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
