using System.Text.Json;
using System.Text.Json.Nodes;

namespace VniteGameCache.ControlPanel;

internal enum ConsoleView { Player, Expert }
internal enum ConsoleCloseAction { Exit, HideToTray }

internal sealed class PlayerShellState
{
    public ConsoleView View { get; private set; }
    public bool ExitRequested { get; private set; }

    public PlayerShellState(ConsoleView view) => View = view;

    public void ToggleView() => View = View == ConsoleView.Player ? ConsoleView.Expert : ConsoleView.Player;
    public void RequestExit() => ExitRequested = true;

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
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, preferences.ToJsonString());
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private static JsonObject ReadObject(string path) =>
        File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject() : new JsonObject();
}

internal sealed record PlayerQueueItem(string Id, string Name)
{
    public override string ToString() => Name;
}

internal sealed class PlayerCacheQueue
{
    private readonly List<PlayerQueueItem> items = [];
    public IReadOnlyList<PlayerQueueItem> Items => items;
    public bool Running { get; private set; }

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
        if (Running || cancellation.IsCancellationRequested) return;
        Running = true;
        try
        {
            while (items.Count > 0 && !cancellation.IsCancellationRequested)
            {
                if (!await prepare(items[0], cancellation)) break;
                items.RemoveAt(0);
            }
        }
        finally { Running = false; }
    }
}
