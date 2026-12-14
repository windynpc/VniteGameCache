using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VniteGameCache.Caching;

public sealed record ZScripterTranslation(string RelativePath, int Entries, bool CanBake, string? Diagnostic = null);

internal sealed class RpgMakerMToolBaker
{
    private static readonly string[] Fields =
        ["name", "nickname", "profile", "description", "message1", "message2", "message3", "message4"];
    private static readonly string[] SystemLists =
        ["elements", "skillTypes", "weaponTypes", "armorTypes", "equipTypes"];
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };
    private readonly Dictionary<string, string> words = new(StringComparer.Ordinal);
    private readonly string dataPrefix;

    public int Entries => words.Count;
    public int Replacements { get; private set; }
    public int AffectedFiles { get; private set; }
    public string DictionaryHash { get; }

    public static bool IsDictionary(string path)
    {
        var parts = path.Split('/');
        return parts[^1].ToLowerInvariant() is "manualtransfile.json" or "a翻译.json" or "翻译文件.json" ||
            parts.Length > 1 && parts[^2].Equals("output", StringComparison.OrdinalIgnoreCase) &&
            parts[^1].EndsWith(".json", StringComparison.OrdinalIgnoreCase);
    }

    public RpgMakerMToolBaker(string cache, string relative, string webRoot)
    {
        if (!IsDictionary(relative)) throw new IOException("请选择缓存中检测到的 MTool 词典。");
        dataPrefix = webRoot + "data/";
        using var input = File.OpenRead(LocalCacheDiff.Under(cache, relative));
        if (input.Length is 0 or > 8388608) throw new IOException("词典为空或超过 8 MiB。");
        DictionaryHash = Convert.ToHexString(SHA256.HashData(input));
        input.Position = 0;
        using var document = JsonDocument.Parse(input, Strict);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new IOException("词典必须是扁平 JSON 对象。");
        foreach (var pair in document.RootElement.EnumerateObject())
        {
            // Strict rejects duplicates before placeholders are filtered.
            if (pair.Value.ValueKind != JsonValueKind.String) throw new IOException("词典值必须为字符串。");
            var translation = pair.Value.GetString();
            if (string.IsNullOrWhiteSpace(pair.Name) || string.IsNullOrWhiteSpace(translation)) continue;
            words.Add(pair.Name, translation);
        }
        if (words.Count == 0) throw new IOException("词典没有有效词条。");
    }

    public bool Targets(string relative) =>
        relative.StartsWith(dataPrefix, StringComparison.OrdinalIgnoreCase) &&
        relative.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !relative.AsSpan(dataPrefix.Length).Contains('/');

    public void Write(string relative, Stream input, Stream output)
    {
        var before = Replacements;
        try
        {
            var root = JsonNode.Parse(input, documentOptions: Strict);
            var name = Path.GetFileNameWithoutExtension(relative);
            switch (name)
            {
                case "Actors" or "Classes" or "Skills" or "Items" or "Weapons" or "Armors" or "Enemies" or "States" or "Troops":
                    foreach (var record in Records(root))
                        foreach (var key in Fields) Replace(record[key]);
                    break;
                case "System":
                    if (root is not JsonObject system) throw new JsonException();
                    Replace(system["gameTitle"]);
                    Replace(system["currencyUnit"]);
                    Terms(system["terms"]);
                    foreach (var key in SystemLists) Strings(system[key]);
                    break;
                case "CommonEvents":
                    foreach (var record in Records(root)) Commands(record["list"]);
                    break;
                case var map when map.Length == 6 && map.StartsWith("Map", StringComparison.Ordinal) && map[3..].All(char.IsAsciiDigit):
                    if (root is not JsonObject level) throw new JsonException();
                    if (level["events"] is JsonArray events)
                        foreach (var record in Records(events))
                            if (record["pages"] is JsonArray pages)
                                foreach (var page in pages.OfType<JsonObject>()) Commands(page["list"]);
                    break;
            }
            if (before == Replacements)
            {
                input.Position = 0;
                input.CopyTo(output);
                return;
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(root);
            using var verified = JsonDocument.Parse(bytes, Strict);
            output.Write(bytes);
            AffectedFiles++;
        }
        catch (JsonException error) { throw new IOException($"无效的 RPG Maker JSON：{relative}", error); }
    }

    private static IEnumerable<JsonObject> Records(JsonNode? node)
    {
        if (node is not JsonArray records) throw new JsonException();
        foreach (var record in records.OfType<JsonObject>())
            if (record["id"] is JsonValue value && value.TryGetValue<int>(out var id) && id > 0)
                yield return record;
    }

    private void Commands(JsonNode? node)
    {
        if (node is not JsonArray list) return;
        foreach (var command in list.OfType<JsonObject>())
        {
            if (command["code"] is not JsonValue code || !code.TryGetValue<int>(out var number) ||
                command["parameters"] is not JsonArray args) continue;
            switch (number)
            {
                case 401 or 405 when args.Count > 0: Replace(args[0]); break;
                case 102 when args.Count > 0: Strings(args[0]); break;
                case 402 when args.Count > 1: Replace(args[1]); break;
            }
        }
    }

    private void Terms(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            if (obj.ContainsKey("code") && obj.ContainsKey("parameters")) return;
            foreach (var pair in obj.ToArray())
                if (pair.Key != "note") Terms(pair.Value);
        }
        else if (node is JsonArray array)
        {
            foreach (var child in array.ToArray()) Terms(child);
        }
        else Replace(node);
    }

    private void Strings(JsonNode? node)
    {
        if (node is JsonArray array)
            for (var i = 0; i < array.Count; i++) Replace(array[i]);
    }

    private void Replace(JsonNode? node)
    {
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text)) return;
        if (!words.TryGetValue(text, out var translated) &&
            !words.TryGetValue(text.Replace("\r\n", "\n"), out translated)) return;
        if (text == translated) return;
        value.ReplaceWith(translated);
        Replacements++;
    }
}
