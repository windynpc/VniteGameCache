using System.Text.Json;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private sealed record MToolTemplateProbe(string GameExecutableName, string LoaderRelativePath);

    private sealed record LaunchCandidateDisplayRow(
        string DefaultMark,
        string FileName,
        string Role,
        int Score,
        string Confidence,
        string Status,
        string RelativePath,
        GameLaunchCandidateRecord Candidate);

    private sealed record MToolArtifact(string Kind, string Path);

    private static string ContentSourceRoot(GameRow row) =>
        string.IsNullOrWhiteSpace(row.ArchivePath) ? row.SourceRoot : row.CacheRoot;

    private static bool ArchiveAwaitingExtraction(GameRow row) =>
        !string.IsNullOrWhiteSpace(row.ArchivePath) &&
        !File.Exists(Path.Combine(row.CacheRoot, ".vgc-archive-ready.json"));

    private static string DescribeGameSpaceUsage(GameRow row, bool allowSourceProbe = true)
    {
        var lines = new List<string> { "空间占用（不扫描游戏目录）：" };
        if (!string.IsNullOrWhiteSpace(row.ArchivePath))
        {
            if (!allowSourceProbe)
            {
                lines.Add("- 源压缩包：未探测（点击「刷新源状态」检查）");
            }
            else
            {
                try
                {
                    var source = new FileInfo(row.ArchivePath);
                    lines.Add(source.Exists
                        ? $"- 源压缩包：{ToMb(source.Length):N0} MB（当前文件大小；不属于缓存）"
                        : "- 源压缩包：不可访问");
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    lines.Add("- 源压缩包：无法读取大小");
                }
            }
        }
        lines.Add(Directory.Exists(row.CacheRoot)
            ? $"- 本地缓存：{row.CacheMb:N0} MB（数据库记录值，可能不是实时大小）"
            : "- 本地缓存：目录不存在；数据库记录值不代表当前占用");
        if (!string.IsNullOrWhiteSpace(row.GameId))
        {
            try
            {
                var factory = new SqliteConnectionFactory(new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath()));
                var entries = ActiveQuarantineForGame(factory, row.GameId);
                var present = entries.Where(entry => Directory.Exists(entry.QuarantinePath)).ToArray();
                lines.Add($"- 隔离缓存：{ToMb(present.Sum(entry => Math.Max(0, entry.SizeBytes))):N0} MB（{present.Length} 份，隔离索引记录值）" +
                    (entries.Count == present.Length ? "" : $"；另有 {entries.Count - present.Length} 份目录不可访问"));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                lines.Add("- 隔离缓存：索引暂时无法读取");
            }
        }
        return string.Join("\r\n", lines);
    }

    private static string DescribeArchiveSourceSummary(GameRow row, bool allowSourceProbe = true)
    {
        if (!allowSourceProbe)
        {
            var preparation = ArchiveAwaitingExtraction(row)
                ? "尚未解压（点击「刷新源状态」检查源包可达性）"
                : "本地缓存已就绪（未探测源包）";
            return $"压缩包来源：未探测（本地优先模式）\r\n下次启动：{preparation}";
        }
        try
        {
            var source = new FileInfo(row.ArchivePath);
            var sourceStatus = source.Exists
                ? $"可访问（{ToMb(source.Length):N0} MB，源包本身不计入缓存占用）"
                : "不可访问；请检查磁盘连接或原路径";
            var preparation = ArchiveAwaitingExtraction(row)
                ? source.Exists ? "下次启动需要从源包解压到缓存" : "尚未解压，源包不可访问，暂时无法准备游戏"
                : source.Exists ? "下次启动可使用现有缓存" : "现有缓存可能可用；清理后无法从原路径重建";
            return $"压缩包来源：{sourceStatus}\r\n下次启动：{preparation}";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "压缩包来源：无法检查；请核对路径和访问权限\r\n下次启动：状态待确认";
        }
    }

    private static string DescribeArchivePreparation(string cacheRoot)
    {
        var markerPath = Path.Combine(cacheRoot, ".vgc-archive-ready.json");
        if (!File.Exists(markerPath)) return "尚未准备";
        try
        {
            using var marker = JsonDocument.Parse(File.ReadAllText(markerPath));
            if (marker.RootElement.TryGetProperty("PrepareDurationMs", out var duration) &&
                duration.TryGetInt64(out var milliseconds)) return $"{milliseconds / 1000d:N1} 秒（最近一次完整准备）";
        }
        catch (Exception error) when (error is IOException or JsonException) { }
        return "未记录（旧缓存可正常使用）";
    }

    internal sealed record GameRow(
        string StatusIcon,
        string Name,
        string GameId,
        string VniteId,
        ManagementIntent ManagementIntent,
        string ManagedStatus,
        string AdoptStatus,
        string CacheStatus,
        string LaunchStatus,
        string Issue,
        string LaunchMode,
        long CacheMb,
        string LastPlayed,
        string SourceRoot,
        string CacheRoot,
        string ExecutablePath,
        string ShortcutPath,
        string CandidatePrograms,
        string TranslationStatus = "",
        string LaunchEvidence = "",
        string ArchivePath = "",
        [property: System.ComponentModel.Browsable(false)] SessionExitStatus LaunchExitStatus = SessionExitStatus.Unknown,
        string LaunchPolicy = "智能",
        string PinStatus = "");

    internal sealed record AdoptDiagnostics(
        string Status,
        string Reason,
        string Message,
        string Error,
        string TimestampUtc,
        int AdoptedCount,
        int CandidateCount,
        int RemainingCount,
        List<string> Roots,
        List<AdoptCandidateItem> Candidates,
        List<SkippedAdoptItem> Skipped);

    internal sealed record AdoptCandidateItem(string GameId, string Name, string SourceRoot, string ExecutablePath, string Status);

    internal sealed record SkippedAdoptItem(string GameId, string Name, string SourceRoot, string Reason, List<string> Candidates);

    internal sealed record TakeoverResidueDiagnostics(
        string Status,
        string Reason,
        string Error,
        string TimestampUtc,
        int ResidueCount,
        List<TakeoverResidueItem> Residues);

    internal sealed record TakeoverResidueItem(
        string GameId,
        string Name,
        string SourceRoot,
        string LauncherPath,
        string ShortcutPath,
        List<string> Evidence);

    private sealed record ObsoleteCleanupPlan(
        List<CleanupCandidate> DeleteCandidates,
        List<ManualReviewItem> ManualReviewItems,
        int TotalGames);

    private sealed record CleanupCandidate(GameRecord Game, string Kind, string Reason);

    private sealed record ManualReviewItem(string Kind, string DisplayName, string Reason);
}
