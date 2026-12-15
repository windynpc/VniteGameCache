using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VniteGameCache.Caching;

internal static class SaveTimelineMeta
{
    internal sealed record Entry(string? Note, bool Pinned, DateTimeOffset UpdatedUtc);
    internal sealed record Document(int SchemaVersion, Dictionary<string, Entry> Entries);
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static string PathIn(string root) => Path.Combine(root, "timeline-meta.json");

    // Exclusive by named handle lifetime (createdNew), without thread ownership or nested waits.
    internal static Mutex Acquire(string root)
    {
        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).ToUpperInvariant();
        var name = "VGC.Timeline." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var lease = new Mutex(false, name, out var created);
        if (created) return lease;
        lease.Dispose();
        throw new IOException("时间线正在更新，请稍后重试。");
    }

    internal static Dictionary<string, Entry> Read(string root)
    {
        var path = PathIn(root);
        var entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            SaveRadar.EnsureLocalUnlinked(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 4 * 1024 * 1024) throw new IOException("timeline_meta_limit");
            var doc = JsonSerializer.Deserialize<Document>(stream, Json);
            if (doc is not { SchemaVersion: 1, Entries: not null }) throw new IOException("timeline_meta_schema");
            foreach (var (name, entry) in doc.Entries)
            {
                if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                    name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || entry == null ||
                    entry.UpdatedUtc == default || entry.Note?.Length > 120 || !entries.TryAdd(name, entry))
                    throw new IOException("timeline_meta_invalid");
            }
            return entries;
        }
        catch (FileNotFoundException) { return entries; }
        catch (DirectoryNotFoundException)
        {
            try { _ = File.GetAttributes(root); }
            catch (Exception missing) when (missing is FileNotFoundException or DirectoryNotFoundException) { return entries; }
            throw;
        }
        catch (Exception e) when (e is JsonException or UnauthorizedAccessException or IOException)
        {
            throw new IOException("无法读取时间线备注和固定信息，已暂停自动清理和编辑。", e);
        }
    }

    internal static void Write(string root, Dictionary<string, Entry> entries)
    {
        var doc = new Document(1, entries);
        if (JsonSerializer.SerializeToUtf8Bytes(doc, Json).Length > 4 * 1024 * 1024)
            throw new IOException("timeline_meta_limit");
        SaveRadar.Write(PathIn(root), doc);
    }
}
