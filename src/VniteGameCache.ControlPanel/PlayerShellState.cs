using System.Text.Json;
using System.Text.Json.Nodes;
using VniteGameCache.Contracts;

namespace VniteGameCache.ControlPanel;

internal enum ConsoleView { Player, Expert }
internal enum ConsoleCloseAction { Exit, HideToTray }

internal sealed record PlayerCachedDisplayItem(
    string GameId,
    string Name,
    string CacheStatus,
    string PinStatus,
    string LaunchPolicy);

internal sealed class PlayerShellState
{
    private static readonly JsonSerializerOptions IndentedOptions = new() { WriteIndented = true };

    public ConsoleView View { get; private set; }
    public bool ExitRequested { get; private set; }

    public PlayerShellState(ConsoleView view) => View = view;

    public void ToggleView() => View = View == ConsoleView.Player ? ConsoleView.Expert : ConsoleView.Player;
    public void RequestExit() => ExitRequested = true;

    internal static bool ReadPreviewVisible(string path)
    {
        try { return ReadObject(path)["player_preview_visible"]?.GetValue<bool>() ?? true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        { return true; }
    }

    internal static void SavePreviewVisible(string path, bool visible)
    {
        JsonObject preferences;
        try { preferences = ReadObject(path); }
        catch (JsonException) { preferences = new JsonObject(); }
        preferences["player_preview_visible"] = visible;
        AtomicFile.WriteAllText(path, preferences.ToJsonString(IndentedOptions));
    }

    public ConsoleCloseAction CloseAction(bool userClosing, bool trayReady) =>
        userClosing && trayReady && !ExitRequested ? ConsoleCloseAction.HideToTray : ConsoleCloseAction.Exit;

    public static ConsoleView ReadView(string path)
    {
        try { return ReadObject(path)["view"]?.GetValue<string>() == "Expert" ? ConsoleView.Expert : ConsoleView.Player; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        { return ConsoleView.Player; }
    }

    public void SaveView(string path)
    {
        JsonObject preferences;
        try { preferences = ReadObject(path); }
        catch (JsonException) { preferences = new JsonObject(); }
        preferences["view"] = View.ToString();
        AtomicFile.WriteAllText(path, preferences.ToJsonString());
    }

    public static IReadOnlyList<PlayerQueueItem> ReadTonightQueue(string path)
    {
        try
        {
            var root = ReadObject(path);
            if (root["tonight_queue"] is not JsonArray array) return [];
            var result = new List<PlayerQueueItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in array)
            {
                if (node is not JsonObject obj) continue;
                var id = obj["id"]?.GetValue<string>();
                var name = obj["name"]?.GetValue<string>();
                var reason = obj["failure_reason"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) || !seen.Add(id)) continue;
                result.Add(new PlayerQueueItem(id, name, string.IsNullOrWhiteSpace(reason) ? null : reason));
            }

            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return [];
        }
    }

    public static string? ReadHandoffFolder(string path)
    {
        try
        {
            var folder = ReadObject(path)["zscripter_handoff_folder"]?.GetValue<string>();
            return !string.IsNullOrWhiteSpace(folder) && Path.IsPathFullyQualified(folder) ? Path.GetFullPath(folder) : null;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or NotSupportedException) { return null; }
    }

    public static void SaveHandoffFolder(string path, string folder)
    {
        JsonObject preferences;
        try { preferences = ReadObject(path); }
        catch (JsonException) { preferences = new JsonObject(); }
        preferences["zscripter_handoff_folder"] = Path.GetFullPath(folder);
        AtomicFile.WriteAllText(path, preferences.ToJsonString(IndentedOptions));
    }

    public static void SaveTonightQueue(string path, IReadOnlyList<PlayerQueueItem> items)
    {
        JsonObject preferences;
        try { preferences = ReadObject(path); }
        catch (JsonException) { preferences = new JsonObject(); }

        var array = new JsonArray();
        foreach (var item in items)
        {
            var obj = new JsonObject
            {
                ["id"] = item.Id,
                ["name"] = item.Name
            };
            if (!string.IsNullOrWhiteSpace(item.FailureReason))
            {
                obj["failure_reason"] = item.FailureReason;
            }
            array.Add(obj);
        }

        preferences["tonight_queue"] = array;
        AtomicFile.WriteAllText(path, preferences.ToJsonString(IndentedOptions));
    }

