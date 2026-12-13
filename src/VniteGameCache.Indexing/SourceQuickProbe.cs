using System.IO.Enumeration;
using VniteGameCache.Persistence;

namespace VniteGameCache.Indexing;

public enum SourceQuickProbeStatus
{
    Unchanged,
    Changed,
    Unavailable,
    InsufficientBaseline
}

public sealed record SourceQuickProbeResult(
    SourceQuickProbeStatus Status,
    string Reason,
    string? RelativePath = null);

public sealed class SourceQuickProbe
{
    private const int MaxSentinelFiles = 96;
    private const int MaxShallowDirectories = 64;
    private const int MaxProbeConcurrency = 4;
    private static readonly TimeSpan TimestampTolerance = TimeSpan.FromSeconds(2);

    public SourceQuickProbeResult Probe(
        GameRecord game,
        IReadOnlyList<FileEntryRecord> files,
        IReadOnlyList<DirectoryFingerprintRecord> directories)
    {
        if (!Directory.Exists(game.SourceRoot))
        {
            return new SourceQuickProbeResult(SourceQuickProbeStatus.Unavailable, "source_unavailable");
        }

        if (files.Count == 0 || directories.Count == 0)
        {
            return new SourceQuickProbeResult(SourceQuickProbeStatus.InsufficientBaseline, "source_probe_baseline_missing");
        }

        var sentinelFiles = SelectSentinelFiles(files);
        var sentinelOutcome = ProbeParallel(sentinelFiles, file =>
        {
            var relativePath = NormalizeRelativePath(file.RelativePath);
            var absolutePath = ResolveUnderRoot(game.SourceRoot, relativePath);
            if (!File.Exists(absolutePath))
            {
                return new SourceQuickProbeResult(SourceQuickProbeStatus.Changed, "source_file_missing", relativePath);
            }

            var info = new FileInfo(absolutePath);
            if (info.Length != file.SizeBytes)
            {
                return new SourceQuickProbeResult(SourceQuickProbeStatus.Changed, "source_file_size_changed", relativePath);
            }

            var modifiedUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
            if ((modifiedUtc - file.ModifiedUtc).Duration() > TimestampTolerance)
            {
                return new SourceQuickProbeResult(SourceQuickProbeStatus.Changed, "source_file_time_changed", relativePath);
            }

            return null;
        });
        if (sentinelOutcome is not null)
        {
            return sentinelOutcome;
        }

        var shallowDirectories = SelectShallowDirectories(directories);
        var directoryOutcome = ProbeParallel(shallowDirectories, directory =>
        {
            var relativePath = NormalizeRelativePath(directory.RelativePath);
            var absolutePath = ResolveUnderRoot(game.SourceRoot, relativePath);
            if (!Directory.Exists(absolutePath))
            {
                return new SourceQuickProbeResult(SourceQuickProbeStatus.Changed, "source_directory_missing", relativePath);
            }

            var (directFileCount, directDirectoryCount) = CountDirectEntries(absolutePath);
            if (directFileCount != directory.DirectFileCount || directDirectoryCount != directory.DirectDirectoryCount)
            {
                return new SourceQuickProbeResult(SourceQuickProbeStatus.Changed, "source_directory_shape_changed", relativePath);
            }

            return null;
        });
        if (directoryOutcome is not null)
        {
            return directoryOutcome;
        }

        return new SourceQuickProbeResult(SourceQuickProbeStatus.Unchanged, "source_probe_unchanged");
    }

    private static SourceQuickProbeResult? ProbeParallel<T>(
        IReadOnlyList<T> items,
        Func<T, SourceQuickProbeResult?> check)
    {
        if (items.Count == 0) return null;
        SourceQuickProbeResult? firstOutcome = null;
        Parallel.ForEach(items, new ParallelOptions { MaxDegreeOfParallelism = MaxProbeConcurrency }, (item, state) =>
        {
            if (Volatile.Read(ref firstOutcome) is not null)
            {
                state.Stop();
                return;
            }

            SourceQuickProbeResult? outcome;
            try
            {
                outcome = check(item);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                outcome = new SourceQuickProbeResult(SourceQuickProbeStatus.Unavailable, "source_probe_unavailable");
            }

            if (outcome is not null)
            {
                Interlocked.CompareExchange(ref firstOutcome, outcome, null);
                state.Stop();
            }
        });
        return firstOutcome;
    }

    public static (long DirectFileCount, long DirectDirectoryCount) CountDirectEntries(string absolutePath)
    {
        long directFileCount = 0;
        long directDirectoryCount = 0;
        var enumerable = new FileSystemEnumerable<bool>(
            absolutePath,
            (ref FileSystemEntry entry) => entry.IsDirectory,
            new EnumerationOptions
            {
                RecurseSubdirectories = false,
                AttributesToSkip = 0,
                IgnoreInaccessible = false
            });
        foreach (var isDirectory in enumerable)
        {
            if (isDirectory) directDirectoryCount++;
            else directFileCount++;
        }

        return (directFileCount, directDirectoryCount);
    }

    private static IReadOnlyList<FileEntryRecord> SelectSentinelFiles(IReadOnlyList<FileEntryRecord> files)
    {
        var selected = files
            .Where(file => file.FileRole == FileRole.Executable)
            .Concat(files.Where(file => file.FileRole != FileRole.Excluded).OrderByDescending(file => file.ModifiedUtc).Take(48))
            .Concat(files.Where(file => file.FileRole != FileRole.Excluded).OrderByDescending(file => file.SizeBytes).Take(32))
            .Concat(files
                .Where(file => file.FileRole != FileRole.Excluded)
                .GroupBy(file => TopLevelSegment(file.RelativePath), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.OrderByDescending(file => file.ModifiedUtc).First())
                .Take(32))
            .GroupBy(file => NormalizeRelativePath(file.RelativePath), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .Take(MaxSentinelFiles)
            .ToList();
        return selected;
    }

    private static IReadOnlyList<DirectoryFingerprintRecord> SelectShallowDirectories(
        IReadOnlyList<DirectoryFingerprintRecord> directories) =>
        directories
            .Where(directory => RelativeDepth(directory.RelativePath) <= 1)
            .OrderBy(directory => RelativeDepth(directory.RelativePath))
            .ThenBy(directory => directory.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Take(MaxShallowDirectories)
            .ToList();

    private static string ResolveUnderRoot(string root, string relativePath)
    {
        var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var candidate = Path.GetFullPath(Path.Combine(normalizedRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!candidate.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase) &&
            !candidate.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException($"Source probe path escapes source root: {relativePath}");
        }

        return candidate;
    }

    private static string NormalizeRelativePath(string path) =>
        path.Replace('\\', '/').Trim('/');

    private static string TopLevelSegment(string path)
    {
        var normalized = NormalizeRelativePath(path);
        var separator = normalized.IndexOf('/');
        return separator < 0 ? string.Empty : normalized[..separator];
    }

    private static int RelativeDepth(string path)
    {
        var normalized = NormalizeRelativePath(path);
        return string.IsNullOrEmpty(normalized) ? 0 : normalized.Count(character => character == '/') + 1;
    }
}
