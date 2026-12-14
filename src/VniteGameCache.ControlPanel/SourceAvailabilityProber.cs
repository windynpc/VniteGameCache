using System.Collections.Concurrent;

namespace VniteGameCache.ControlPanel;

internal sealed record SourceProbeResult(
    bool Probed,
    bool RootReachable,
    bool SourceExists,
    bool ExecutableExists,
    string? RootKey);

internal sealed class SourceAvailabilityProber
{
    private readonly Func<string, bool> _directoryExists;
    private readonly Func<string, bool> _fileExists;
    private readonly ConcurrentDictionary<string, Lazy<bool>> _rootReachability = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, Lazy<bool>> _directories = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<bool>> _files = new(StringComparer.OrdinalIgnoreCase);

    private static Lazy<bool> Cached(ConcurrentDictionary<string, Lazy<bool>> cache, string path, Func<string, bool> probe) =>
        cache.GetOrAdd(path, static (key, check) => new Lazy<bool>(() => SafeCheck(check, key)), probe);

    public SourceAvailabilityProber(
        Func<string, bool>? directoryExists = null,
        Func<string, bool>? fileExists = null)
    {
        _directoryExists = directoryExists ?? Directory.Exists;
        _fileExists = fileExists ?? File.Exists;
    }

    public static string? ExtractShareOrDriveRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var trimmed = path.Trim().Replace('/', '\\');
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var body = trimmed[2..];
            var parts = body.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                return $@"\\{parts[0]}\{parts[1]}";
            }

            return null;
        }

        if (trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return $"{char.ToUpperInvariant(trimmed[0])}:\\";
        }

        try
        {
            var root = Path.GetPathRoot(trimmed);
            return string.IsNullOrWhiteSpace(root) ? null : root;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public bool IsRootReachable(string? path, out string? rootKey)
    {
        rootKey = ExtractShareOrDriveRoot(path);
        if (string.IsNullOrWhiteSpace(rootKey))
        {
            return false;
        }

        var lazy = _rootReachability.GetOrAdd(rootKey, Cached(_directories, rootKey, _directoryExists));
        return lazy.Value;
    }

    public SourceProbeResult ProbeDirectorySource(string? sourceRoot, string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(sourceRoot))
        {
            return new SourceProbeResult(Probed: true, RootReachable: false, SourceExists: false, ExecutableExists: false, RootKey: null);
        }

        if (!IsRootReachable(sourceRoot, out var rootKey))
        {
            return new SourceProbeResult(Probed: true, RootReachable: false, SourceExists: false, ExecutableExists: false, RootKey: rootKey);
        }

        var sourceExists = Cached(_directories, sourceRoot, _directoryExists).Value;
        var executableExists = sourceExists && !string.IsNullOrWhiteSpace(executablePath) && Cached(_files, executablePath, _fileExists).Value;
        return new SourceProbeResult(Probed: true, RootReachable: true, SourceExists: sourceExists, ExecutableExists: executableExists, RootKey: rootKey);
    }

    public SourceProbeResult ProbeArchiveSource(string? archivePath)
    {
        if (string.IsNullOrWhiteSpace(archivePath))
        {
            return new SourceProbeResult(Probed: true, RootReachable: false, SourceExists: false, ExecutableExists: false, RootKey: null);
        }

        if (!IsRootReachable(archivePath, out var rootKey))
        {
            return new SourceProbeResult(Probed: true, RootReachable: false, SourceExists: false, ExecutableExists: false, RootKey: rootKey);
        }

        var archiveExists = Cached(_files, archivePath, _fileExists).Value;
        return new SourceProbeResult(Probed: true, RootReachable: true, SourceExists: archiveExists, ExecutableExists: true, RootKey: rootKey);
    }

    public (int ReachableRoots, int UnreachableRoots) GetRootSummary()
    {
        var reachable = 0;
        var unreachable = 0;
        foreach (var entry in _rootReachability.Values)
        {
            if (!entry.IsValueCreated) continue;
            if (entry.Value) reachable++;
            else unreachable++;
        }

        return (reachable, unreachable);
    }

    private static bool SafeCheck(Func<string, bool> probe, string path)
    {
        try
        {
            return probe(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
