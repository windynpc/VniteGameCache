namespace VniteGameCache.Contracts;

public static class SafePath
{
    public static string NormalizeFullPath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public static string? TryNormalizeRelative(string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) return null;
        var parts = relative.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(part => part is "." or ".." || part.Contains(':'))) return null;
        return string.Join('/', parts);
    }

    public static string? TryResolveUnderRoot(string rootPath, string? relative)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) return null;
        var cleanRelative = TryNormalizeRelative(relative);
        if (cleanRelative is null) return null;

        var fullRoot = NormalizeFullPath(rootPath);
        if (Directory.Exists(fullRoot) && (File.GetAttributes(fullRoot) & FileAttributes.ReparsePoint) != 0)
        {
            return null;
        }

        var fullTarget = Path.GetFullPath(Path.Combine(fullRoot, cleanRelative.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = fullRoot + Path.DirectorySeparatorChar;
        if (!fullTarget.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var current = fullRoot;
        foreach (var segment in cleanRelative.Split('/'))
        {
            current = Path.Combine(current, segment);
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                return null;
            }
        }

        return fullTarget;
    }
}
