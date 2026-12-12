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
        long minimumFreeSpaceBytes, CancellationToken cancellationToken = default, Guid? requestId = null) =>
        PrepareWithProgressAsync(game, source, minimumFreeSpaceBytes,
            requestId is { } id ? new ArchiveProgressSnapshot(VgcSettingsStore.ResolveLogRoot(), id) : null,
            ExtractAsync, cancellationToken);

    internal static async Task<CacheResult> PrepareWithProgressAsync(GameRecord game, ArchiveSourceRecord source,
        long minimumFreeSpaceBytes, ArchiveProgressSnapshot? progress,
        Func<ProcessStartInfo, Action<int?>, CancellationToken, Task> extract, CancellationToken cancellationToken)
    {
        try
        {
            var result = await PrepareCoreAsync(game, source, minimumFreeSpaceBytes, progress, extract, cancellationToken);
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
        Func<ProcessStartInfo, Action<int?>, CancellationToken, Task> extract, CancellationToken cancellationToken)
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

        var markerPath = Path.Combine(cacheRoot, ReadyFileName);
        if (File.Exists(markerPath) && File.Exists(executable))
        {
            try
            {
                var marker = JsonSerializer.Deserialize<ReadyMarker>(await File.ReadAllTextAsync(markerPath, cancellationToken));
                if (marker is not null && string.Equals(marker.ArchivePath, archivePath, StringComparison.OrdinalIgnoreCase) &&
                    marker.ExecutableRelativePath == source.ExecutableRelativePath &&
                    (!File.Exists(archivePath) || MatchesSource(archivePath, marker)))
                {
                    return new CacheResult(CacheResultStatus.CacheAlreadyReady, game.GameId, false, null, null,
                        null, null, executable, Path.GetDirectoryName(executable));
                }
            }
            catch (JsonException) { }
        }

        progress?.Report("checking");
        if (Directory.Exists(cacheRoot) && Directory.EnumerateFileSystemEntries(cacheRoot).Any())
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

        var parent = Path.GetDirectoryName(cacheRoot)!;
        Directory.CreateDirectory(parent);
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
            var actualFiles = 0;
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
                    actualFiles++;
                    actualBytes = checked(actualBytes + new FileInfo(path).Length);
                    if (actualFiles > source.FileCount || actualBytes > source.ExpandedBytes)
                        throw new IOException("Archive extraction exceeded its preview.");
                }
            }
            if (actualFiles != source.FileCount || actualBytes != source.ExpandedBytes ||
                !File.Exists(Path.Combine(stage, source.ExecutableRelativePath.Replace('/', Path.DirectorySeparatorChar))))
                throw new IOException("Extracted files do not match the preview or the selected executable is missing.");
            if (!MatchesSource(archivePath, new ReadyMarker(archivePath, archiveInfo.Length,
                    archiveInfo.LastWriteTimeUtc, source.ExecutableRelativePath)))
                throw new IOException("Archive changed during extraction.");

            var marker = new ReadyMarker(archivePath, archiveInfo.Length, archiveInfo.LastWriteTimeUtc,
                source.ExecutableRelativePath, prepareWatch.ElapsedMilliseconds);
            await File.WriteAllTextAsync(Path.Combine(stage, ReadyFileName), JsonSerializer.Serialize(marker), cancellationToken);
            if (Directory.Exists(cacheRoot))
            {
                TranslationAssets.Default().Protect(game, [], archiveSource: true);
                Directory.Delete(cacheRoot);
            }
            Directory.Move(stage, cacheRoot);
            return new CacheResult(CacheResultStatus.Success, game.GameId, false, null, null,
                null, null, executable, Path.GetDirectoryName(executable));
        }
        catch (OperationCanceledException)
        {
            return Failure(game.GameId, "cancelled", "Archive extraction was cancelled.", CacheResultStatus.Cancelled);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OverflowException)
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
