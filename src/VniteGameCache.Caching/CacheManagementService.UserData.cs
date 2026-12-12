using VniteGameCache.Persistence;

namespace VniteGameCache.Caching;

public sealed partial class CacheManagementService
{
    private IReadOnlyList<string> DetectProtectedUserData(GameRecord game)
    {
        var paths = new List<string>();
        paths.AddRange(DetectUserData(game.CacheRoot, protectConfigFiles));
        foreach (var profile in new SaveProfileRepository(factory).ListByGame(game.GameId).Where(profile => profile.IsEnabled))
        {
            if ((Directory.Exists(profile.ResolvedPath) || File.Exists(profile.ResolvedPath)) &&
                IsSubPathOf(profile.ResolvedPath, game.CacheRoot))
            {
                paths.Add(profile.ResolvedPath);
            }
        }

        var archive = new ArchiveSourceRepository(factory).GetByGameId(game.GameId);
        paths.AddRange(archive is null ? DetectManifestExternalPaths(game) : TranslationAssets.ArchiveUserData(game, archive));
        return CollapseNestedPaths(paths);
    }

    private IReadOnlyList<string> DetectManifestExternalPaths(GameRecord game)
    {
        if (!Directory.Exists(game.CacheRoot)) return [];
        var manifestPaths = new HashSet<string>(
            new FileEntryRepository(factory).ListByGame(game.GameId)
                .Select(entry => NormalizeRelativePath(entry.RelativePath)),
            StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var file in EnumerateFilesWithoutReparsePoints(game.CacheRoot))
        {
            var relative = NormalizeRelativePath(Path.GetRelativePath(game.CacheRoot, file));
            if (!manifestPaths.Contains(relative))
            {
                result.Add(file);
            }
        }

        return result;
    }

    private static (long FileCount, long TotalBytes) CopyProtectedUserData(string cacheRoot, string protectedRoot,
        IReadOnlyList<string> protectedPaths, HashSet<string> translationPaths)
    {
        Directory.CreateDirectory(protectedRoot);
        foreach (var sourcePath in protectedPaths)
        {
            var relativePath = Path.GetRelativePath(cacheRoot, sourcePath);
            if (relativePath.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relativePath))
            {
                throw new CacheException(CacheResultStatus.InvalidCachePath, "protected_path_outside_cache", $"Protected path is outside cache root: {sourcePath}");
            }

            var destinationPath = Path.Combine(protectedRoot, relativePath);
            if (Directory.Exists(sourcePath))
            {
                if (IsReparsePoint(sourcePath))
                {
                    throw new CacheException(CacheResultStatus.InvalidCachePath, "protected_path_reparse_point", $"Protected path is a reparse point: {sourcePath}");
                }
                CopyDirectory(sourcePath, destinationPath, file => !translationPaths.Contains(file));
            }
            else if (File.Exists(sourcePath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
                File.Copy(sourcePath, destinationPath, overwrite: true);
            }
        }

        return DirectoryStats(protectedRoot);
    }

    private static void CopyDirectory(string sourceRoot, string destinationRoot, Func<string, bool> include)
    {
        Directory.CreateDirectory(destinationRoot);
        foreach (var directory in EnumerateDirectoriesWithoutReparsePoints(sourceRoot))
        {
            Directory.CreateDirectory(Path.Combine(destinationRoot, Path.GetRelativePath(sourceRoot, directory)));
        }

        foreach (var file in EnumerateFilesWithoutReparsePoints(sourceRoot).Where(include))
        {
            var destination = Path.Combine(destinationRoot, Path.GetRelativePath(sourceRoot, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }

    private static IReadOnlyList<string> DetectUserData(string cacheRoot, bool includeConfigData)
    {
        if (!Directory.Exists(cacheRoot)) return [];
        var detected = new List<string>();
        foreach (var hint in SaveDataPathHints.Concat(includeConfigData ? ConfigDataPathHints : []))
        {
            var path = Path.Combine(cacheRoot, hint.Replace('/', Path.DirectorySeparatorChar));
            if (Directory.Exists(path) || File.Exists(path))
            {
                detected.Add(path);
            }
        }

        return detected;
    }

    private static IReadOnlyList<string> CollapseNestedPaths(IEnumerable<string> paths)
    {
        var ordered = paths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path.Length)
            .ToList();
        var result = new List<string>();
        foreach (var path in ordered)
        {
            if (!result.Any(parent => IsSubPathOf(path, parent) || path.Equals(parent, StringComparison.OrdinalIgnoreCase)))
            {
                result.Add(path);
            }
        }

        return result;
    }

    private static bool IsSubPathOf(string path, string root)
    {
        var fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeRelativePath(string path) => path.Replace('\\', '/').TrimStart('/');
}
