using System.Diagnostics;
using System.Text;
using System.Text.Json;
using VniteGameCache.Contracts;

namespace VniteGameCache.Launching;

public static partial class WrapperRunner
{
    private static Process StartGameProcess(
        LaunchRequest request,
        ResolvedLaunchPlan launchPlan,
        string cacheExecutablePath,
        string cacheWorkingDirectory,
        string sourceExecutablePath,
        string sourceWorkingDirectory,
        GameProcessJob? processJob)
    {
        var originalScript = TryReadOriginalScript(request.Arguments);
        if (launchPlan.UseOriginalScript && originalScript is { Count: > 0 })
        {
            var scriptProcess = StartOriginalScript(originalScript, cacheExecutablePath, cacheWorkingDirectory, sourceExecutablePath, sourceWorkingDirectory);
            AssignToJobOrStop(scriptProcess, processJob);
            return scriptProcess;
        }

        var primaryArguments = launchPlan.UseRequestArguments
            ? request.Arguments.Where(argument => !IsOriginalScriptMarker(argument)).ToArray()
            : launchPlan.PrimaryProcess.Arguments;
        var startInfo = CreateStartInfo(launchPlan.PrimaryProcess, primaryArguments, request.Environment);
        var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Process.Start returned null");
        AssignToJobOrStop(process, processJob);
        foreach (var secondaryProcess in launchPlan.SecondaryProcesses)
        {
            using var secondary = Process.Start(CreateStartInfo(secondaryProcess, secondaryProcess.Arguments, request.Environment))
                                  ?? throw new InvalidOperationException($"Process.Start returned null for {secondaryProcess.FileName}");
            AssignToJobOrStop(secondary, processJob);
        }

        return process;
    }

    private static void AssignToJobOrStop(Process process, GameProcessJob? processJob)
    {
        if (processJob is null || process.HasExited) return;
        try
        {
            processJob.Assign(process);
        }
        catch
        {
            if (process.HasExited) return;
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.Dispose();
            throw;
        }
    }

    private static ProcessStartInfo CreateStartInfo(
        LaunchProcessSpec processSpec,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environment)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = processSpec.FileName,
            WorkingDirectory = processSpec.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = processSpec.CreateNoWindow
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var item in environment)
        {
            startInfo.Environment[item.Key] = item.Value;
        }

        return startInfo;
    }

    private static void ValidateLaunchPlan(ResolvedLaunchPlan launchPlan)
    {
        var processes = new[] { launchPlan.PrimaryProcess }.Concat(launchPlan.SecondaryProcesses);
        foreach (var process in processes)
        {
            if (!File.Exists(process.FileName))
            {
                throw new LaunchPreferenceException("launch_component_missing", $"启动组件不存在：{process.FileName}");
            }

            if (!Directory.Exists(process.WorkingDirectory))
            {
                throw new LaunchPreferenceException("launch_working_directory_missing", $"启动工作目录不存在：{process.WorkingDirectory}");
            }
        }

        if (!File.Exists(launchPlan.TrackedExecutablePath))
        {
            throw new LaunchPreferenceException("tracked_executable_missing", $"需要追踪的缓存游戏程序不存在：{launchPlan.TrackedExecutablePath}");
        }
    }

    private static IReadOnlyList<string>? TryReadOriginalScript(IReadOnlyList<string> arguments)
    {
        const string prefix = "__VGC_ORIGINAL_SCRIPT_B64=";
        var marker = arguments.FirstOrDefault(argument => argument.StartsWith(prefix, StringComparison.Ordinal));
        if (marker is null)
        {
            return null;
        }

        var bytes = Convert.FromBase64String(marker[prefix.Length..]);
        return JsonSerializer.Deserialize<IReadOnlyList<string>>(Encoding.UTF8.GetString(bytes));
    }

    private static bool IsOriginalScriptMarker(string argument)
    {
        return argument.StartsWith("__VGC_ORIGINAL_SCRIPT_B64=", StringComparison.Ordinal);
    }

    private static Process StartOriginalScript(
        IReadOnlyList<string> originalCommands,
        string cacheExecutablePath,
        string cacheWorkingDirectory,
        string sourceExecutablePath,
        string sourceWorkingDirectory)
    {
        var commands = originalCommands
            .Select(command => RewriteCommand(command, sourceExecutablePath, cacheExecutablePath, sourceWorkingDirectory, cacheWorkingDirectory))
            .Where(command => !string.IsNullOrWhiteSpace(command))
            .ToArray();
        if (commands.Length == 0)
        {
            throw new InvalidOperationException("Original script command is empty.");
        }

        var commandLine = string.Join(" && ", new[]
        {
            "chcp 65001>nul",
            $"cd /d \"{cacheWorkingDirectory}\""
        }.Concat(commands));
        var startInfo = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            WorkingDirectory = cacheWorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add(commandLine);
        return Process.Start(startInfo) ?? throw new InvalidOperationException("Process.Start returned null");
    }

    private static string RewriteCommand(
        string command,
        string sourceExecutablePath,
        string cacheExecutablePath,
        string sourceWorkingDirectory,
        string cacheWorkingDirectory)
    {
        return command
            .Replace(sourceExecutablePath, cacheExecutablePath, StringComparison.OrdinalIgnoreCase)
            .Replace(sourceWorkingDirectory, cacheWorkingDirectory, StringComparison.OrdinalIgnoreCase);
    }
}
