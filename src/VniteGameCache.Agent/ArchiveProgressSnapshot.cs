using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using VniteGameCache.Caching;

namespace VniteGameCache.Agent;

internal sealed class ArchiveProgressSnapshot(string logRoot, Guid requestId)
{
    private string? lastPhase;
    private int? lastPercent;

    public static string GetPath(string logRoot, Guid requestId) =>
        Path.Combine(logRoot, $"archive-{requestId:N}.progress.json");

    public void Report(string phase, int? percent = null)
    {
        if (phase == lastPhase && percent == lastPercent) return;

        lastPhase = phase;
        lastPercent = percent;
        CacheProgressSnapshot.Write(GetPath(logRoot, requestId), new
        {
            RequestId = requestId,
            Phase = phase,
            Percent = percent,
            IsIndeterminate = percent is null && phase is ("checking" or "extracting" or "verifying"),
            UpdatedUtc = DateTimeOffset.UtcNow
        });
    }
}

internal static class SevenZipProgress
{
    private const int MaximumFrameLength = 4096;
    private static readonly Regex PercentPrefix = new(@"^\s*([0-9]{1,3})%(?:\s|$)", RegexOptions.CultureInvariant);

    public static async Task ReadAsync(TextReader reader, Action<int?> report)
    {
        var buffer = new char[1024];
        var frame = new StringBuilder();
        var overflow = false;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory())) > 0)
        {
            for (var index = 0; index < count; index++)
            {
                var value = buffer[index];
                if (value is '\r' or '\n')
                {
                    if (overflow) report(null);
                    else if (!string.IsNullOrWhiteSpace(frame.ToString())) report(ParseFrame(frame.ToString()));
                    frame.Clear();
                    overflow = false;
                }
                else if (frame.Length < MaximumFrameLength)
                {
                    frame.Append(value);
                }
                else
                {
                    overflow = true;
                }
            }
        }

        // An unterminated portion may be the start of a longer token; do not estimate from it.
        if (overflow || !string.IsNullOrWhiteSpace(frame.ToString())) report(null);
    }

    private static int? ParseFrame(string frame)
    {
        var match = PercentPrefix.Match(frame);
        return match.Success &&
               int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var percent) &&
               percent <= 100
            ? percent : null;
    }
}
