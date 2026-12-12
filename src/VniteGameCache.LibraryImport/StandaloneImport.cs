using VniteGameCache.Persistence;

namespace VniteGameCache.LibraryImport;

public static class StandaloneImport
{
    public static GameRecord AddDirectory(SqliteConnectionFactory factory, string root, string executable, string cacheBase)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        executable = Path.GetFullPath(executable);
        var name = Path.GetFileName(root);
        var id = CandidateIds.GameIdFromSourceRoot(root);
        var cache = Path.GetFullPath(CacheRootBuilder.Build(cacheBase, name, id));
        static bool Within(string child, string parent) => child.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
            child.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        if (name.Length == 0 || !Within(executable, root) || !File.Exists(executable) ||
            !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            Within(cache, root) || Within(root, cache) || Path.Exists(cache))
            throw new IOException("主程序须在源目录中，且新缓存目录须独立、未占用。");
        foreach (var path in new[] { executable, cache })
            for (string? part = path; part != null; part = Path.GetDirectoryName(part))
                if (Path.Exists(part) && File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("路径包含重解析点。");
        var games = new GameRepository(factory);
        if (games.List().Any(g => CandidateIds.GameIdFromSourceRoot(g.SourceRoot) == id ||
            Within(root, g.CacheRoot) || Within(cache, g.SourceRoot) || Within(g.SourceRoot, cache)))
            throw new IOException("源已登记或与已有游戏目录重叠。");
        var working = Path.GetDirectoryName(executable)!;
        var game = new GameRecord
        {
            GameId = id, DisplayName = name, SourceRoot = root, CacheRoot = cache,
            ExecutablePath = executable, WorkingDirectory = working,
            ExecutableRelativePath = Path.GetRelativePath(root, executable),
            WorkingDirectoryRelativePath = Path.GetRelativePath(root, working),
            CreatedUtc = DateTimeOffset.UtcNow, UpdatedUtc = DateTimeOffset.UtcNow
        };
        games.Create(game);
        return game;
    }
}
