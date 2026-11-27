using VniteGameCache.Persistence;

namespace VniteGameCache.LibraryImport;

public enum DirectoryToZipCandidateStatus
{
    Ready,
    NeedsReview,
    Blocked
}

public sealed record DirectoryToZipMigrationOptions(
    IReadOnlyList<string> SourceRoots,
    string OutputRoot,
    long MinimumFreeSpaceBytes = 0,
    bool IncludeRegisteredGamesOnly = false);

public sealed record DirectoryToZipCandidate(
    string SourceDirectory,
    string FolderName,
    string ProposedArchivePath,
    string ProposedGameId,
    string? ExistingGameId,
    bool AlreadyArchiveBacked,
    bool ExistingCacheNonEmpty,
    int FileCount,
    long SourceBytes,
    long EstimatedArchiveBytes,
    bool HasReparsePoints,
    bool HasDetectedMutableData,
    DirectoryToZipCandidateStatus Status,
    IReadOnlyList<string> Conflicts,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> ReversibilityNotes);

public sealed record DirectoryToZipMigrationPreviewResult(
    string OutputRoot,
    bool OutputRootExists,
    bool OutputRootOverlapsSource,
    long? OutputDriveAvailableBytes,
    long TotalSourceBytes,
    long EstimatedRequiredBytes,
    bool? OutputSpaceSufficient,
    int ReadyCount,
    int NeedsReviewCount,
    int BlockedCount,
    IReadOnlyList<DirectoryToZipCandidate> Candidates,
    IReadOnlyList<string> GlobalWarnings);

