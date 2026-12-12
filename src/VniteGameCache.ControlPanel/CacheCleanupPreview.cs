using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private static CacheCleanupOptions ReadCleanupOptions(VgcSettings settings) =>
        new(settings.CacheMaxTotalBytes, settings.MinimumFreeSpaceBytes ?? CachePathSafety.DefaultMinimumFreeSpaceBytes);

    private async void ShowCleanupSuggestions()
    {
        try { await ShowLruPreviewAsync(ReadCleanupOptions(VgcSettingsStore.LoadRequired()), allowApply: false); }
        catch (Exception error) { MessageBox.Show(this, $"无法读取清理预览：{error.Message}", "缓存清理预览"); }
    }

    private async Task<bool> ShowLruPreviewAsync(CacheCleanupOptions options, bool allowApply)
    {
        var plan = await Task.Run(() =>
        {
            var factory = new SqliteConnectionFactory(new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath(), ReadOnly: true));
            return new CacheManagementService(factory, CreateCacheService(factory), VgcSettingsStore.LoadRequired().ProtectConfigFiles)
                .PlanCleanup(options);
        });
        if (IsDisposed || _shell.ExitRequested) return false;
        using var dialog = new Form { Text = "缓存清理预览", StartPosition = FormStartPosition.CenterParent, Width = 940, Height = 520 };
        var details = new TextBox
        {
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
            Text = FormatCleanupPreview(plan)
        };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        var close = new Button { Text = "关闭", DialogResult = DialogResult.Cancel, AutoSize = true };
        buttons.Controls.Add(close);
        if (allowApply && plan.RequiredReleaseBytes > 0)
            buttons.Controls.Add(new Button { Text = "按此规则释放空间", DialogResult = DialogResult.OK, AutoSize = true });
        dialog.CancelButton = close;
        dialog.Controls.Add(details);
        dialog.Controls.Add(buttons);
        return dialog.ShowDialog(this) == DialogResult.OK;
    }

    internal static string FormatCleanupPreview(CacheCleanupPlan plan)
    {
        var lines = new List<string>
        {
            $"按当前空间限制需释放 {plan.RequiredReleaseBytes / 1048576d:N0} MiB。",
            "温度按最近游玩或缓存刷新计算。7 天内 Hot，超过 7 天至 30 天 Warm，更久或无记录 Cold。",
            "先清理较冷缓存，同温优先低成本。估算依据为每秒 80 MiB 加每秒处理 400 个文件的开销。",
            "",
            "旧位 → 新位 | 温度 | 重建成本及依据 | 游戏"
        };
        foreach (var item in plan.Candidates)
        {
            var basis = item.RebuildCostBasis == RebuildCostBasis.Measured ? "实测完整准备" :
                $"估算，索引 {item.IndexedFileCount:N0} 个文件";
            lines.Add($"{item.PreviousRank,3} → {item.NewRank,-3} | {item.Temperature,-4} | " +
                $"{item.RebuildCostMilliseconds / 1000d:N1} 秒（{basis}） | {item.DisplayName}");
        }
        if (plan.Candidates.Count == 0) lines.Add("没有可清理的游戏缓存。");
        if (plan.Locked.Count > 0)
        {
            lines.Add("");
            lines.Add("Locked（不参与清理排序）");
            foreach (var item in plan.Locked)
            {
                var reason = item.Reason switch
                {
                    "pinned" => "已固定",
                    "cache_in_use" or "active_task" => "游戏运行或缓存任务中",
                    "active_stage_lease" => "同目录有准备暂存租约",
                    "save_protection_pending" => "存档保护待处理",
                    "source_unavailable" => "源目录不可用",
                    "cache_missing" => "缓存目录缺失",
                    "missing_file_index" => "缺少源文件索引",
                    "unsafe_cache_path" => "缓存路径不安全",
                    _ when item.Reason.StartsWith("translation_protection_blocked:", StringComparison.Ordinal) => "译文保护受阻",
                    _ => "暂无法确认清理安全"
                };
                lines.Add($"{item.DisplayName} | {reason}");
            }
        }
        return string.Join(Environment.NewLine, lines);
    }
}