    public static IReadOnlyList<PlayerCachedDisplayItem> FilterCachedGames(
        IEnumerable<PlayerCachedDisplayItem> items,
        string? query)
    {
        var trimmed = query?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return items.ToList();
        }

        return items.Where(item =>
            item.Name.Contains(trimmed, StringComparison.CurrentCultureIgnoreCase) ||
            item.CacheStatus.Contains(trimmed, StringComparison.CurrentCultureIgnoreCase) ||
            item.PinStatus.Contains(trimmed, StringComparison.CurrentCultureIgnoreCase) ||
            item.LaunchPolicy.Contains(trimmed, StringComparison.CurrentCultureIgnoreCase)).ToList();
    }

    private static JsonObject ReadObject(string path) =>
        File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject() : new JsonObject();
}

internal sealed record PlayerQueueItem(string Id, string Name, string? FailureReason = null)
{
    public override string ToString() => string.IsNullOrWhiteSpace(FailureReason)
        ? Name
        : $"{Name}（失败：{FailureReason}）";
}

internal sealed record PlayerQueueItemOutcome(bool Succeeded, bool Cancelled = false, string? Reason = null);

internal sealed record PlayerQueueProgress(int CurrentIndex, int TotalCount, PlayerQueueItem CurrentItem);

internal sealed record PlayerQueueRunSummary(int SucceededCount, int FailedCount, bool Cancelled);

internal sealed class PlayerCacheQueue
{
    private readonly List<PlayerQueueItem> items = [];
    public IReadOnlyList<PlayerQueueItem> Items => items;
    public bool Running { get; private set; }

    public void Load(IEnumerable<PlayerQueueItem> persisted)
    {
        if (Running) return;
        items.Clear();
        foreach (var item in persisted)
        {
            Add(item);
        }
    }

    public bool Add(PlayerQueueItem item)
    {
        if (Running || string.IsNullOrWhiteSpace(item.Id) ||
            items.Any(row => StringComparer.OrdinalIgnoreCase.Equals(row.Id, item.Id))) return false;
        items.Add(item);
        return true;
    }

    public void Remove(PlayerQueueItem item)
    {
        if (!Running) items.Remove(item);
    }

    public async Task RunAsync(Func<PlayerQueueItem, CancellationToken, Task<bool>> prepare, CancellationToken cancellation)
    {
        await RunWithOutcomesAsync(
            async (item, _, _, token) =>
            {
                var ok = await prepare(item, token);
                return ok
                    ? new PlayerQueueItemOutcome(Succeeded: true)
                    : new PlayerQueueItemOutcome(Succeeded: false, Cancelled: token.IsCancellationRequested, Reason: token.IsCancellationRequested ? null : "准备未完成");
            },
            cancellation);
    }

    public async Task<PlayerQueueRunSummary> RunWithOutcomesAsync(
        Func<PlayerQueueItem, int, int, CancellationToken, Task<PlayerQueueItemOutcome>> prepare,
        CancellationToken cancellation,
        Action<PlayerQueueProgress>? onProgress = null,
        Action? onItemSettled = null)
    {
        if (Running || cancellation.IsCancellationRequested)
        {
            return new PlayerQueueRunSummary(0, 0, cancellation.IsCancellationRequested);
        }

        Running = true;
        var succeeded = 0;
        var failed = 0;
        var cancelled = false;
        var total = items.Count;
        var processed = 0;
        var cursor = 0;
        try
        {
            while (cursor < items.Count && !cancellation.IsCancellationRequested)
            {
                var current = items[cursor];
                processed++;
                onProgress?.Invoke(new PlayerQueueProgress(processed, total, current));

                PlayerQueueItemOutcome outcome;
                try
                {
                    outcome = await prepare(current, processed, total, cancellation);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    break;
                }

                if (outcome.Cancelled || cancellation.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                if (outcome.Succeeded)
                {
                    items.RemoveAt(cursor);
                    succeeded++;
                }
                else
                {
                    items[cursor] = current with { FailureReason = string.IsNullOrWhiteSpace(outcome.Reason) ? "准备失败" : outcome.Reason };
                    cursor++;
                    failed++;
                }

                onItemSettled?.Invoke();
            }

            if (cancellation.IsCancellationRequested) cancelled = true;
        }
        finally
        {
            Running = false;
        }

        return new PlayerQueueRunSummary(succeeded, failed, cancelled);
    }
}
