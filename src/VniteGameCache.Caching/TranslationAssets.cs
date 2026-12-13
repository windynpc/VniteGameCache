using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.Caching;

public sealed record TranslationAsset(string RelativePath, string Sha256, long SizeBytes);
public sealed record TranslationAssetManifest(string GameId, string SourceFingerprint, long SourceRevision, DateTimeOffset ArchivedUtc,
    IReadOnlyList<TranslationAsset> Assets);

public sealed partial class TranslationAssets(string root)
{
    private static readonly string[] Names = ["ManualTransFile.json", "TrsData.bin", "MTool挂载翻译.txt"];
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true };
    public static TranslationAssets Default() => new(Path.Combine(
        VniteGameCache.Contracts.VgcPaths.DataRoot, "translation-assets"));

    internal static bool ContainsLocalOnlyTranslations(string directoryPath, GameRecord? game, ArchiveSourceRecord? archive = null)
    {
        if (!Directory.Exists(directoryPath)) return false;
        var rootInfo = new DirectoryInfo(directoryPath);
        if ((rootInfo.Attributes & FileAttributes.ReparsePoint) != 0) return true;
        var baseline = archive != null && game != null
            ? ReadBaseline(game with { CacheRoot = directoryPath }, archive) : null;

        var pending = new Stack<string>();
        pending.Push(directoryPath);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            IEnumerable<string> subDirs;
            IEnumerable<string> files;
            try
            {
                subDirs = Directory.EnumerateDirectories(current);
                files = Directory.EnumerateFiles(current);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return true;
            }

            foreach (var dir in subDirs)
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0)
                {
                    pending.Push(dir);
                }
            }

            foreach (var file in files)
            {
                var fileName = Path.GetFileName(file);
                if (!Names.Any(name => string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                if (archive != null)
                {
                    var member = NormalizeMember(Path.GetRelativePath(directoryPath, file));
                    if (baseline == null || !baseline.TryGetValue(member, out var original) ||
                        original.OriginalSHA256 != Hash(file)) return true;
                    continue;
                }
                if (game is null || string.IsNullOrWhiteSpace(game.SourceRoot) || !Directory.Exists(game.SourceRoot))
                {
                    return true;
                }

                var relative = Path.GetRelativePath(directoryPath, file).Replace('\\', '/');
                var sourceFile = SafePath(game.SourceRoot, relative);
                if (sourceFile is null || !File.Exists(sourceFile))
                {
                    return true;
                }

                try
                {
                    if (!string.Equals(Hash(file), Hash(sourceFile), StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return true;
                }
            }
        }

        return false;
    }

    public void Protect(GameRecord game, IReadOnlyList<FileEntryRecord> index, bool archiveSource = false,
        string? sideRoot = null, IReadOnlyList<string>? sourceRoots = null, ArchiveSourceRecord? archive = null)
    {
        var changed = InspectProtection(game, index, archiveSource, sideRoot: null, sourceRoots, archive);
        if (changed.Count == 0) return;
        var version = archive is null ? Fingerprint(game, index) : ReadArchiveFingerprint(game, archive)
            ?? throw new IOException("translation_source_baseline_unavailable");
        var manifest = new TranslationAssetManifest(game.GameId, version, game.SourceRevision, DateTimeOffset.UtcNow, changed);
        var gameRoot = GameRoot(root, game.GameId);
        var existing = ReadLatest(gameRoot);
        var destination = existing is not null && existing.Value.Manifest.SourceFingerprint == version &&
            existing.Value.Manifest.Assets.SequenceEqual(changed) && Verified(existing.Value.Path, changed)
            ? existing.Value.Path : Publish(game.CacheRoot, gameRoot, manifest);
        if (!string.IsNullOrWhiteSpace(sideRoot))
        {
            var targetGameRoot = ValidateSideRoot(game, sideRoot, sourceRoots);
            if (ReadLatest(targetGameRoot) is not { } remote ||
                remote.Manifest.SourceFingerprint != version || !remote.Manifest.Assets.SequenceEqual(changed) ||
                !Verified(remote.Path, changed))
                Publish(Path.Combine(destination, "files"), targetGameRoot, manifest);
        }
    }

    internal IReadOnlyList<TranslationAsset> InspectProtection(GameRecord game, IReadOnlyList<FileEntryRecord> index,
        bool archiveSource, string? sideRoot, IReadOnlyList<string>? sourceRoots, ArchiveSourceRecord? archive = null)
    {
        var baseline = archive is null ? null : ReadBaseline(game, archive);
        if (archive is not null && baseline is null)
            throw new IOException("translation_source_baseline_unavailable");
        var candidates = (archive is null ? CandidatePaths(game) : ArchiveTranslationPaths(game)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(relative => (Relative: relative, Path: SafePath(game.CacheRoot, relative)))
            .Where(item => (item.Path ?? (baseline is null ? null : throw new IOException("translation_cache_link"))) is { } path && File.Exists(path)).ToArray();
        if (candidates.Length == 0) return [];
        if (baseline is null && (archiveSource || !Directory.Exists(game.SourceRoot)))
            throw new IOException("translation_source_baseline_unavailable");

        var changed = new List<TranslationAsset>();
        foreach (var (relative, cached) in candidates)
        {
            var hash = Hash(cached!);
            var size = new FileInfo(cached!).Length;
            if (baseline is null)
            {
                var source = SafePath(game.SourceRoot, relative) ?? throw new IOException("translation_source_link");
                if (File.Exists(source) && Hash(source) == hash) continue;
            }
            else if (baseline.TryGetValue(NormalizeMember(relative), out var original) &&
                     original.OriginalSize == size && original.OriginalSHA256 == hash) continue;
            changed.Add(new TranslationAsset(relative, hash, size));
        }
        if (changed.Count == 0) return [];
        if (baseline is null && (index.Count == 0 || game.CacheRevision != game.SourceRevision))
            throw new IOException("translation_source_version_unavailable");

        var gameRoot = GameRoot(root, game.GameId);
        EnsureOutside(gameRoot, [game.CacheRoot, game.SourceRoot, .. sourceRoots ?? []]);
        _ = ReadLatest(gameRoot);
        if (!string.IsNullOrWhiteSpace(sideRoot))
        {
            _ = ReadLatest(ValidateSideRoot(game, sideRoot, sourceRoots));
        }
        return changed;
    }

    private string ValidateSideRoot(GameRecord game, string sideRoot, IReadOnlyList<string>? sourceRoots)
    {
        EnsureOutside(sideRoot, [game.CacheRoot, game.SourceRoot, root, .. sourceRoots ?? []]);
        var marker = SafePath(sideRoot, ".vgc-translation-backup-root");
        if (marker is null || !File.Exists(marker)) throw new IOException("translation_side_root_not_provisioned");
        return GameRoot(Path.Combine(sideRoot, "vgc-translation-assets"), game.GameId);
    }

    public string? Restore(GameRecord game, IReadOnlyList<FileEntryRecord> index, Func<bool>? sourceMatchesIndex = null, ArchiveSourceRecord? sourceArchive = null)
    {
        try
        {
            var archive = ReadLatest(GameRoot(root, game.GameId));
            if (archive is null) return null;
            var (directory, manifest) = archive.Value;
            var baseline = sourceArchive is null ? null : ReadBaseline(game, sourceArchive);
            if (manifest.GameId != game.GameId ||
                (sourceArchive is null ? index.Count == 0 || manifest.SourceFingerprint != Fingerprint(game, index)
                    : baseline is null || manifest.SourceFingerprint != ReadArchiveFingerprint(game, sourceArchive)))
                return "译文资产版本冲突，已保留归档";
            if (sourceMatchesIndex?.Invoke() == false)
                return "译文资产来源版本未通过复核，已保留归档";
            if (!Verified(directory, manifest.Assets))
                return "译文资产校验失败，已保留归档";

            var missing = new List<(TranslationAsset Asset, string Target, string? ExpectedHash)>();
            foreach (var asset in manifest.Assets)
            {
                var target = SafePath(game.CacheRoot, asset.RelativePath);
                if (target is null || Directory.Exists(target))
                    return "译文资产目标冲突，已保留归档";
                var current = File.Exists(target) ? Hash(target) : null;
                if (current == asset.Sha256) continue;
                if (current is not null && (baseline is null ||
                    !baseline.TryGetValue(NormalizeMember(asset.RelativePath), out var original) ||
                    current != original.OriginalSHA256 || new FileInfo(target).Length != original.OriginalSize))
                    return "译文资产目标冲突，已保留归档";
                missing.Add((asset, target, current));
            }
            foreach (var (asset, target, expected) in missing)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var stage = target + "." + Guid.NewGuid().ToString("N") + ".vgc-translation-tmp";
                try
                {
                    CopyVerified(Path.Combine(directory, "files", asset.RelativePath), stage, asset);
                    if (expected is null) File.Move(stage, target, overwrite: false);
                    else
                    {
                        if (Hash(target) != expected) return "译文资产目标冲突，已保留归档";
                        File.Replace(stage, target, null);
                    }
                }
                finally { File.Delete(stage); }
            }
            return missing.Count == 0 ? null : $"已恢复译文资产 {missing.Count} 项";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return "译文资产还原未完成，已保留归档";
        }
    }

    public bool CanReuseQuarantine(GameRecord game, IReadOnlyList<FileEntryRecord> index, Func<bool> sourceMatchesIndex)
    {
        try
        {
            var archive = ReadLatest(GameRoot(root, game.GameId));
            return archive is null || (archive.Value.Manifest.SourceFingerprint == Fingerprint(game, index) && sourceMatchesIndex());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return false;
        }
    }

    internal static HashSet<string> ManagedPaths(GameRecord game, bool archive = false) =>
        (archive ? ArchiveTranslationPaths(game) : CandidatePaths(game)).Select(relative => SafePath(game.CacheRoot, relative)).OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> ArchiveTranslationPaths(GameRecord game)
    {
        var pending = new Stack<string>();
        pending.Push(game.CacheRoot);
        while (pending.TryPop(out var directory))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                var attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReparsePoint) != 0) throw new IOException("archive_cache_link");
                if ((attrs & FileAttributes.Directory) != 0) pending.Push(path);
                else if (IsTranslationMember(path)) yield return Path.GetRelativePath(game.CacheRoot, path);
            }
        }
    }

    private static IEnumerable<string> CandidatePaths(GameRecord game)
    {
        var working = game.WorkingDirectoryRelativePath ?? (Path.IsPathFullyQualified(game.WorkingDirectory)
            ? Path.GetRelativePath(game.SourceRoot, game.WorkingDirectory) : ".");
        foreach (var name in Names)
        {
            yield return name;
            if (working != "." && SafeRelative(working)) yield return Path.Combine(working, name);
        }
    }

    private static string Fingerprint(GameRecord game, IReadOnlyList<FileEntryRecord> index)
    {
        var records = index.OrderBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Select(file => new { file.RelativePath, file.SizeBytes, file.ModifiedUtc, file.FullHash, file.QuickHash });
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            { game.SourceRoot, files = records })));
    }

    private static string GameRoot(string store, string gameId) =>
        Path.Combine(store, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(gameId))));

    private static (string Path, TranslationAssetManifest Manifest)? ReadLatest(string gameRoot)
    {
        if (!Directory.Exists(gameRoot)) return null;
        if (SafePath(gameRoot, "probe") is null) throw new IOException("translation_archive_link");
        var latest = Directory.EnumerateDirectories(gameRoot, "bundle-*")
            .OrderDescending(StringComparer.Ordinal).FirstOrDefault();
        if (latest is null) return null;
        var manifestPath = SafePath(latest, "assets.json") ?? throw new IOException("translation_manifest_link");
        var manifest = JsonSerializer.Deserialize<TranslationAssetManifest>(File.ReadAllText(manifestPath), Json)
            ?? throw new IOException("translation_manifest_invalid");
        return (latest, manifest);
    }

    private static string Publish(string sourceRoot, string gameRoot, TranslationAssetManifest manifest)
    {
        if (SafePath(gameRoot, "probe") is null) throw new IOException("translation_archive_link");
        Directory.CreateDirectory(gameRoot);
        var token = Guid.NewGuid().ToString("N");
        var stage = Path.Combine(gameRoot, ".stage-" + token);
        Directory.CreateDirectory(stage);
        try
        {
            foreach (var asset in manifest.Assets)
            {
                var source = SafePath(sourceRoot, asset.RelativePath) ?? throw new IOException("translation_copy_link");
                var target = Path.Combine(stage, "files", asset.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                CopyVerified(source, target, asset);
            }
            File.WriteAllText(Path.Combine(stage, "assets.json"), JsonSerializer.Serialize(manifest, Json));
            var final = Path.Combine(gameRoot, $"bundle-{DateTime.UtcNow.Ticks:D19}-{token}");
            Directory.Move(stage, final);
            return final;
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); }
    }

    private static void CopyVerified(string source, string target, TranslationAsset asset)
    {
        using (var input = File.OpenRead(source))
        using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            input.CopyTo(output);
            output.Flush(flushToDisk: true);
        }
        if (new FileInfo(target).Length != asset.SizeBytes || Hash(target) != asset.Sha256)
            throw new IOException("translation_copy_verification_failed");
    }

    private static bool Verified(string directory, IReadOnlyList<TranslationAsset> assets) =>
        assets.Count > 0 && assets.All(asset => SafeRelative(asset.RelativePath) &&
            Names.Contains(Path.GetFileName(asset.RelativePath), StringComparer.OrdinalIgnoreCase) &&
            SafePath(directory, Path.Combine("files", asset.RelativePath)) is { } file &&
            File.Exists(file) && new FileInfo(file).Length == asset.SizeBytes && Hash(file) == asset.Sha256);

    private static bool SafeRelative(string path) => !Path.IsPathRooted(path) && path.IndexOfAny([':', '<', '>', '"', '|', '?', '*', '\0']) < 0 &&
        path.Replace('\\', '/').Split('/').All(part => part.Length > 0 && part is not "." and not ".." &&
            !part.EndsWith('.') && !part.EndsWith(' '));

    public static string? SafePath(string rootPath, string relative)
    {
        if (!Path.IsPathFullyQualified(rootPath) || !SafeRelative(relative)) return null;
        var candidate = Path.GetFullPath(relative, rootPath);
        for (var current = candidate; current is not null; current = Path.GetDirectoryName(current))
        {
            try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return null; }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
        }
        return candidate;
    }

    internal static void EnsureOutside(string path, IEnumerable<string> protectedRoots)
    {
        if (!Path.IsPathFullyQualified(path) || SafePath(path, "probe") is null)
            throw new IOException("translation_backup_path_unsafe");
        var full = UniversalPath(path);
        foreach (var forbidden in protectedRoots.Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            var other = UniversalPath(forbidden);
            if (Contains(full, other) || Contains(other, full))
                throw new IOException("translation_backup_overlaps_game");
        }
    }

    private static bool Contains(string directory, string path) =>
        path.Equals(directory, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private static string UniversalPath(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!OperatingSystem.IsWindows() || full.StartsWith(@"\\", StringComparison.Ordinal)) return full;
        var drive = Path.GetPathRoot(full)!;
        if (new DriveInfo(drive).DriveType != DriveType.Network) return full;
        var buffer = new StringBuilder(2048);
        var size = buffer.Capacity;
        if (WNetGetConnection(drive[..2], buffer, ref size) != 0)
            throw new IOException("translation_network_root_unknown");
        return Path.TrimEndingDirectorySeparator(buffer.ToString()) + full[2..];
    }

    [System.Runtime.InteropServices.DllImport("mpr.dll", EntryPoint = "WNetGetConnectionW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int WNetGetConnection(string drive, StringBuilder path, ref int length);

    internal static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
