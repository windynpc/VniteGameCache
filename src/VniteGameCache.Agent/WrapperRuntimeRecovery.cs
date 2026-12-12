using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using VniteGameCache.Persistence;

namespace VniteGameCache.Agent;

public enum WrapperProcessState { Running, Stopped, Unknown }

public static class WrapperRuntimeRecovery
{
    public static bool TryRecover(
        WrapperRuntimeRepository repository,
        WrapperRuntimeSession session,
        Func<WrapperRuntimeSession, WrapperProcessState> probe)
    {
        return probe(session) == WrapperProcessState.Stopped && repository.Complete(session, externallyStopped: true);
    }

    internal static WrapperProcessState Probe(WrapperRuntimeSession session)
    {
        var recorded = ProbeRecordedProcess(session);
        if (recorded != WrapperProcessState.Stopped) return recorded;
        if (!OperatingSystem.IsWindows()) return WrapperProcessState.Unknown;

        var startInfo = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command",
            """$ErrorActionPreference='Stop'; $items=@(Get-CimInstance Win32_Process -Filter "Name='VniteGameCache.Wrapper.exe' OR Name='VGC.Launcher.exe' OR Name='dotnet.exe'" | Select-Object Name, CommandLine, ExecutablePath); ConvertTo-Json -InputObject $items -Compress"""
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            using var query = Process.Start(startInfo);
            if (query is null) return WrapperProcessState.Unknown;
            var output = query.StandardOutput.ReadToEndAsync();
            if (!query.WaitForExit(5000))
            {
                query.Kill();
                return WrapperProcessState.Unknown;
            }
            if (query.ExitCode != 0) return WrapperProcessState.Unknown;
            using var document = JsonDocument.Parse(output.GetAwaiter().GetResult());
            var pattern = $@"(?:^|\s)""?--game-id(?:=|\s+)[""']?\{{?{Regex.Escape(session.GameId)}\}}?[""']?(?:\s|$)";
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.GetProperty("Name").GetString()?.Equals("VGC.Launcher.exe", StringComparison.OrdinalIgnoreCase) == true)
                {
                    var image = item.GetProperty("ExecutablePath").GetString();
                    if (string.IsNullOrWhiteSpace(image)) return WrapperProcessState.Unknown;
                    if (string.Equals(Path.GetFileName(Path.GetDirectoryName(image)), session.GameId, StringComparison.OrdinalIgnoreCase))
                        return WrapperProcessState.Running;
                    continue;
                }
                var commandLine = item.GetProperty("CommandLine").GetString();
                if (string.IsNullOrWhiteSpace(commandLine)) return WrapperProcessState.Unknown;
                if (commandLine.Contains("VniteGameCache.Wrapper", StringComparison.OrdinalIgnoreCase) &&
                    Regex.IsMatch(commandLine, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                {
                    return WrapperProcessState.Running;
                }
            }
            return WrapperProcessState.Stopped;
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or IOException or JsonException or KeyNotFoundException)
        {
            return WrapperProcessState.Unknown;
        }
    }

    private static WrapperProcessState ProbeRecordedProcess(WrapperRuntimeSession session)
    {
        try
        {
            using var process = Process.GetProcessById(session.WrapperPid);
            if (process.HasExited) return WrapperProcessState.Stopped;
            return process.StartTime.ToUniversalTime() == session.WrapperStartedUtc.UtcDateTime
                ? WrapperProcessState.Running : WrapperProcessState.Stopped;
        }
        catch (ArgumentException)
        {
            return WrapperProcessState.Stopped;
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return WrapperProcessState.Unknown;
        }
    }
}
