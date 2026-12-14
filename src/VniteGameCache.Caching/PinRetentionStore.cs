using System.Text.Json;
using System.Text.Json.Serialization;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.Caching;

public sealed record PinRetentionStatus(
    bool IsProtected,
    bool IsPermanent,
    DateTimeOffset? ExpiresUtc,
    string DisplayLabel);

public static class PinRetentionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private sealed record PinRetentionDocument
    {
        [JsonPropertyName("schema_version")]
        public int SchemaVersion { get; init; } = 1;

        [JsonRequired, JsonPropertyName("expirations")]
        public Dictionary<string, DateTimeOffset> Expirations { get; init; } = new(StringComparer.OrdinalIgnoreCase);

        [JsonPropertyName("updated_utc")]
        public DateTimeOffset? UpdatedUtc { get; init; }
    }

    public static string DefaultPath => Path.Combine(VgcPaths.ConfigRoot, "pin-retention.json");

    public static void SetPermanent(IGameRepository repository, string gameId, DateTimeOffset now, string? storePath = null)
    {
        var path = ResolvePath(storePath);
        var map = ReadExpirations(path);
        repository.UpdatePinned(gameId, isPinned: true, updatedUtc: now);
        if (map.Remove(gameId))
        {
            WriteExpirations(path, map, now);
        }
    }

    public static DateTimeOffset SetTemporary(IGameRepository repository, string gameId, TimeSpan duration, DateTimeOffset now, string? storePath = null)
    {
        if (duration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(duration), "Pin duration must be positive.");
        var path = ResolvePath(storePath);
        var map = ReadExpirations(path);
        repository.UpdatePinned(gameId, isPinned: false, updatedUtc: now);
        var expiresUtc = now + duration;
        map[gameId] = expiresUtc;
        WriteExpirations(path, map, now);
        return expiresUtc;
    }

    public static void Unpin(IGameRepository repository, string gameId, DateTimeOffset now, string? storePath = null)
    {
        var path = ResolvePath(storePath);
        var map = ReadExpirations(path);
        repository.UpdatePinned(gameId, isPinned: false, updatedUtc: now);
        if (map.Remove(gameId))
        {
            WriteExpirations(path, map, now);
        }
    }

    public static bool IsTemporarilyPinned(string? storePath, string gameId, DateTimeOffset now)
    {
        var map = ReadExpirations(ResolvePath(storePath));
        return map.TryGetValue(gameId, out var expiresUtc) && expiresUtc > now;
    }

    public static IReadOnlyDictionary<string, DateTimeOffset> ReadActiveExpirations(DateTimeOffset now, string? storePath = null)
    {
        var map = ReadExpirations(ResolvePath(storePath));
        var active = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, expiresUtc) in map)
        {
            if (expiresUtc > now)
            {
                active[id] = expiresUtc;
            }
        }

        return active;
    }

    public static PinRetentionStatus GetStatus(GameRecord game, DateTimeOffset now, IReadOnlyDictionary<string, DateTimeOffset>? activeExpirations = null, string? storePath = null)
    {
        if (game.IsPinned)
        {
            return new PinRetentionStatus(IsProtected: true, IsPermanent: true, ExpiresUtc: null, DisplayLabel: "永久固定");
        }

        var map = activeExpirations ?? ReadActiveExpirations(now, storePath);
        if (map.TryGetValue(game.GameId, out var expiresUtc) && expiresUtc > now)
        {
            return new PinRetentionStatus(
                IsProtected: true,
                IsPermanent: false,
                ExpiresUtc: expiresUtc,
                DisplayLabel: $"保留至 {expiresUtc.ToLocalTime():MM-dd}");
        }

        return new PinRetentionStatus(IsProtected: false, IsPermanent: false, ExpiresUtc: null, DisplayLabel: "");
    }

    public static int PruneExpired(DateTimeOffset now, string? storePath = null)
    {
        var path = ResolvePath(storePath);
        var map = ReadExpirations(path);
        var expired = map.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray();
        if (expired.Length == 0) return 0;
        foreach (var key in expired)
        {
            map.Remove(key);
        }

        WriteExpirations(path, map, now);
        return expired.Length;
    }

    private static string ResolvePath(string? storePath) =>
        string.IsNullOrWhiteSpace(storePath) ? DefaultPath : storePath;

    private static Dictionary<string, DateTimeOffset> ReadExpirations(string path)
    {
        var result = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var document = JsonSerializer.Deserialize<PinRetentionDocument>(File.ReadAllText(path), JsonOptions);
            if (document?.Expirations is null || document.SchemaVersion != 1)
                throw new JsonException("Invalid pin retention document.");
            foreach (var (key, value) in document.Expirations)
            {
                if (string.IsNullOrWhiteSpace(key)) throw new JsonException("Invalid game ID.");
                result[key] = value;
            }
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new IOException("pin_retention_unreadable：固定保留文件损坏或无法读取，请检查 pin-retention.json。", error);
        }

        return result;
    }

    private static void WriteExpirations(string path, Dictionary<string, DateTimeOffset> map, DateTimeOffset now)
    {
        var document = new PinRetentionDocument
        {
            SchemaVersion = 1,
            Expirations = map,
            UpdatedUtc = now
        };
        AtomicFile.WriteJson(path, document, JsonOptions);
    }
}
