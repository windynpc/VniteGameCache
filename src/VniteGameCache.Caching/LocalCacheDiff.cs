using System.Security.Cryptography;
using System.Text.Json;
using VniteGameCache.Persistence;

namespace VniteGameCache.Caching;

public sealed record LocalDifference(string RelativePath, string Kind, string Change, long SizeBytes, DateTime ModifiedUtc);
public sealed record LocalAudit(string? SourceFingerprint, IReadOnlyList<LocalDifference> Items, bool SkippedLinks)
{
    public bool SkippedIndexedFiles { get; init; }
    public bool HasUnverified => SourceFingerprint == null || SkippedIndexedFiles || SkippedLinks || Items.Any(i => i.Change == "Unknown");
    public bool HasPatches => Items.Any(i => i.Kind == "LocalPatchOrMod");
}

public sealed class LocalCacheDiff(SqliteConnectionFactory factory)
{
    internal sealed record Original(long Size, long Stamp, string? Full, string? Quick, FileRole Role, bool Archive = false);
    internal sealed record Baseline(string? Fingerprint, Dictionary<string, Original> Files);
    internal static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal GameRecord Game(string id) => new GameRepository(factory).GetById(id) ?? throw new IOException("game_not_found");
    public LocalAudit Scan(string gameId) => Scan(Game(gameId));

    public static void EnsureLocalDatabase(string database)
    {
        foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
            SaveRadar.EnsureLocalUnlinked(database + suffix);
    }

