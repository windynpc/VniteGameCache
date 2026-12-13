using VniteGameCache.Contracts;
using VniteGameCache.Launching;
using VniteGameCache.Persistence;

namespace VniteGameCache.Wrapper;

internal sealed record PreparationArtwork(string Title, byte[]? Cover)
{
    internal static PreparationArtwork Load(LaunchRequest request, string? databasePath, string coverRoot, IGameCoverSource? provider = null)
    {
        var coverId = request.GameId;
        var title = Path.GetFileName(Path.TrimEndingDirectorySeparator(request.WorkingDirectory));
        if (string.IsNullOrWhiteSpace(title)) title = Path.GetFileNameWithoutExtension(request.ExecutablePath);
        if (string.IsNullOrWhiteSpace(title)) title = "游戏";
        try
        {
            var database = new SqliteConnectionFactory(new DatabaseOptions(databasePath ?? VgcSettingsStore.ResolveDatabasePath(),
                BusyTimeoutMilliseconds: 0, ReadOnly: true));
            var games = new GameRepository(database);
            var displayName = games.GetById(request.GameId)?.DisplayName;
            coverId = games.Bindings(request.GameId).FirstOrDefault(b => b.IsDefaultVnite && b.State == "Managed")?.ExternalId ?? request.GameId;
            if (!string.IsNullOrWhiteSpace(displayName)) title = displayName;
        }
        catch (Exception error) when (error is PersistenceException or Microsoft.Data.Sqlite.SqliteException or IOException or
            UnauthorizedAccessException or VgcSettingsException) { }

        var source = provider ?? new FileCoverSource(coverRoot);
        var frontendTitle = Environment.GetEnvironmentVariable("VGC_FRONTEND_TITLE");
        var frontendCover = Environment.GetEnvironmentVariable("VGC_FRONTEND_COVER");
        byte[]? cover = null;
        if (Path.IsPathFullyQualified(frontendCover ?? ""))
        {
            cover = LoadAndScaleCover(frontendCover!);
        }
        if (!string.IsNullOrWhiteSpace(frontendTitle)) title = frontendTitle;
        return new PreparationArtwork(title, cover ?? source.Read(coverId) ?? (coverId != request.GameId ? source.Read(request.GameId) : null));
    }

    internal static byte[]? LoadAndScaleCover(string path, int maxWidth = 144, int maxHeight = 192)
    {
        const long MaxInputBytes = 8 * 1024 * 1024;
        const int DirectPassLimitBytes = 262144;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is <= 0 or > MaxInputBytes ||
                (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return null;
            }

            var raw = File.ReadAllBytes(info.FullName);
            if (raw.Length <= DirectPassLimitBytes)
            {
                return raw;
            }

            return ScaleImageBytesInMemory(raw, maxWidth, maxHeight);
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException or OutOfMemoryException or System.Runtime.InteropServices.ExternalException)
        {
            return null;
        }
    }

    internal static byte[]? ScaleImageBytesInMemory(byte[] rawBytes, int maxWidth = 144, int maxHeight = 192)
    {
        try
        {
            using var input = new MemoryStream(rawBytes, writable: false);
            using var image = Image.FromStream(input, useEmbeddedColorManagement: false, validateImageData: false);
            if (image.Width <= 0 || image.Height <= 0) return null;

            var ratio = Math.Min((double)maxWidth / image.Width, (double)maxHeight / image.Height);
            ratio = Math.Min(1.0, ratio);
            var targetWidth = Math.Max(1, (int)Math.Round(image.Width * ratio));
            var targetHeight = Math.Max(1, (int)Math.Round(image.Height * ratio));

            using var scaled = new Bitmap(targetWidth, targetHeight);
            using (var graphics = Graphics.FromImage(scaled))
            {
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                graphics.DrawImage(image, 0, 0, targetWidth, targetHeight);
            }

            using var output = new MemoryStream();
            scaled.Save(output, System.Drawing.Imaging.ImageFormat.Png);
            return output.ToArray();
        }
        catch (Exception error) when (error is ArgumentException or OutOfMemoryException or System.Runtime.InteropServices.ExternalException)
        {
            return null;
        }
    }
}

internal interface IGameCoverSource
{
    byte[]? Read(string id);
}

