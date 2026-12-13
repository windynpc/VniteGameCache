using System.Text.Json;
using System.Text.RegularExpressions;
using VniteGameCache.Persistence;

namespace VniteGameCache.Indexing;

public enum EngineConfidence { None, Moderate, High }

public sealed record EngineCandidate(string Engine, EngineConfidence Confidence, IReadOnlyList<string> Evidence);
public sealed record EngineReferenceFlags(bool RpgMakerMvOrMzCandidate, bool RenPyCandidate, bool ReferenceOnly = true);
public sealed record EngineFingerprintResult(string PrimaryEngine, EngineConfidence Confidence,
    IReadOnlyList<EngineCandidate> Candidates, EngineReferenceFlags ReferenceFlags);

public static class EngineFingerprint
{
    private sealed record Rule(string Engine, Regex Strong, Regex? Supporting = null);

    private static readonly Rule[] Rules =
    [
        Marker("RPG Maker MV", @"(?:^|/)js/rpg_(?:core|managers|objects)\.js$", @"(?:^|/)[^/]+\.rpgsave$"),
        Marker("RPG Maker MZ", @"(?:^|/)js/rmmz_(?:core|managers|objects)\.js$", @"(?:^|/)[^/]+\.rmmzsave$"),
        Marker("RPG Maker VX Ace", @"(?:^|/)data/(?:system|scripts)\.rvdata2$|\.rgss3a$"),
        Marker("RPG Maker VX", @"(?:^|/)data/(?:system|scripts)\.rvdata$|\.rgss2a$"),
        Marker("RPG Maker XP", @"(?:^|/)data/(?:system|scripts)\.rxdata$|\.rgssad$"),
        Marker("Ren'Py", @"(?:^|/)renpy/(?:__init__\.py|bootstrap\.py|common/[^/]+\.rpyc?)$", @"(?:^|/)game/.+\.rpyc?$"),
        Marker("KiriKiri 2", @"(?:^|/)krkr(?:2)?\.exe$"),
        Marker("KiriKiri Z", @"(?:^|/)krkrz\.exe$|(?:^|/)krkrz\.dll$"),
        Marker("KiriKiri", @"(?:^|/)(?:startup\.tjs|system/config\.tjs)$", @"\.xp3$"),
        Marker("Unity", @"(?:^|/)unityplayer\.dll$|(?:^|/)[^/]+_data/globalgamemanagers$", @"(?:^|/)[^/]+_data/managed/unityengine[^/]*\.dll$"),
        Marker("Wolf RPG", @"(?:^|/)data/basicdata/(?:game|sysdatabase|cdatabase)\.dat$", @"(?:^|/)data(?:/[^/]+)?\.wolf$"),
        Marker("TyranoScript", @"(?:^|/)tyrano/(?:tyrano\.js|plugins/kag/kag\.js)$")
    ];

    private static Rule Marker(string engine, string strong, string? supporting = null) =>
        new(engine, Pattern(strong), supporting is null ? null : Pattern(supporting));

    private static Regex Pattern(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static EngineFingerprintResult Detect(IEnumerable<string> relativePaths)
    {
        var paths = relativePaths.Select(path => path.Replace('\\', '/'))
            .Where(path => !path.Contains(':') && path.Split('/').All(part => part.Length > 0 && part is not "." and not ".."))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var candidates = new List<EngineCandidate>();
        foreach (var rule in Rules)
        {
            var strong = paths.Any(rule.Strong.IsMatch);
            var evidence = paths.Where(path => rule.Strong.IsMatch(path) || rule.Supporting?.IsMatch(path) == true)
                .Take(12).ToArray();
            if (evidence.Length > 0)
                candidates.Add(new EngineCandidate(rule.Engine, strong ? EngineConfidence.High : EngineConfidence.Moderate, evidence));
        }

        var genericKiriKiri = candidates.Find(candidate => candidate.Engine == "KiriKiri");
        if (genericKiriKiri is not null && candidates.Any(candidate => candidate.Engine is "KiriKiri 2" or "KiriKiri Z"))
        {
            candidates.Remove(genericKiriKiri);
            for (var i = 0; i < candidates.Count; i++)
                if (candidates[i].Engine is "KiriKiri 2" or "KiriKiri Z")
                    candidates[i] = candidates[i] with { Evidence = candidates[i].Evidence.Concat(genericKiriKiri.Evidence).Take(12).ToArray() };
        }

        var ranked = candidates.OrderByDescending(candidate => candidate.Confidence).ThenBy(candidate => candidate.Engine, StringComparer.Ordinal).ToArray();
        var primary = ranked.Length > 0 && (ranked.Length == 1 || ranked[0].Confidence > ranked[1].Confidence)
            ? ranked[0] : null;
        var hasLooseSystemData = paths.Contains("data/System.json", StringComparer.OrdinalIgnoreCase)
            || paths.Contains("www/data/System.json", StringComparer.OrdinalIgnoreCase);
        return new EngineFingerprintResult(primary?.Engine ?? "Unknown", primary?.Confidence ?? EngineConfidence.None, ranked,
            new EngineReferenceFlags(hasLooseSystemData && ranked.Any(candidate => candidate.Engine is "RPG Maker MV" or "RPG Maker MZ"),
                ranked.Any(candidate => candidate.Engine == "Ren'Py")));
    }

    public static EngineFingerprintResult FromIndex(SqliteConnectionFactory factory, string gameId) =>
        Detect(new FileEntryRepository(factory).ListByGame(gameId).Select(file => file.RelativePath));

    private static readonly JsonSerializerOptions ManifestJsonOptions = CreateManifestJsonOptions();

    private static JsonSerializerOptions CreateManifestJsonOptions()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
        return options;
    }

    public static async Task<EngineFingerprintResult> FromManifestAsync(Stream stream)
    {
        var manifest = await JsonSerializer.DeserializeAsync<GameManifest>(stream, ManifestJsonOptions);
        if (manifest?.Files is null) throw new JsonException("Manifest is missing its file list.");
        return Detect(manifest.Files.Select(file => file.RelativePath));
    }
}
