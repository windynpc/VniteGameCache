using System.Text.Json;

namespace VniteGameCache.Launching;

internal sealed record PreparationProgress(string Status, int? Percent = null, double? BytesPerSecond = null, TimeSpan? Remaining = null)
{
    internal static readonly PreparationProgress Waiting = new("正在准备缓存…");

    public static PreparationProgress Read(string root, string gameId, Guid requestId)
    {
        var archive = ReadJson(Path.Combine(root, $"archive-{requestId:N}.progress.json"), json =>
        {
            if (!json.TryGetProperty("request_id", out var id) || id.ValueKind != JsonValueKind.String ||
                !Guid.TryParse(id.GetString(), out var parsedId) || parsedId != requestId) return null;

            return Text(json, "phase") switch
            {
                "extracting" => new PreparationProgress("正在解压…",
                    json.TryGetProperty("is_indeterminate", out var indeterminate) && indeterminate.ValueKind == JsonValueKind.False &&
                    Number(json, "percent") is >= 0 and <= 100 and var percent && percent == Math.Truncate(percent)
                        ? (int)percent : null),
                "verifying" => new("正在校验…"),
                "checking" => Waiting,
                _ => null
            };
        });
        if (archive is not null) return archive;
        if (Path.GetFileName(gameId) != gameId) return Waiting;

        return ReadJson(Path.Combine(root, "robocopy", $"{gameId}-{requestId:N}.robocopy.log.progress.json"), json =>
        {
            if (Text(json, "phase") == "Verifying") return new PreparationProgress("正在校验…");
            if (Text(json, "phase") != "Copying") return null;
            var copied = Number(json, "copied_bytes");
            var total = Number(json, "total_bytes");
            var percent = copied is >= 0 && total is > 0 ? (int?)Math.Clamp(100 * copied.Value / total.Value, 0, 100) : null;
            var speed = Number(json, "bytes_per_second");
            var eta = TimeSpan.TryParseExact(Text(json, "estimated_remaining"), "c",
                System.Globalization.CultureInfo.InvariantCulture, out var remaining) && remaining > TimeSpan.Zero
                ? (TimeSpan?)remaining : null;
            return new PreparationProgress("正在复制…", percent, speed is > 0 ? speed : null, eta);
        }) ?? Waiting;
    }

    private static PreparationProgress? ReadJson(string path, Func<JsonElement, PreparationProgress?> read)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var json = JsonDocument.Parse(file);
            return json.RootElement.ValueKind == JsonValueKind.Object ? read(json.RootElement) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement json, string property) =>
        json.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double? Number(JsonElement json, string property) =>
        json.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;
}

internal static class PreparationFeedback
{
    public static readonly TimeSpan DisplayDelay = TimeSpan.FromMilliseconds(1700);

    public static async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> prepare,
        Func<Action, IAsyncDisposable>? show, CancellationToken cancellationToken,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = prepare(cancel.Token);
        if (show is null || pending.IsCompleted) return await pending;

        using var wait = new CancellationTokenSource();
        var threshold = (delay ?? Task.Delay)(DisplayDelay, wait.Token);
        if (await Task.WhenAny(pending, threshold) == pending || pending.IsCompleted || cancel.IsCancellationRequested)
        {
            wait.Cancel();
            return await pending;
        }

        IAsyncDisposable? feedback;
        try { feedback = show(cancel.Cancel); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return await pending;
        }

        await using var window = feedback;
        return await pending;
    }
}
