using System.Diagnostics;
using System.Text.Json;
using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.LibraryImport;
using VniteGameCache.Persistence;

namespace VniteGameCache.Agent;

public static class ArchiveCachePreparer
{
    private const string ReadyFileName = ".vgc-archive-ready.json";
    private sealed record ReadyMarker(string ArchivePath, long SizeBytes, DateTimeOffset LastWriteUtc,
        string ExecutableRelativePath, long? PrepareDurationMs = null);

    public static Task<CacheResult> PrepareAsync(GameRecord game, ArchiveSourceRecord source,
        long minimumFreeSpaceBytes, CancellationToken cancellationToken = default, Guid? requestId = null, bool rebuild = false,
        LaunchPolicy launchPolicy = LaunchPolicy.FastLaunch) =>
        PrepareWithProgressAsync(game, source, minimumFreeSpaceBytes,
            requestId is { } id ? new ArchiveProgressSnapshot(VgcSettingsStore.ResolveLogRoot(), id) : null,
            ExtractAsync, cancellationToken, rebuild, launchPolicy: launchPolicy);

    internal static async Task<CacheResult> PrepareWithProgressAsync(GameRecord game, ArchiveSourceRecord source,
        long minimumFreeSpaceBytes, ArchiveProgressSnapshot? progress,
        Func<ProcessStartInfo, Action<int?>, CancellationToken, Task> extract, CancellationToken cancellationToken, bool rebuild = false,
        Action<string, string>? move = null, LaunchPolicy launchPolicy = LaunchPolicy.FastLaunch)
    {
        try
        {
            var result = await PrepareCoreAsync(game, source, minimumFreeSpaceBytes, progress, extract, cancellationToken, rebuild, move ?? Directory.Move, launchPolicy);
            if (result.Status != CacheResultStatus.CacheAlreadyReady)
            {
                progress?.Report(result.Status switch
                {
                    CacheResultStatus.Success => "ready",
                    CacheResultStatus.Cancelled => "cancelled",
                    _ => "failed"
                });
            }
            return result;
        }
        catch (OperationCanceledException)
        {
            progress?.Report("cancelled");
            throw;
        }
        catch
        {
            progress?.Report("failed");
            throw;
        }
    }

