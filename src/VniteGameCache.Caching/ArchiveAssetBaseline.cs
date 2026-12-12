using System.Security.Cryptography;
using System.Text.Json;
using VniteGameCache.Persistence;

namespace VniteGameCache.Caching;

public sealed record ArchiveAssetBaseline(string ArchiveFingerprint, long SourceRevision, string RelativePath,
    string OriginalSHA256, long OriginalSize, DateTimeOffset CapturedUtc);

public sealed record ArchiveCacheMember(string RelativePath, long Size, DateTime LastWriteUtc);

public sealed partial class TranslationAssets
{
    public const string ArchiveBaselineFile = ".vgc-archive-baseline.json";
    private sealed record ArchiveBaselineDocument(string Identity, string Fingerprint, long Revision,
        ArchiveAssetBaseline[] Assets, ArchiveCacheMember[] Members);

    private static readonly string[] MutableDirectories =
        ["save", "savedata", "saves", "userdata", "config", "mods", "mod", "patch", "patches"];

    public static string ArchiveVersion(GameRecord game, ArchiveSourceRecord archive) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Path = Path.GetFullPath(archive.ArchivePath).ToUpperInvariant(),
            archive.ArchiveSizeBytes, Stamp = archive.ArchiveLastWriteUtc.UtcTicks,
            archive.FileCount, archive.ExpandedBytes, archive.ExecutableRelativePath, game.SourceRevision
        })));

    public static bool IsTranslationMember(string relative) =>
        Names.Contains(Path.GetFileName(relative), StringComparer.OrdinalIgnoreCase);

    public static bool IsPatchMember(string relative) => NormalizeMember(relative).Split('/').SkipLast(1)
        .Any(part => part.Equals("patch", StringComparison.OrdinalIgnoreCase) || part.Equals("patches", StringComparison.OrdinalIgnoreCase));

    public static void CaptureArchiveBaseline(GameRecord game, ArchiveSourceRecord archive,
        IReadOnlyList<ArchiveCacheMember> members, CancellationToken cancellationToken, string? listingFingerprint = null)
    {
        var identity = ArchiveVersion(game, archive);
        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { identity, listingFingerprint })));
        var captured = DateTimeOffset.UtcNow;
        var assets = new List<ArchiveAssetBaseline>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in members)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = NormalizeMember(member.RelativePath);
            if (!SafeRelative(relative) || !seen.Add(relative) ||
                relative.StartsWith(".vgc-", StringComparison.OrdinalIgnoreCase))
                throw new IOException("archive_member_path_unsafe");
            if (!IsTranslationMember(relative) && !relative.Split('/').SkipLast(1)
                    .Any(part => MutableDirectories.Contains(part, StringComparer.OrdinalIgnoreCase))) continue;
            var path = SafePath(game.CacheRoot, relative) ?? throw new IOException("archive_member_link");
            assets.Add(new(fingerprint, game.SourceRevision, relative, Hash(path), member.Size, captured));
        }

        using var output = new FileStream(Path.Combine(game.CacheRoot, ArchiveBaselineFile), FileMode.CreateNew);
        JsonSerializer.Serialize(output, new ArchiveBaselineDocument(identity, fingerprint, game.SourceRevision, [.. assets], [.. members]), Json);
        output.Flush(flushToDisk: true);
    }

    public static string? ReadArchiveFingerprint(GameRecord game, ArchiveSourceRecord source) =>
        ReadDocument(game, source)?.Fingerprint;

    public static IEnumerable<string> ArchiveUserData(GameRecord game, ArchiveSourceRecord source)
    {
        var baseline = ReadDocument(game, source) ?? throw new IOException("translation_source_baseline_unavailable");
        var assets = baseline.Assets.ToDictionary(asset => asset.RelativePath, StringComparer.OrdinalIgnoreCase);
        var inventory = baseline.Members.ToDictionary(member => NormalizeMember(member.RelativePath), StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(game.CacheRoot);
        while (pending.TryPop(out var directory))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                var attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReparsePoint) != 0) throw new IOException("archive_cache_link");
                if ((attrs & FileAttributes.Directory) != 0) { pending.Push(path); continue; }
                var relative = NormalizeMember(Path.GetRelativePath(game.CacheRoot, path));
                if (relative is ArchiveBaselineFile or ".vgc-archive-ready.json") continue;
                var file = new FileInfo(path);
                if (!inventory.TryGetValue(relative, out var original) || file.Length != original.Size ||
                    (assets.TryGetValue(relative, out var asset) ? Hash(path) != asset.OriginalSHA256 :
                        file.LastWriteTimeUtc != original.LastWriteUtc))
                    yield return path;
            }
        }
    }

    private static Dictionary<string, ArchiveAssetBaseline>? ReadBaseline(GameRecord game, ArchiveSourceRecord source) =>
        ReadDocument(game, source)?.Assets.ToDictionary(asset => asset.RelativePath, StringComparer.OrdinalIgnoreCase);

    private static ArchiveBaselineDocument? ReadDocument(GameRecord game, ArchiveSourceRecord source)
    {
        var file = SafePath(game.CacheRoot, ArchiveBaselineFile);
        if (file is null || !File.Exists(file)) return null;
        using var input = File.OpenRead(file);
        var document = JsonSerializer.Deserialize<ArchiveBaselineDocument>(input, Json);
        var fingerprint = ArchiveVersion(game, source);
        if (document?.Identity != fingerprint || document.Fingerprint?.Length != 64 || document.Revision != game.SourceRevision ||
            document.Members is null || document.Members.Length != source.FileCount || document.Assets is null ||
            document.Assets.Any(asset => asset.ArchiveFingerprint != document.Fingerprint || asset.SourceRevision != game.SourceRevision ||
                !SafeRelative(asset.RelativePath) || asset.OriginalSize < 0 || asset.OriginalSHA256?.Length != 64))
            return null;
        return document;
    }

    private static string NormalizeMember(string relative) => relative.Replace('\\', '/');
}
