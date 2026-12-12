using System.Text.Json;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private AdoptDiagnostics? ReadAdoptDiagnostics()
    {
        var actionablePath = Path.Combine(_diagnosticsRoot, "adopt-existing-actionable.json");
        var latestPath = Path.Combine(_diagnosticsRoot, "adopt-existing-latest.json");
        var path = File.Exists(actionablePath) ? actionablePath : latestPath;
        if (!File.Exists(path)) return null;

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            return new AdoptDiagnostics(
                GetString(root, "status") ?? "",
                GetString(root, "reason") ?? "",
                GetString(root, "message") ?? "",
                GetString(root, "error") ?? "",
                GetString(root, "timestamp_utc") ?? "",
                GetInt(root, "adopted_count"),
                GetInt(root, "candidate_count"),
                GetInt(root, "remaining_count"),
                ReadStringArray(root, "roots"),
                ReadCandidates(root),
                ReadSkipped(root));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private TakeoverResidueDiagnostics? ReadTakeoverResidueDiagnostics()
    {
        var actionablePath = Path.Combine(_diagnosticsRoot, "takeover-residue-actionable.json");
        var latestPath = Path.Combine(_diagnosticsRoot, "takeover-residue-latest.json");
        var path = File.Exists(actionablePath) ? actionablePath : latestPath;
        if (!File.Exists(path)) return null;

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            return new TakeoverResidueDiagnostics(
                GetString(root, "status") ?? "",
                GetString(root, "reason") ?? "",
                GetString(root, "error") ?? "",
                GetString(root, "timestamp_utc") ?? "",
                GetInt(root, "residue_count"),
                ReadResidues(root));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<TakeoverResidueItem> ReadResidues(JsonElement root)
    {
        var result = new List<TakeoverResidueItem>();
        if (!root.TryGetProperty("residues", out var residues) || residues.ValueKind != JsonValueKind.Array) return result;
        foreach (var item in residues.EnumerateArray())
        {
            result.Add(new TakeoverResidueItem(
                GetString(item, "game_id") ?? "",
                GetString(item, "name") ?? "",
                GetString(item, "source_root") ?? GetString(item, "root_path") ?? "",
                GetString(item, "launcher_path") ?? "",
                GetString(item, "shortcut_path") ?? "",
                ReadEvidence(item)));
        }
        return result;
    }

    private static List<string> ReadEvidence(JsonElement item)
    {
        var result = new List<string>();
        if (!item.TryGetProperty("evidence", out var evidence) || evidence.ValueKind != JsonValueKind.Array) return result;
        foreach (var entry in evidence.EnumerateArray())
        {
            var field = GetString(entry, "field") ?? "";
            var value = GetString(entry, "value") ?? "";
            if (!string.IsNullOrWhiteSpace(field) || !string.IsNullOrWhiteSpace(value))
            {
                result.Add($"{field}={value}");
            }
        }
        return result;
    }

    private static List<SkippedAdoptItem> ReadSkipped(JsonElement root)
    {
        var result = new List<SkippedAdoptItem>();
        if (!root.TryGetProperty("skipped", out var skipped) || skipped.ValueKind != JsonValueKind.Array) return result;

        foreach (var item in skipped.EnumerateArray())
        {
            var candidates = new List<string>();
            if (item.TryGetProperty("candidates", out var candidateArray) && candidateArray.ValueKind == JsonValueKind.Array)
            {
                candidates.AddRange(candidateArray.EnumerateArray()
                    .Select(candidate => GetString(candidate, "name") ?? "")
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
            }

            result.Add(new SkippedAdoptItem(
                GetString(item, "game_id") ?? "",
                GetString(item, "name") ?? "",
                GetString(item, "source_root") ?? "",
                GetString(item, "reason") ?? "",
                candidates));
        }

        return result;
    }

    private static List<AdoptCandidateItem> ReadCandidates(JsonElement root)
    {
        var result = new List<AdoptCandidateItem>();
        if (!root.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array) return result;

        foreach (var item in candidates.EnumerateArray())
        {
            result.Add(new AdoptCandidateItem(
                GetString(item, "game_id") ?? "",
                GetString(item, "name") ?? "",
                GetString(item, "source_root") ?? "",
                GetString(item, "executable_path") ?? "",
                GetString(item, "status") ?? ""));
        }

        return result;
    }

    private static List<string> ReadStringArray(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var array) || array.ValueKind != JsonValueKind.Array) return [];
        return array.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString() ?? "")
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .ToList();
    }
}
