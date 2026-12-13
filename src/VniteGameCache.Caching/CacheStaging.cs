namespace VniteGameCache.Caching;

public static class CacheStaging
{
    public const string ArchivePrefix = ".vgc-archive-stage-";
    private const string CopyPrefix = ".vgc-stage-";

    public static bool IsStageName(string name)
    {
        foreach (var prefix in new[] { ArchivePrefix, CopyPrefix })
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParseExact(name[prefix.Length..], "N", out _))
            {
                return true;
            }
        }

        return false;
    }

    public static FileStream HoldArchiveLease(string stage) =>
        new(LeasePath(stage), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);

    private static string LeasePath(string stage) => stage + ".lease";

    internal static bool HasSiblingLease(string cacheRoot)
    {
        var parent = Path.GetDirectoryName(cacheRoot);
        return parent is not null && Directory.Exists(parent) &&
            Directory.EnumerateFiles(parent, ".vgc-*.lease", SearchOption.TopDirectoryOnly)
                .Any(path => IsStageName(Path.GetFileNameWithoutExtension(path)));
    }

    public static bool IsUnlinkedDirectory(string path)
    {
        if (!Directory.Exists(path)) return false;
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
        {
            if ((File.GetAttributes(directory.FullName) & FileAttributes.ReparsePoint) != 0) return false;
        }

        return true;
    }

    // Inspect the entire tree before changing attributes, including when an extractor left a linked entry.
    public static long? Delete(string stage, DateTime? expiredBeforeUtc = null)
    {
        if (!IsStageName(Path.GetFileName(stage))) return null;
        if (expiredBeforeUtc is not null && HasLease(stage)) return null;
        var deleted = DeleteUnlinkedTree(stage, expiredBeforeUtc, () => expiredBeforeUtc is not null && HasLease(stage));
        return deleted;
    }

    public static long? DeleteUnlinkedTree(string path, DateTime? expiredBeforeUtc = null, Func<bool>? shouldAbort = null)
    {
        if (!IsUnlinkedDirectory(path)) return null;

        var pending = new Stack<string>();
        var files = new List<string>();
        pending.Push(path);
        long size = 0;
        while (pending.TryPop(out var directory))
        {
            if (expiredBeforeUtc is { } cutoff && Directory.GetLastWriteTimeUtc(directory) >= cutoff) return null;
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) return null;
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pending.Push(entry);
                    continue;
                }

                var info = new FileInfo(entry);
                if (expiredBeforeUtc is { } fileCutoff && info.LastWriteTimeUtc >= fileCutoff) return null;
                files.Add(entry);
                size += info.Length;
            }
        }

        if (shouldAbort?.Invoke() == true) return null;

        foreach (var file in files)
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReparsePoint) != 0) return null;
            if ((attributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
        }

        Directory.Delete(path, recursive: true);
        return size;
    }

    private static bool HasLease(string stage)
    {
        try
        {
            _ = File.GetAttributes(LeasePath(stage));
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }
}
