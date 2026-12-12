using System.Diagnostics;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.Caching;

public sealed class GameSessions(SqliteConnectionFactory factory)
{
    public WrapperRuntimeSession? GetSessionStatus(string id) =>
        new WrapperRuntimeRepository(factory).ListRunning(id).SingleOrDefault();

    public LaunchReceipt? GetLaunchReceipt(string id) => new LaunchHistoryRepository(factory).Latest(id);

    public Process LaunchGame(string id)
    {
        if (new GameRepository(factory).GetById(id) is null || GetSessionStatus(id) is not null)
            throw new InvalidOperationException("游戏不存在或已在运行。");
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "VniteGameCache.Wrapper.exe"))
        {
            WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, CreateNoWindow = true
        };
        foreach (var arg in new[] { "--frontend", "standalone", "--game-id", id, "--db-path", factory.DatabasePath,
            "--log-dir", VgcSettingsStore.ResolveLogRoot() }) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new IOException("无法启动 Wrapper。");
    }

    public bool StopSession(WrapperRuntimeSession expected)
    {
        if (!OperatingSystem.IsWindows() || GetSessionStatus(expected.GameId) != expected ||
            !Guid.TryParse(expected.SessionId, out var request)) return false;
        if (!EventWaitHandle.TryOpenExisting(SessionSignal.Name(request), out var signal)) return false;
        using (signal) return signal.Set();
    }

    public static async Task<(int ExitCode, string Detail)> PrepareGameAsync(string id, CancellationToken cancellation)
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
}