internal sealed class FileCoverSource(string coverRoot) : IGameCoverSource
{
    public byte[]? Read(string id)
    {
        byte[]? cover = null;
        if (Guid.TryParse(id, out var gameId))
        {
            try
            {
                var path = Path.Combine(coverRoot, $"{gameId:D}.png");
                if (Directory.Exists(coverRoot) && (File.GetAttributes(coverRoot) & FileAttributes.ReparsePoint) == 0)
                {
                    cover = PreparationArtwork.LoadAndScaleCover(path);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        return cover;
    }
}

internal sealed class PreparationWindow : IAsyncDisposable
{
    private readonly object gate = new();
    private static int themeInitialized;
    private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private PreparationForm? form;
    private bool closing;

    internal static void EnsureWinFormsThemeInitialized()
    {
        if (Interlocked.Exchange(ref themeInitialized, 1) != 0) return;
        Application.EnableVisualStyles();
        try { Application.SetCompatibleTextRenderingDefault(false); } catch (InvalidOperationException) { }
        try { Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); } catch (InvalidOperationException) { }
        try { Application.SetColorMode(SystemColorMode.System); } catch (InvalidOperationException) { }
    }

    public PreparationWindow(LaunchRequest request, string? databasePath, Action cancel)
    {
        var thread = new Thread(() => Open(request, databasePath, cancel)) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private void Open(LaunchRequest request, string? databasePath, Action cancel)
    {
        try
        {
            EnsureWinFormsThemeInitialized();
            var logRoot = VgcSettingsStore.ResolveLogRoot();
            var localRoot = Environment.GetEnvironmentVariable("VGC_DATA_ROOT") ?? VgcSettingsStore.LocalAppDataRoot;
            using var window = new PreparationForm(Path.GetFileName(Path.TrimEndingDirectorySeparator(request.WorkingDirectory)), cancel);
            lock (gate)
            {
                if (closing) return;
                _ = window.Handle;
                form = window;
            }
            var artwork = Task.Run(() => PreparationArtwork.Load(request, databasePath, Path.Combine(localRoot, "preparation-covers")));
            using var refresh = new System.Windows.Forms.Timer { Interval = 180 };
            var artworkApplied = false;
            void Update()
            {
                if (!artworkApplied && artwork.IsCompleted)
                {
                    if (artwork.IsCompletedSuccessfully) window.ApplyArtwork(artwork.Result);
                    else _ = artwork.Exception;
                    artworkApplied = true;
                }
                window.ApplyProgress(PreparationProgress.Read(logRoot, request.GameId, request.RequestId));
            }
            refresh.Tick += (_, _) => Update();
            Update();
            refresh.Start();
            Application.Run(window);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        finally
        {
            lock (gate) form = null;
            finished.TrySetResult();
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            closing = true;
            if (form is { } window)
            {
                try { window.BeginInvoke((Action)window.Close); }
                catch (InvalidOperationException) { }
            }
        }
        await finished.Task;
    }

    private sealed class PreparationForm : Form
    {
        private readonly Label title;
        private readonly Label status = new() { AutoSize = true, Text = "正在准备缓存…" };
        private readonly ProgressBar progress = new() { Width = 245, Height = 8 };
        private readonly PictureBox cover = new() { Width = 68, Height = 92, SizeMode = PictureBoxSizeMode.Zoom, Visible = false };
        private bool cancelled;

        public PreparationForm(string? titleText, Action cancel)
        {
            Text = "VGC 缓存准备";
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            ControlBox = false;
            ShowInTaskbar = false;
            TopMost = true;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            AutoScaleMode = AutoScaleMode.Dpi;
            Padding = new Padding(14);
            StartPosition = FormStartPosition.Manual;

            title = new Label
            {
                Text = string.IsNullOrWhiteSpace(titleText) ? "游戏" : titleText,
                Font = new Font(SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont, FontStyle.Bold),
                AutoSize = true,
                MaximumSize = new Size(245, 0)
            };
            var cancelButton = new Button { Text = "取消", AutoSize = true, Anchor = AnchorStyles.Right };
            cancelButton.Click += (_, _) =>
            {
                if (cancelled) return;
                cancelled = true;
                cancel();
                Close();
            };

            var content = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
            content.Controls.AddRange([title, status, progress, cancelButton]);
            var layout = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Dock = DockStyle.Fill };
            layout.Controls.AddRange([cover, content]);
            Controls.Add(layout);
        }

        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var options = base.CreateParams;
                options.ExStyle |= 0x08000000 | 0x00000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                return options;
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            Location = new Point(Math.Max(area.Left, area.Right - Width - 20), Math.Max(area.Top, area.Bottom - Height - 20));
        }

        public void ApplyArtwork(PreparationArtwork artwork)
        {
            title.Text = artwork.Title;
            if (artwork.Cover is null) return;
            try
            {
                using var stream = new MemoryStream(artwork.Cover);
                using var image = Image.FromStream(stream);
                cover.Image = new Bitmap(image);
                cover.Visible = true;
                var area = Screen.FromControl(this).WorkingArea;
                Left = Math.Max(area.Left, area.Right - Width - 20);
            }
            catch (Exception error) when (error is ArgumentException or System.Runtime.InteropServices.ExternalException) { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) cover.Image?.Dispose();
            base.Dispose(disposing);
        }

        public void ApplyProgress(PreparationProgress state)
        {
            progress.Style = state.Percent is null ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
            progress.Value = state.Percent ?? 0;
            var percentage = state.Percent is { } percent ? $" {percent}%" : "";
            var speed = state.BytesPerSecond is { } bytes ? $" · {bytes / 1048576:0.0} MB/s" : "";
            var eta = state.Remaining is { } remaining ? $" · 约 {remaining:g}" : "";
            status.Text = state.Status + percentage + speed + eta;
        }
    }
}