    internal static string Relative(string value)
    {
        var path = value.Replace('\\', '/');
        foreach (var part in path.Split('/'))
        {
            var stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                stem is "CON" or "AUX" or "NUL" or "PRN" ||
                stem.Length == 4 && (stem[..3] is "COM" or "LPT") && char.IsDigit(stem[3]))
                throw new IOException("unsafe_patch_path");
        }
        return path;
    }

    internal static string Under(string root, string relative)
    {
        var path = Path.GetFullPath(Relative(relative), root);
        SaveRadar.EnsureLocalUnlinked(path);
        return path;
    }

    internal static void Separate(string left, string right)
    {
        if (string.IsNullOrWhiteSpace(right)) return;
        var a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)) + Path.DirectorySeparatorChar;
        var b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)) + Path.DirectorySeparatorChar;
        if (a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase))
            throw new IOException("patch_root_overlap");
    }

    internal Baseline Load(GameRecord game)
    {
        Separate(game.CacheRoot, game.SourceRoot);
        SaveRadar.EnsureLocalUnlinked(game.CacheRoot);
        if (Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(game.CacheRoot)) == null)
            throw new IOException("unsafe_cache_root");
        var files = new Dictionary<string, Original>(Names);
        var archive = new ArchiveSourceRepository(factory).GetByGameId(game.GameId);
        string? version = null;
        if (archive != null)
        {
            var document = TranslationAssets.ReadDocument(game, archive);
            if (document == null) return new(null, files);
            version = document.Fingerprint;
            var assets = document.Assets.ToDictionary(a => Relative(a.RelativePath), Names);
            foreach (var member in document.Members)
            {
                var path = Relative(member.RelativePath);
                assets.Remove(path, out var asset);
                if (asset != null && asset.OriginalSize != member.Size) throw new IOException("archive_baseline_invalid");
                if (member.Size < 0) throw new IOException("archive_baseline_invalid");
                files.Add(path, new(member.Size, asset == null ? member.LastWriteUtc.Ticks : 0, asset?.OriginalSHA256, null, FileRole.ImmutableGameData, Archive: true));
            }
            if (assets.Count != 0) throw new IOException("archive_baseline_invalid");
        }
        else
        {
            foreach (var row in new FileEntryRepository(factory).ListByGame(game.GameId))
            {
                if (row.SourceRevision != game.SourceRevision || row.SizeBytes < 0) return new(null, new(Names));
                files.Add(Relative(row.RelativePath), new(row.SizeBytes, row.ModifiedUtc.UtcTicks, row.FullHash, row.QuickHash, row.FileRole));
            }
        }
        var fingerprint = files.Count == 0 ? null : Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            game.GameId, game.SourceRoot, game.SourceRevision, version, Files = files.OrderBy(f => f.Key, Names)
        })));
        return new(fingerprint, files);
    }

    internal static bool IsDigest(string? hash) => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit);
    internal static string? Compare(FileInfo file, Original original)
    {
        if (file.Length != original.Size) return "Modified";
        if (original.Full == null && original.Quick == null)
        {
            if (original.Archive) return file.LastWriteTimeUtc.Ticks != original.Stamp ? "Modified" : "Unknown";
            // CommitFullScan leaves both hashes NULL. Robocopy preserves the source timestamp.
            if (original.Stamp <= 0) return "Unknown";
            return Math.Abs(file.LastWriteTimeUtc.Ticks - original.Stamp) <= 2 * TimeSpan.TicksPerSecond ? null : "Modified";
        }
        var full = IsDigest(original.Full);
        var quick = IsDigest(original.Quick);
        if (!full && !quick) return "Unknown";
        var actual = TranslationAssets.Hash(file.FullName);
        if (full && !Names.Equals(actual, original.Full) || quick && !Names.Equals(actual, original.Quick)) return "Modified";
        return original.Full != null && !full || original.Quick != null && !quick ? "Unknown" : null;
    }

    internal static string Kind(string relative, bool overwrite, FileRole? role = null)
    {
        var parts = relative.Split('/');
        var name = parts[^1];
        var dirs = parts.SkipLast(1);
        if (role == FileRole.Save || Names.Equals(name, "persistent") || dirs.Any(d => SaveRadar.Common.Contains(d, Names)) ||
            new[] { ".sav", ".save", ".rpgsave", ".rmmzsave", ".rvdata2", ".rxdata", ".lsd" }.Contains(Path.GetExtension(name), Names))
            return "Save";
        if (TranslationAssets.IsTranslationMember(name) || Names.Equals(name, "A翻译.json") || Names.Equals(name, "翻译文件.json") ||
            (parts.Length > 1 && Names.Equals(parts[^2], "output") && Names.Equals(Path.GetExtension(name), ".json")))
            return "Translation";
        return overwrite || role == FileRole.Mod || dirs.Any(d => new[] { "patch", "patches", "mod", "mods" }.Contains(d, Names))
            ? "LocalPatchOrMod" : "OtherAdded";
    }

    internal LocalAudit Scan(GameRecord game)
    {
        var baseline = Load(game);
        var result = new List<LocalDifference>();
        var links = false;
        var current = game.CacheRevision > 0 && game.CacheRevision == game.SourceRevision;
        var skippedIndexed = false;
        var pending = new Stack<DirectoryInfo>();
        if (Directory.Exists(game.CacheRoot)) pending.Push(new(game.CacheRoot));
        else return new(null, [], false);
        while (pending.TryPop(out var directory))
        {
            SaveRadar.EnsureLocalUnlinked(directory.FullName);
            foreach (var item in directory.EnumerateFileSystemInfos())
            {
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0) { links = true; continue; }
                if (Noise(item.Name)) continue;
                if (item is DirectoryInfo child) { pending.Push(child); continue; }
                var file = (FileInfo)item;
                var path = Relative(Path.GetRelativePath(game.CacheRoot, file.FullName));
                baseline.Files.TryGetValue(path, out var original);
                // A partial copy or an older revision is not evidence of a local overwrite.
                if (!current && original is { Archive: false })
                {
                    skippedIndexed = true;
                    continue;
                }
                var change = original != null ? Compare(file, original) : baseline.Fingerprint == null ? "Unknown" : "Added";
                if (change == null) continue;
                var kind = Kind(path, change == "Modified", original?.Role);
                if (kind == "OtherAdded" && change == "Unknown") kind = "Unverified";
                result.Add(new(path, kind, change, file.Length, file.LastWriteTimeUtc));
            }
        }
        return new(baseline.Fingerprint, result.OrderBy(i => i.RelativePath, Names).ToArray(), links)
            { SkippedIndexedFiles = skippedIndexed };
    }

    internal static bool Noise(string name) =>
        new[] { ".vgc-cache-ready.json", ".vgc-archive-ready.json", TranslationAssets.ArchiveBaselineFile,
            "logs", "log", "tmp", "temp", "desktop.ini", "Thumbs.db" }.Contains(name, Names) ||
        new[] { ".log", ".tmp", ".temp", ".dmp" }.Contains(Path.GetExtension(name), Names);
}
