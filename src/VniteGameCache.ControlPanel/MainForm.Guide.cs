namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private void ShowGuide()
    {
        using var guide = BuildGuide();
        guide.ShowDialog(this);
    }

    internal static Form BuildGuide()
    {
        var guide = new Form
        {
            Text = "VGC 使用说明", StartPosition = FormStartPosition.CenterParent,
            Size = new Size(740, 660), MinimumSize = new Size(420, 350),
            Padding = new Padding(18), MinimizeBox = false, ShowInTaskbar = false
        };
        var content = new TextBox
        {
            ReadOnly = true, Multiline = true, WordWrap = true, ScrollBars = ScrollBars.Vertical,
            Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, BackColor = guide.BackColor,
            ForeColor = guide.ForeColor, Text = GuideText.ReplaceLineEndings()
        };
        guide.KeyPreview = true;
        guide.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Escape) return;
            e.SuppressKeyPress = true;
            guide.Close();
        };
        guide.Controls.Add(content);
        content.Select(0, 0);
        return guide;
    }

    private const string GuideText = """
        五个日常场景

        玩家列表可双击或按 Enter 确认启动，右键查看全部操作。悬停按钮或菜单，底栏立即显示完整说明。
        Ctrl+F 搜索当前视图，Alt+P 开关玩家预览，F1 打开说明，Esc 关闭说明。只选中游戏预览不会访问 NAS。

        1   本地秒开与离线游玩
        在玩家视图选中已就绪的游戏，点「开始游戏」。想离线玩，先在联网时加入「今晚玩」并开始预缓存。确认本地文件齐全后，在「启动策略 ▾」选纯本地离线，VGC 启动时不唤醒 NAS。游戏或第三方工具仍可能自行联网。刷新源状态、严格校验或补缓存可能访问 NAS。

        2   切换薄壳与停止游戏
        退出游戏后打开「薄壳切换」，筛选已接管的 Vnite 游戏，先查状态再勾选切换。需要恢复旧入口时选「批量回滚 Legacy」。只有受支持的运行会话才能用「停止游戏」，请先保存进度。

        3   找回已有存档
        打开「存档雷达与时间线」，扫描已有存档，核对候选目录后确认为 Save Profile。先做一次手动快照，再按需启用退出后自动快照并保存设置。可编辑备注或固定重要快照，已固定快照不占自动保留份数。回滚时先退出游戏，选对配置和时间点，恢复会完整替换目标目录。

        4   释放 SSD 空间
        常玩的游戏先设「固定保留」。在专家视图右键打开「本地差异与补丁」，默认勾选可备份的补丁和 Mod，按需勾选其他新增文件和译文，核对后备份，再点玩家视图的「一键释放空间」查看清理预览。同盘隔离不会立即腾出空间。重建缓存后可尝试还原匹配补丁。

        5   用 ZScripter 在 iPad 上接着玩
        对支持的游戏，选「发送到 ZScripter」，勾选需要的资产并选择已确认存档，导出到 Outbox。将本次导出的游戏装到 iPad。回传时将完整存档打包为 vgc-导出编号-return.zip，放入同一交接目录的 Inbox，点「接回存档」。先看比对结果，缺少基线或版本不符会暂停，两端都改过时确认后保留冲突副本。接回后若无新改动，可从 Imported 选择原包撤销接回。

        三条安全底线

        • VGC 把源库当作只读来源，不改 NAS 原件。交接目录和备份位置请与游戏源分开。
        • 自动清理跳过已识别的保护资产。含保护资产的隔离副本不会自动到期删除。未识别的改动请自行备份，固定保留不能替代备份。
        • 覆盖前核对事前备份。时间线恢复会先备份现有非空存档，目标缺失或为空时会跳过。薄壳保留首次回滚快照，回滚前请确认快照可用。

        使用技巧

        顶栏可在玩家和专家视图间切换。悬停查看操作提示，按 F1 重读本页，按 Esc 关闭说明。托盘图标可用时，点窗口关闭按钮会隐藏控制台。要完全退出，请右键托盘图标，选「完全退出」。
        """;
}