public sealed class DirectoryToZipMigrationPreviewService(
    GameRepository? games = null,
    ArchiveSourceRepository? archiveSources = null)
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly HashSet<string> MutableDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "save", "saves", "savedata", "savegames", "userdata", "user_data", "config", "configs"
    };

    public DirectoryToZipMigrationPreviewResult Preview(DirectoryToZipMigrationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.OutputRoot))
        {
            throw new ArgumentException("OutputRoot is required.", nameof(options));
        }

        var normalizedOutputRoot = NormalizePath(options.OutputRoot);
        var outputRootExists = Directory.Exists(normalizedOutputRoot);
        var globalWarnings = new List<string>();
        var normalizedRoots = options.SourceRoots
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(NormalizePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!outputRootExists)
        {
            globalWarnings.Add("Output directory does not exist yet; dry-run did not create it.");
        }

        var outputOverlapsSource = normalizedRoots.Any(root =>
            PathsOverlap(normalizedOutputRoot, root));
        if (outputOverlapsSource)
        {
            globalWarnings.Add("Output root overlaps a source root; choose a dedicated output directory to avoid recursive archiving and preserve originals.");
        }

        var existingGames = games?.List() ?? [];
        var existingBySource = new Dictionary<string, GameRecord>(StringComparer.OrdinalIgnoreCase);
        var existingById = new Dictionary<string, GameRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in existingGames)
        {
            existingById[game.GameId] = game;
            if (!string.IsNullOrWhiteSpace(game.SourceRoot))
            {
                existingBySource[NormalizePath(game.SourceRoot)] = game;
            }
        }

        var archiveByGameId = (archiveSources?.List() ?? [])
            .ToDictionary(item => item.GameId, StringComparer.OrdinalIgnoreCase);

        var sourceDirectories = CollectCandidateDirectories(
            normalizedRoots,
            normalizedOutputRoot,
            existingGames,
            options.IncludeRegisteredGamesOnly,
            globalWarnings);

        var proposedArchiveCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var proposedPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in sourceDirectories)
        {
            var folderName = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var archivePath = Path.Combine(normalizedOutputRoot, folderName + ".zip");
            proposedPaths[dir] = archivePath;
            proposedArchiveCounts[archivePath] = proposedArchiveCounts.GetValueOrDefault(archivePath) + 1;
        }

        var candidates = new List<DirectoryToZipCandidate>();
        long totalSourceBytes = 0;

        foreach (var dir in sourceDirectories)
        {
            var folderName = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var archivePath = proposedPaths[dir];
            var proposedGameId = CandidateIds.GameIdFromSourceRoot(archivePath);
            existingBySource.TryGetValue(dir, out var existingGame);
            var alreadyArchive = existingGame is not null && archiveByGameId.ContainsKey(existingGame.GameId);
            var existingCacheNonEmpty = existingGame is not null &&
                !string.IsNullOrWhiteSpace(existingGame.CacheRoot) &&
                Directory.Exists(existingGame.CacheRoot) &&
                Directory.EnumerateFileSystemEntries(existingGame.CacheRoot).Any();

            var conflicts = new List<string>();
            var warnings = new List<string>();
            var reversibilityNotes = new List<string>
            {
                "Read-only preview: no ZIP created and no source directory modified.",
                "Migration must keep the original NAS directory intact until ZIP integrity and launch checks pass."
            };

            if (outputOverlapsSource || PathsOverlap(normalizedOutputRoot, dir))
            {
                conflicts.Add("Output root overlaps this source directory.");
            }

            if (!IsSafeArchiveBaseName(folderName))
            {
                conflicts.Add($"Folder name '{folderName}' is unsafe or reserved as a Windows ZIP filename.");
            }

            if (File.Exists(archivePath) || Directory.Exists(archivePath))
            {
                conflicts.Add($"Target archive already exists: {archivePath}");
            }

            if (proposedArchiveCounts.GetValueOrDefault(archivePath) > 1)
            {
                conflicts.Add($"Multiple source directories map to the same archive path: {archivePath}");
            }

            if (existingById.TryGetValue(proposedGameId, out var conflictingGame) &&
                !string.Equals(conflictingGame.GameId, existingGame?.GameId, StringComparison.OrdinalIgnoreCase))
            {
                conflicts.Add($"Proposed archive GameId {proposedGameId} conflicts with existing game '{conflictingGame.DisplayName}'.");
            }

            if (alreadyArchive)
            {
                conflicts.Add("Game is already backed by an archive_sources record.");
            }

            var scan = ScanDirectoryReadOnly(dir);
            totalSourceBytes = SafeAdd(totalSourceBytes, scan.TotalBytes);

            if (scan.InaccessibleEntries > 0)
            {
                conflicts.Add($"Encountered {scan.InaccessibleEntries} inaccessible entries while scanning source directory.");
            }

            if (scan.FileCount == 0)
            {
                conflicts.Add("Source directory contains no regular files.");
            }

            if (scan.HasReparsePoints)
            {
                warnings.Add("Source directory contains reparse points (symlink/junction); they were not followed and require manual review.");
            }

            if (scan.HasMutableData)
            {
                warnings.Add("Detected potential save/config directories inside source; verify save protection before switching to archive mode.");
                reversibilityNotes.Add("Back up detected save/config data before clearing any existing cache or switching launch source.");
            }

            if (existingCacheNonEmpty)
            {
                warnings.Add("Existing SSD cache is non-empty; archive import will not overwrite a non-empty cache automatically.");
                reversibilityNotes.Add("Existing SSD cache remains untouched until explicitly cleared to Quarantine.");
            }

            var status = conflicts.Count > 0
                ? DirectoryToZipCandidateStatus.Blocked
                : warnings.Count > 0
                    ? DirectoryToZipCandidateStatus.NeedsReview
                    : DirectoryToZipCandidateStatus.Ready;

            candidates.Add(new DirectoryToZipCandidate(
                SourceDirectory: dir,
                FolderName: folderName,
                ProposedArchivePath: archivePath,
                ProposedGameId: proposedGameId,
                ExistingGameId: existingGame?.GameId,
                AlreadyArchiveBacked: alreadyArchive,
                ExistingCacheNonEmpty: existingCacheNonEmpty,
                FileCount: scan.FileCount,
                SourceBytes: scan.TotalBytes,
                EstimatedArchiveBytes: scan.TotalBytes,
                HasReparsePoints: scan.HasReparsePoints,
                HasDetectedMutableData: scan.HasMutableData,
                Status: status,
                Conflicts: conflicts,
                Warnings: warnings,
                ReversibilityNotes: reversibilityNotes));
        }

        var availableBytes = TryGetAvailableFreeSpace(normalizedOutputRoot);
        var estimatedRequired = SafeAdd(totalSourceBytes, Math.Max(0, options.MinimumFreeSpaceBytes));
        bool? spaceSufficient = availableBytes.HasValue
            ? availableBytes.Value >= estimatedRequired
            : null;
        if (spaceSufficient == false)
        {
            globalWarnings.Add(
                $"Insufficient free space on output volume: available {availableBytes} bytes, estimated required {estimatedRequired} bytes (including reserve).");
        }
        else if (!availableBytes.HasValue)
        {
            globalWarnings.Add("Unable to query available free space for output root (for example, unmounted or UNC path without local drive info).");
        }

        return new DirectoryToZipMigrationPreviewResult(
            OutputRoot: normalizedOutputRoot,
            OutputRootExists: outputRootExists,
            OutputRootOverlapsSource: outputOverlapsSource,
            OutputDriveAvailableBytes: availableBytes,
            TotalSourceBytes: totalSourceBytes,
            EstimatedRequiredBytes: estimatedRequired,
            OutputSpaceSufficient: spaceSufficient,
            ReadyCount: candidates.Count(item => item.Status == DirectoryToZipCandidateStatus.Ready),
            NeedsReviewCount: candidates.Count(item => item.Status == DirectoryToZipCandidateStatus.NeedsReview),
            BlockedCount: candidates.Count(item => item.Status == DirectoryToZipCandidateStatus.Blocked),
            Candidates: candidates,
            GlobalWarnings: globalWarnings);
    }

    private static List<string> CollectCandidateDirectories(
        IReadOnlyList<string> sourceRoots,
        string normalizedOutputRoot,
        IReadOnlyList<GameRecord> existingGames,
        bool includeRegisteredGamesOnly,
        List<string> globalWarnings)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (includeRegisteredGamesOnly)
        {
            foreach (var game in existingGames)
            {
                if (string.IsNullOrWhiteSpace(game.SourceRoot) || !Directory.Exists(game.SourceRoot))
                {
                    continue;
                }

                var normalized = NormalizePath(game.SourceRoot);
                if (sourceRoots.Count > 0 && !sourceRoots.Any(root => IsChildOrEqual(normalized, root)))
                {
                    continue;
                }

                if (seen.Add(normalized))
                {
                    results.Add(normalized);
                }
            }

            results.Sort(StringComparer.OrdinalIgnoreCase);
            return results;
        }

        foreach (var root in sourceRoots)
        {
            if (!Directory.Exists(root))
            {
                globalWarnings.Add($"Source root does not exist: {root}");
                continue;
            }

            foreach (var child in Directory.EnumerateDirectories(root))
            {
                var normalized = NormalizePath(child);
                if (string.Equals(normalized, normalizedOutputRoot, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (seen.Add(normalized))
                {
                    results.Add(normalized);
                }
            }
        }

        results.Sort(StringComparer.OrdinalIgnoreCase);
        return results;
    }

    private sealed record DirectoryScanStats(
        int FileCount,
        long TotalBytes,
        bool HasReparsePoints,
        bool HasMutableData,
        int InaccessibleEntries);

    private static DirectoryScanStats ScanDirectoryReadOnly(string rootDirectory)
    {
        var fileCount = 0;
        long totalBytes = 0;
        var hasReparsePoints = false;
        var hasMutableData = false;
        var inaccessible = 0;

        var stack = new Stack<string>();
        stack.Push(rootDirectory);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(current);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                inaccessible++;
                continue;
            }

            foreach (var entry in entries)
            {
                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(entry);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    inaccessible++;
                    continue;
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    hasReparsePoints = true;
                    continue;
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    var name = Path.GetFileName(entry);
                    if (MutableDirectoryNames.Contains(name))
                    {
                        hasMutableData = true;
                    }

                    stack.Push(entry);
                    continue;
                }

                try
                {
                    var length = new FileInfo(entry).Length;
                    fileCount++;
                    totalBytes = SafeAdd(totalBytes, length);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    inaccessible++;
                }
            }
        }

        return new DirectoryScanStats(fileCount, totalBytes, hasReparsePoints, hasMutableData, inaccessible);
    }

    private static bool IsSafeArchiveBaseName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.EndsWith(' ') || name.EndsWith('.'))
        {
            return false;
        }

        var stem = name.Split('.')[0];
        if (ReservedNames.Contains(stem))
        {
            return false;
        }

        return name.IndexOfAny(['<', '>', ':', '"', '/', '\\', '|', '?', '*', '\0']) < 0;
    }

    private static long? TryGetAvailableFreeSpace(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrWhiteSpace(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return null;
            }

            var drive = new DriveInfo(root);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string NormalizePath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool PathsOverlap(string a, string b) =>
        IsChildOrEqual(a, b) || IsChildOrEqual(b, a);

    private static bool IsChildOrEqual(string path, string root)
    {
        if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefix = root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static long SafeAdd(long left, long right) =>
        right > long.MaxValue - left ? long.MaxValue : left + right;
}