    private static async Task<CacheResult> PrepareCoreAsync(GameRecord game, ArchiveSourceRecord source,
        long minimumFreeSpaceBytes, ArchiveProgressSnapshot? progress,
        Func<ProcessStartInfo, Action<int?>, CancellationToken, Task> extract, CancellationToken cancellationToken, bool rebuild, Action<string, string> move,
        LaunchPolicy launchPolicy = LaunchPolicy.FastLaunch)
    {
        var prepareWatch = Stopwatch.StartNew();
        var cacheRoot = Path.GetFullPath(game.CacheRoot);
        var archivePath = Path.GetFullPath(source.ArchivePath);
        var executable = Path.GetFullPath(Path.Combine(cacheRoot, source.ExecutableRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!IsChildOf(executable, cacheRoot) || string.Equals(cacheRoot, Path.GetPathRoot(cacheRoot), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(cacheRoot, Path.GetDirectoryName(archivePath), StringComparison.OrdinalIgnoreCase) ||
            IsChildOf(archivePath, cacheRoot))
        {
            return Failure(game.GameId, "invalid_archive_cache_path", "Archive cache path is unsafe.");
        }

        var parent = Path.GetDirectoryName(cacheRoot)!;
        var backup = cacheRoot + ".vgc-archive-previous";
        var lockFile = TranslationAssets.SafePath(parent, Path.GetFileName(backup) + ".lock");
        if (lockFile is null || archivePath.Equals(lockFile, StringComparison.OrdinalIgnoreCase) ||
            IsChildOf(archivePath, backup))
            return Failure(game.GameId, "invalid_archive_cache_path", "Archive replacement path is unsafe.");
        if (Directory.Exists(parent) && !CacheStaging.IsUnlinkedDirectory(parent) ||
            Directory.Exists(cacheRoot) && !CacheStaging.IsUnlinkedDirectory(cacheRoot) ||
            Directory.Exists(backup) && !CacheStaging.IsUnlinkedDirectory(backup))
            return Failure(game.GameId, "invalid_archive_cache_path", "Archive cache path contains a link.");

        Directory.CreateDirectory(parent);
        using var replacementLease = new FileStream(lockFile, FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        if (Directory.Exists(backup))
        {
            if (!Directory.Exists(cacheRoot)) Directory.Move(backup, cacheRoot);
            else if (File.Exists(Path.Combine(cacheRoot, ReadyFileName))) DeletePrevious(backup);
            else return Failure(game.GameId, "archive_replacement_requires_review", "Previous cache was retained for recovery.");
        }

        var markerPath = Path.Combine(cacheRoot, ReadyFileName);
        if (!rebuild && File.Exists(markerPath) && File.Exists(executable))
        {
            try
            {
                var marker = JsonSerializer.Deserialize<ReadyMarker>(await File.ReadAllTextAsync(markerPath, cancellationToken));
                if (marker is not null && string.Equals(marker.ArchivePath, archivePath, StringComparison.OrdinalIgnoreCase) &&
                    marker.ExecutableRelativePath == source.ExecutableRelativePath)
                {
                    if (launchPolicy == LaunchPolicy.OfflineLaunch &&
                        game.CacheStatus == CacheStatus.Ready &&
                        game.SourceRevision == game.CacheRevision)
                    {
                        return new CacheResult(CacheResultStatus.CacheAlreadyReady, game.GameId, false, null, null,
                            null, null, executable, Path.GetDirectoryName(executable)) { OfflineLaunch = true };
                    }

                    if (launchPolicy == LaunchPolicy.StrictLaunch && !File.Exists(archivePath))
                    {
                        return Failure(game.GameId, "archive_unavailable", "Archive source is unavailable.");
                    }

                    var sourceMatches = launchPolicy == LaunchPolicy.StrictLaunch
                        ? MatchesSource(archivePath, marker)
                        : !File.Exists(archivePath) || MatchesSource(archivePath, marker);
                    if (sourceMatches)
                    {
                        return new CacheResult(CacheResultStatus.CacheAlreadyReady, game.GameId, false, null, null,
                            null, null, executable, Path.GetDirectoryName(executable));
                    }
                }
            }
            catch (JsonException) { }
        }

        progress?.Report("checking");
        if (!rebuild && Directory.Exists(cacheRoot) && Directory.EnumerateFileSystemEntries(cacheRoot).Any())
        {
            return Failure(game.GameId, "archive_cache_requires_review",
                "An existing cache contains data. Automatic replacement is blocked to protect saves and mods.");
        }
        if (!File.Exists(archivePath)) return Failure(game.GameId, "archive_unavailable", "Archive source is unavailable.");
        var archiveInfo = new FileInfo(archivePath);
        if (archiveInfo.Length != source.ArchiveSizeBytes || archiveInfo.LastWriteTimeUtc != source.ArchiveLastWriteUtc.UtcDateTime)
        {
            return Failure(game.GameId, "archive_changed", "Archive changed since import; preview it again before extraction.");
        }

        var sevenZip = Environment.GetEnvironmentVariable("VGC_7ZIP_PATH") ?? @"C:\Program Files\7-Zip\7z.exe";
        var preview = await ArchivePreview.ReadAsync(archivePath, sevenZip, cancellationToken);
        if (!preview.Supported || !preview.ExecutableCandidates.Contains(source.ExecutableRelativePath, StringComparer.OrdinalIgnoreCase) ||
            preview.FileCount != source.FileCount || preview.ExpandedBytes != source.ExpandedBytes)
        {
            return Failure(game.GameId, "archive_preview_mismatch", "Archive preview failed or no longer matches its import record.");
        }

        var drive = new DriveInfo(Path.GetPathRoot(cacheRoot)!);
        if (source.ExpandedBytes > long.MaxValue - Math.Max(0, minimumFreeSpaceBytes))
            return Failure(game.GameId, "archive_size_invalid", "Archive expanded size is too large.");
        var required = source.ExpandedBytes + Math.Max(0, minimumFreeSpaceBytes);
        if (drive.AvailableFreeSpace < required)
        {
            return Failure(game.GameId, "insufficient_space", "Not enough free space for staged extraction.");
        }

        var stage = Path.Combine(parent, CacheStaging.ArchivePrefix + Guid.NewGuid().ToString("N"));
        try
        {
            using var lease = CacheStaging.HoldArchiveLease(stage);
            Directory.CreateDirectory(stage);
            var start = new ProcessStartInfo(sevenZip)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add("x");
            start.ArgumentList.Add("-y");
            start.ArgumentList.Add("-bso0");
            start.ArgumentList.Add("-bsp1");
            start.ArgumentList.Add("-bse2");
            start.ArgumentList.Add("-o" + stage);
            start.ArgumentList.Add(archivePath);
            progress?.Report("extracting");
            await extract(start, percent => progress?.Report("extracting", percent), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            progress?.Report("verifying");
            long actualBytes = 0;
            var members = new List<ArchiveCacheMember>();
            var directories = new Stack<string>();
            directories.Push(stage);
            while (directories.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var path in Directory.EnumerateFileSystemEntries(directories.Pop()))
                {
                    var attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Archive extracted a linked entry.");
                    if ((attributes & FileAttributes.Directory) != 0) { directories.Push(path); continue; }
                    var file = new FileInfo(path);
                    members.Add(new(Path.GetRelativePath(stage, path), file.Length, file.LastWriteTimeUtc));
                    actualBytes = checked(actualBytes + file.Length);
                    if (members.Count > source.FileCount || actualBytes > source.ExpandedBytes)
                        throw new IOException("Archive extraction exceeded its preview.");
                }
            }
            if (members.Count != source.FileCount || actualBytes != source.ExpandedBytes ||
                !File.Exists(Path.Combine(stage, source.ExecutableRelativePath.Replace('/', Path.DirectorySeparatorChar))))
                throw new IOException("Extracted files do not match the preview or the selected executable is missing.");
            if (!MatchesSource(archivePath, new ReadyMarker(archivePath, archiveInfo.Length,
                    archiveInfo.LastWriteTimeUtc, source.ExecutableRelativePath)))
                throw new IOException("Archive changed during extraction.");

            var marker = new ReadyMarker(archivePath, archiveInfo.Length, archiveInfo.LastWriteTimeUtc,
                source.ExecutableRelativePath, prepareWatch.ElapsedMilliseconds);
            await File.WriteAllTextAsync(Path.Combine(stage, ReadyFileName), JsonSerializer.Serialize(marker), cancellationToken);
            var stagedGame = game with { CacheRoot = stage };
            TranslationAssets.CaptureArchiveBaseline(stagedGame, source, members, cancellationToken, preview.MemberFingerprint);
            var translations = TranslationAssets.Default();
            if (Directory.Exists(cacheRoot) && Directory.EnumerateFileSystemEntries(cacheRoot).Any())
            {
                if (!rebuild) throw new IOException("archive_cache_changed_during_extraction");
                if (TranslationAssets.ReadArchiveFingerprint(game, source) != TranslationAssets.ReadArchiveFingerprint(stagedGame, source))
                    throw new IOException("archive_rebuild_version_conflict");
                if (TranslationAssets.ArchiveUserData(game, source, stage).Any(path => !TranslationAssets.IsTranslationMember(path)))
                    throw new IOException("archive_rebuild_requires_user_data_review");
                translations.Protect(game, [], archiveSource: true, archive: source,
                    sideRoot: Environment.GetEnvironmentVariable("VGC_TRANSLATION_SIDE_ROOT"),
                    sourceRoots: [source.ArchivePath]);
            }

            var notice = translations.Restore(stagedGame, [], sourceArchive: source);
            cancellationToken.ThrowIfCancellationRequested();
            if (Directory.Exists(cacheRoot)) move(cacheRoot, backup);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                move(stage, cacheRoot);
            }
            catch
            {
                if (Directory.Exists(backup) && !Directory.Exists(cacheRoot)) Directory.Move(backup, cacheRoot);
                throw;
            }

            DeletePrevious(backup);
            return new CacheResult(CacheResultStatus.Success, game.GameId, false, null, null,
                null, null, executable, Path.GetDirectoryName(executable)) { TranslationNotice = notice };
        }
        catch (OperationCanceledException)
        {
            return Failure(game.GameId, "cancelled", "Archive extraction was cancelled.", CacheResultStatus.Cancelled);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OverflowException or JsonException or ArgumentException)
        {
            return Failure(game.GameId, "archive_extraction_failed", error.Message);
        }
        finally
        {
            try
            {
                CacheStaging.Delete(stage);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Archive staging cleanup deferred: {error.Message}");
            }
        }
    }

    private static void DeletePrevious(string backup)
    {
        if (!Directory.Exists(backup)) return;
        try
        {
            if (CacheStaging.DeleteUnlinkedTree(backup) is null)
            {
                Console.Error.WriteLine($"Previous archive cache retained (unsafe or linked): {backup}");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Previous archive cache retained: {error.Message}");
        }
    }

    private static async Task ExtractAsync(ProcessStartInfo start, Action<int?> report, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("Unable to start 7-Zip.");
        var output = SevenZipProgress.ReadAsync(process.StandardOutput, report);
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync(CancellationToken.None);
            }

            await Task.WhenAll(output, error);
            throw;
        }

        await output;
        var errorText = await error;
        if (process.ExitCode != 0) throw new IOException($"7-Zip extraction failed ({process.ExitCode}): {errorText.Trim()}");
    }

    private static bool MatchesSource(string archivePath, ReadyMarker marker)
    {
        var info = new FileInfo(archivePath);
        return info.Length == marker.SizeBytes && info.LastWriteTimeUtc == marker.LastWriteUtc.UtcDateTime;
    }

    private static bool IsChildOf(string path, string root) =>
        path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private static CacheResult Failure(string gameId, string code, string message,
        CacheResultStatus status = CacheResultStatus.VerificationFailed) =>
        new(status, gameId, false, code, message, null, null, null, null);
}
