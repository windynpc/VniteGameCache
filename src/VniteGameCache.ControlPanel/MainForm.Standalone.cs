using System.Diagnostics;
using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.LibraryImport;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private static readonly bool HasVnite = File.Exists(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "vnite", "app", "plugins", "vnite-game-cache", "manifest.json"));

    private static bool AllowsAction(string label) => HasVnite ||
        !new[] { "接管", "还原", "一致性", "自动修复", "手动修复", "Vnite", "自动发现结果", "导入结果" }.Any(label.Contains);

    private static GameSessions Sessions() =>
        new(new SqliteConnectionFactory(new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath())));

    private async void ObserveStandaloneLaunch(string id)
    {
        try
        {
            var service = Sessions();
            using var process = service.LaunchGame(id);
            _playerStatus.Text = "正在启动…";
            var exited = process.WaitForExitAsync();
            while (!exited.IsCompleted && !IsDisposed && !Disposing)
            {
                await Task.WhenAny(exited, Task.Delay(800));
                if (!exited.IsCompleted && !IsDisposed && !Disposing && service.GetSessionStatus(id) != null)
                {
                    _playerStatus.Text = service.GetLaunchReceipt(id)?.Line ?? "游戏运行中";
                    break;
                }
            }
            await exited;
            if (IsDisposed || Disposing) return;
            LoadStatus();
            _playerStatus.Text = service.GetLaunchReceipt(id)?.Line ?? $"Wrapper 退出码 {process.ExitCode}";
        }
        catch (Exception ex) { if (!IsDisposed) MessageBox.Show(this, ex.Message, "启动失败"); }
    }

    private void StopCurrentSession(GameRow? row)
    {
        if (row is null) return;
        try
        {
            var service = Sessions();
            var session = service.GetSessionStatus(row.GameId);
            if (session is null) { MessageBox.Show(this, "没有可停止的运行会话。"); return; }
            if (MessageBox.Show(this, $"确定结束「{row.Name}」本局进程树？未保存进度会丢失。",
                "停止游戏", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            if (!service.StopSession(session)) MessageBox.Show(this, "会话已变化或不支持停止，未执行。");
            else _playerStatus.Text = "已发送停止请求，正在等待本局退出。";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "停止失败"); }
    }

    private string? PickCacheBase()
    {
        var configured = VgcSettingsStore.LoadRequired().DefaultCacheRoot;
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        using var pick = new FolderBrowserDialog { Description = "选择本游戏的 SSD 缓存父目录" };
        return pick.ShowDialog(this) == DialogResult.OK ? pick.SelectedPath : null;
    }

    private void AddStandaloneDirectory()
    {
        try
        {
            using var root = new FolderBrowserDialog { Description = "选择游戏根目录" };
            if (root.ShowDialog(this) != DialogResult.OK) return;
            using var pick = new OpenFileDialog { InitialDirectory = root.SelectedPath, Filter = "游戏程序|*.exe" };
            if (pick.ShowDialog(this) != DialogResult.OK || PickCacheBase() is not { } cache) return;
            var factory = new SqliteConnectionFactory(new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath()));
            StandaloneImport.AddDirectory(factory, root.SelectedPath, pick.FileName, cache);
            LoadStatus();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "添加目录失败"); }
    }

    private async Task ImportStandaloneArchiveAsync(string path, string entry, string name, string cache)
    {
        try
        {
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "VniteGameCache.Agent.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in new[] { "archive-import", "--standalone", "--archive-path", path,
                "--executable-relative-path", entry, "--display-name", name, "--cache-root", cache,
                "--db-path", VgcSettingsStore.ResolveDatabasePath() }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new IOException("Agent 启动失败");
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new IOException((await errors) + (await output));
            LoadStatus();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "导入压缩包失败"); }
    }
}
