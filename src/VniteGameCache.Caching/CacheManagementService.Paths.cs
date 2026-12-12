namespace VniteGameCache.Caching;

public sealed partial class CacheManagementService
{
    private static (long FileCount, long TotalBytes) DirectoryStats(string root)
    {
        long fileCount = 0;
        long totalBytes = 0;
        if (!Directory.Exists(root)) return (0, 0);
        foreach (var file in EnumerateFilesWithoutReparsePoints(root))
        {
            var info = new FileInfo(file);
            fileCount++;
            totalBytes += info.Length;
        }

        return (fileCount, totalBytes);
    }

    private static IEnumerable<string> EnumerateFilesWithoutReparsePoints(string root)
    {
        if (!Directory.Exists(root) || IsReparsePoint(root)) yield break;
        var directories = new Stack<string>();
        directories.Push(root);
        while (directories.Count > 0)
        {
            var current = directories.Pop();
            string[] childDirectories;
            string[] files;
            try
            {
                childDirectories = Directory.EnumerateDirectories(current).ToArray();
                files = Directory.EnumerateFiles(current).ToArray();
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                if (!IsReparsePoint(file))
                {
                    yield return file;
                }
            }

            foreach (var directory in childDirectories)
            {
                if (!IsReparsePoint(directory))
                {
                    directories.Push(directory);
                }
            }
        }
    }

    private static IEnumerable<string> EnumerateDirectoriesWithoutReparsePoints(string root)
    {
        if (!Directory.Exists(root) || IsReparsePoint(root)) yield break;
        var directories = new Stack<string>();
        directories.Push(root);
        while (directories.Count > 0)
        {
            string[] childDirectories;
            try
            {
                childDirectories = Directory.EnumerateDirectories(directories.Pop()).ToArray();
            }
            catch
            {
                continue;
            }

            foreach (var directory in childDirectories)
            {
                if (IsReparsePoint(directory)) continue;
                yield return directory;
                directories.Push(directory);
            }
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return true;
        }
    }

    private static void EnsureSafeManagedDirectoryTarget(string path, string label)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new CacheException(CacheResultStatus.InvalidCachePath, $"{label}_empty", $"{label} is empty.");
        }

        var fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = Path.GetPathRoot(fullPath)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(root) || fullPath.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new CacheException(CacheResultStatus.InvalidCachePath, $"{label}_is_drive_root", $"{label} must not be a drive or share root: {path}");
        }

        if (IsReparsePoint(fullPath))
        {
            throw new CacheException(CacheResultStatus.InvalidCachePath, $"{label}_reparse_point", $"{label} must not be a reparse point: {path}");
        }
    }

    private static bool IsSafeManagedDirectoryTarget(string path)
    {
        try
        {
            EnsureSafeManagedDirectoryTarget(path, "path");
            return true;
        }
        catch
        {
            return false;
        }
    }
}
