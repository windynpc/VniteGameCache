using System.Text.Json;
using System.Text.RegularExpressions;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal enum ThinShellRouteKind
{
    NotVniteManaged,
    LegacyShared,
    V1Copy,
    V2Thin
}

internal sealed record ThinShellCandidate(
    string GameId,
    string VniteId,
    string Name,
    ThinShellRouteKind Route,
    GameLaunchModeOverride ModeOverride,
    VgcLaunchMode DefaultMode,
    string CacheStatus,
    bool IsRunning)
{
    public bool UsesMTool => ModeOverride == GameLaunchModeOverride.MTool ||
        (ModeOverride == GameLaunchModeOverride.Inherit && DefaultMode == VgcLaunchMode.MTool);

    public string LaunchMode => ModeOverride == GameLaunchModeOverride.Inherit
        ? $"跟随默认({DefaultMode})"
        : MainForm.TranslateLaunchModeOverride(ModeOverride);
}

internal sealed record ThinShellCommandResult(
    bool Success,
    string? RequestId,
    string? Status,
    string? Route,
    bool HasBackup,
    string? Error,
    string? Code);

internal static class ThinShellRouting
{
    public const int ThinLauncherEstimatedKiB = 117;
    public const long ThinLauncherEstimatedBytes = 119_808L;

    private static readonly Regex CanonicalGuidRegex = new(
        "^[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly JsonSerializerOptions RequestJsonOptions = new() { WriteIndented = true };

    public static bool TryNormalizeVniteId(string? vniteId, out string canonical)
    {
        canonical = string.Empty;
        if (string.IsNullOrWhiteSpace(vniteId)) return false;
        var lowered = vniteId.Trim().ToLowerInvariant();
        if (!CanonicalGuidRegex.IsMatch(lowered) || !lowered.Any(ch => ch is >= '1' and <= '9' or >= 'a' and <= 'f'))
        {
            return false;
        }

        canonical = lowered;
        return true;
    }

    public static string ThinLauncherPath(string dataRoot, string canonicalVniteId) =>
        Path.Combine(dataRoot, "launchers-v2", canonicalVniteId, "VGC.Launcher.exe");

    public static string V1WrapperPath(string dataRoot, string canonicalVniteId) =>
        Path.Combine(dataRoot, "wrappers", canonicalVniteId, "VniteGameCache.Wrapper.exe");

    public static ThinShellRouteKind ScanRoute(string dataRoot, string? vniteId)
    {
        if (!TryNormalizeVniteId(vniteId, out var canonical))
        {
            return ThinShellRouteKind.NotVniteManaged;
        }

        if (File.Exists(ThinLauncherPath(dataRoot, canonical)))
        {
            return ThinShellRouteKind.V2Thin;
        }

        if (File.Exists(V1WrapperPath(dataRoot, canonical)))
        {
            return ThinShellRouteKind.V1Copy;
        }

        return ThinShellRouteKind.LegacyShared;
    }

    public static string DescribeRoute(ThinShellRouteKind route) => route switch
    {
        ThinShellRouteKind.V2Thin => "v2 薄壳",
        ThinShellRouteKind.V1Copy => "v1 独立副本",
        ThinShellRouteKind.LegacyShared => "Legacy 共享",
        _ => "非 Vnite 条目"
    };

    public static long EstimateSpaceKiB(int count) => Math.Max(0, count) * (long)ThinLauncherEstimatedKiB;

    public static string BuildRequestFileName(string requestId) => $"per-game-wrapper-{requestId}-request.json";

    public static string BuildResultFileName(string requestId) => $"per-game-wrapper-{requestId}-result.json";

    public static string BuildRequestPayload(string requestId, string action, string vniteGameId, string? route = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["request_id"] = requestId,
            ["action"] = action,
            ["game_id"] = vniteGameId,
            ["requested_utc"] = DateTimeOffset.UtcNow.ToString("O")
        };
        if (!string.IsNullOrWhiteSpace(route))
        {
            payload["route"] = route;
        }

        return JsonSerializer.Serialize(payload, RequestJsonOptions);
    }

    public static void TryWithdrawRequest(string requestPath, string payload)
    {
        try
        {
            // The plugin removes the unique request before dispatching it.
            if (File.ReadAllText(requestPath) == payload) File.Delete(requestPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public static ThinShellCommandResult ParseResult(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var success = root.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;
        if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
        {
            success = false;
        }

        return new ThinShellCommandResult(
            Success: success,
            RequestId: ReadString(root, "request_id"),
            Status: ReadString(root, "status"),
            Route: ReadString(root, "route"),
            HasBackup: root.TryGetProperty("has_backup", out var hb) && hb.ValueKind == JsonValueKind.True,
            Error: ReadString(root, "error"),
            Code: ReadString(root, "code"));
    }

    public static IReadOnlyList<ThinShellCandidate> FilterCandidates(
        IReadOnlyList<ThinShellCandidate> items,
        string filterMode,
        string? query = null)
    {
        IEnumerable<ThinShellCandidate> filtered = filterMode switch
        {
            "未迁 v2 游戏" => items.Where(item => item.Route != ThinShellRouteKind.V2Thin),
            "未迁 MTool 游戏" => items.Where(item =>
                item.Route != ThinShellRouteKind.V2Thin &&
                item.UsesMTool),
            "已迁 v2 薄壳" => items.Where(item => item.Route == ThinShellRouteKind.V2Thin),
            _ => items
        };

        var trimmed = query?.Trim();
        if (!string.IsNullOrWhiteSpace(trimmed))
        {
            filtered = filtered.Where(item =>
                item.Name.Contains(trimmed, StringComparison.CurrentCultureIgnoreCase) ||
                item.VniteId.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                item.LaunchMode.Contains(trimmed, StringComparison.CurrentCultureIgnoreCase));
        }

        return filtered.ToList();
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
}
