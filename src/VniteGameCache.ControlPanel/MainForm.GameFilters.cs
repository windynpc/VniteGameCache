using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private void ApplyGameFilters()
    {
        var rows = _allRows.AsEnumerable();
        var query = _searchBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(query))
        {
            rows = rows.Where(row =>
                Contains(row.Name, query) ||
                Contains(row.Issue, query) ||
                Contains(row.SourceRoot, query) ||
                Contains(row.CacheRoot, query) ||
                Contains(row.ExecutablePath, query) ||
                Contains(row.CandidatePrograms, query));
        }

        if (_onlyIssues.Checked)
        {
            rows = rows.Where(row => !string.IsNullOrWhiteSpace(row.Issue) || row.ManagedStatus != "已接管");
        }

        rows = ApplyComboFilter(rows, _managedFilter, "全部管理状态", row => row.ManagedStatus);
        rows = ApplyComboFilter(rows, _cacheFilter, "全部缓存状态", row => row.CacheStatus);
        rows = ApplyComboFilter(rows, _launchFilter, "全部启动模式", row => row.LaunchMode);
        rows = ApplyViewFilter(rows, _viewFilter.SelectedItem?.ToString() ?? "全部游戏");
        _gamesGrid.DataSource = rows.ToList();
        UpdateDetailsPanel();
        UpdateBatchBar();
    }

    private static IEnumerable<GameRow> ApplyViewFilter(IEnumerable<GameRow> rows, string view) => view switch
    {
        "需要处理" => rows.Where(row => row.ManagedStatus != "已接管" || !string.IsNullOrWhiteSpace(row.Issue) || row.LaunchStatus.Contains("失败", StringComparison.OrdinalIgnoreCase)),
        "接管残留" => rows.Where(row => row.AdoptStatus.Contains("接管残留", StringComparison.OrdinalIgnoreCase) || row.Issue.Contains("接管残留", StringComparison.OrdinalIgnoreCase)),
        "未接管" => rows.Where(row => row.ManagedStatus != "已接管"),
        "待接管" => rows.Where(row => row.AdoptStatus.Contains("待", StringComparison.OrdinalIgnoreCase) || row.AdoptStatus.Contains("需", StringComparison.OrdinalIgnoreCase)),
        "未缓存" => rows.Where(row => row.CacheStatus is "" or "未缓存"),
        "已缓存" => rows.Where(row => row.CacheStatus == "已缓存"),
        "启动失败" => rows.Where(row => row.LaunchStatus.Contains("失败", StringComparison.OrdinalIgnoreCase) || row.CacheStatus == "失败"),
        "目录失效" => rows.Where(row => row.Issue.Contains("目录", StringComparison.CurrentCultureIgnoreCase) || row.Issue.Contains("不存在", StringComparison.CurrentCultureIgnoreCase)),
        "重复记录" => rows.GroupBy(row => Normalize(string.IsNullOrWhiteSpace(row.ArchivePath) ? row.SourceRoot : row.ArchivePath), StringComparer.OrdinalIgnoreCase).Where(group => !string.IsNullOrWhiteSpace(group.Key) && group.Count() > 1).SelectMany(group => group),
        "已忽略" => rows.Where(row => row.ManagementIntent == ManagementIntent.Ignored),
        "已暂停" => rows.Where(row => row.ManagementIntent == ManagementIntent.Suspended),
        "最近游玩" => rows.Where(row => !string.IsNullOrWhiteSpace(row.LastPlayed)).OrderByDescending(row => row.LastPlayed),
        _ => rows
    };

    private void ApplyQuickView(string view)
    {
        if (_viewFilter.Items.Contains(view))
        {
            _viewFilter.SelectedItem = view;
        }
        else
        {
            ApplyGameFilters();
        }
        _tabs.SelectedIndex = 0;
    }

    private static IEnumerable<GameRow> ApplyComboFilter(
        IEnumerable<GameRow> rows,
        ComboBox comboBox,
        string allText,
        Func<GameRow, string> selector)
    {
        var selected = comboBox.SelectedItem?.ToString();
        return string.IsNullOrWhiteSpace(selected) || selected == allText
            ? rows
            : rows.Where(row => string.Equals(selector(row), selected, StringComparison.OrdinalIgnoreCase));
    }

    private static bool Contains(string value, string query) =>
        !string.IsNullOrWhiteSpace(value) && value.Contains(query, StringComparison.CurrentCultureIgnoreCase);

    private void SetSettingsStatus(VgcSettingsLoadResult health)
    {
        switch (health.Status)
        {
            case VgcSettingsHealthStatus.Healthy:
                _settingsStatus.ForeColor = SystemColors.ControlText;
                _settingsStatus.Text = $"正常；{health.SettingsPath}；更新时间 {health.Settings.UpdatedUtc?.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
                break;
            case VgcSettingsHealthStatus.Missing:
                _settingsStatus.ForeColor = ThemeColors.WarningText;
                _settingsStatus.Text = $"未生成共享配置；启动一次 Vnite 插件后自动创建：{health.SettingsPath}";
                break;
            default:
                _settingsStatus.ForeColor = ThemeColors.ErrorText;
                _settingsStatus.Text = $"异常（{health.Status}）；已阻止静默回退：{health.SettingsPath}";
                break;
        }
    }
}
