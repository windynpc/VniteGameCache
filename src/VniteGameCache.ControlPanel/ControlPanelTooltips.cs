using System.Text.RegularExpressions;

namespace VniteGameCache.ControlPanel;

internal sealed class ControlPanelTooltips : IDisposable
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Form, ControlPanelTooltips> Windows = new();
    internal static ControlPanelTooltips? For(Form form) => Windows.TryGetValue(form, out var tips) ? tips : null;

    internal ToolTip Tips { get; } = new()
    {
        IsBalloon = true, ShowAlways = true, InitialDelay = 250, ReshowDelay = 100, AutoPopDelay = 12000
    };

    private readonly Form _window;
    private readonly System.Windows.Forms.Timer _hover = new() { Interval = 100 };
    private Control? _target;
    private long _since;
    private bool _shown;
    private readonly Action<string?, string?>? _onHoverChanged;
    private readonly Dictionary<Control, string> _names = [];
    private object? _owner;

    // Named controls have changing content. Buttons and menus share the same action vocabulary.
    internal ControlPanelTooltips(Form window, params (Control Control, string Key)[] named)
        : this(window, null, named) { }

    internal ControlPanelTooltips(Form window, Action<string?, string?>? onHoverChanged,
        params (Control Control, string Key)[] named)
    {
        _window = window;
        _onHoverChanged = onHoverChanged;
        Windows.Add(window, this);
        foreach (var (control, key) in named) _names[control] = key;
        Bind(window);
        Tips.Popup += (_, e) =>
        {
            var control = e.AssociatedControl == window ? _target : e.AssociatedControl;
            if (control != null) Tips.ToolTipTitle = ShortName(NameOf(control));
        };
        _hover.Tick += (_, _) => CheckHover(_window.PointToClient(Cursor.Position), Environment.TickCount64);
        window.FormClosed += Release;
        window.Disposed += Release;
    }

    private void Bind(Control control)
    {
        if (control is ButtonBase || _names.ContainsKey(control))
        {
            SetCaption(control, EventArgs.Empty);
            if (control is ButtonBase) control.TextChanged += SetCaption;
            control.MouseEnter += EnterControl;
            control.MouseLeave += LeaveControl;
        }
        if (control is TabControl tabs)
        {
            tabs.ShowToolTips = true;
            foreach (TabPage page in tabs.TabPages) page.ToolTipText = Sentence(Describe(page.Text));
            tabs.MouseMove += TrackTab;
            tabs.MouseLeave += LeaveControl;
        }
        // A disabled child routes mouse movement to its nearest enabled ancestor.
        if (control.HasChildren) control.MouseMove += TrackDisabledChild;
        foreach (Control child in control.Controls) Bind(child);
    }

    private void SetCaption(object? sender, EventArgs args)
    {
        if (sender is not Control control) return;
        Tips.SetToolTip(control, Sentence(Describe(NameOf(control))));
        if (_owner == control) Enter(control, NameOf(control));
    }

    private string NameOf(Control control) => _names.GetValueOrDefault(control, control.Text);

    internal static string ShortName(string label) =>
        Regex.Replace(label.Split('\n')[0].Trim(), @"[（(]\d+\s*个?[）)]|，\d+ 个(?=）)|[▾▼▶→]", "").Trim();

    private static string Sentence(string text)
    {
        var end = text.IndexOf('。');
        return end >= 0 ? text[..(end + 1)] : text;
    }

    private void Enter(object owner, string name)
    {
        _owner = owner;
        var title = ShortName(name);
        Tips.ToolTipTitle = title;
        _onHoverChanged?.Invoke(title, Describe(name));
    }

    private void Leave(object? owner)
    {
        if (owner == null || owner != _owner) return;
        _owner = null;
        _onHoverChanged?.Invoke(null, null);
    }

    private void EnterControl(object? sender, EventArgs args)
    {
        if (sender is not Control control) return;
        ResetHover();
        Enter(control, NameOf(control));
    }

    private void LeaveControl(object? sender, EventArgs args) => Leave(sender);

    private void TrackTab(object? sender, MouseEventArgs args)
    {
        if (sender is not TabControl tabs) return;
        for (var i = 0; i < tabs.TabCount; i++)
            if (tabs.GetTabRect(i).Contains(args.Location))
            {
                Enter(tabs, tabs.TabPages[i].Text);
                return;
            }
        Leave(tabs);
    }

    internal static Control? DisabledAt(Control parent, Point location)
    {
        // Walk in z-order without relying on native hit testing of disabled windows.
        foreach (Control child in parent.Controls)
        {
            if (!child.Visible || !child.Bounds.Contains(location)) continue;
            return DisabledAt(child, child.PointToClient(parent.PointToScreen(location)));
        }
        return parent.Enabled ? null : parent;
    }

    private void TrackDisabledChild(object? sender, MouseEventArgs args)
    {
        if (sender is not Control parent) return;
        var next = DisabledAt(parent, args.Location);
        if (next == _target) return;
        ResetHover();
        if (next is null || string.IsNullOrEmpty(Tips.GetToolTip(next))) return;
        _target = next;
        Enter(next, NameOf(next));
        _since = Environment.TickCount64;
        _hover.Start();
    }

    internal void CheckHover(Point point, long now)
    {
        if (_target is null || !_window.Visible || !_window.Enabled || DisabledAt(_window, point) != _target)
        {
            ResetHover();
            return;
        }
        if (_shown || now - _since < Tips.InitialDelay) return;
        _shown = true;
        Tips.Show(Tips.GetToolTip(_target), _window, point.X, point.Y + 20, Tips.AutoPopDelay);
    }

    private void ResetHover()
    {
        _hover.Stop();
        if (_shown && _window.IsHandleCreated) Tips.Hide(_window);
        _shown = false;
        Leave(_target);
        _target = null;
    }

    private void Release(object? sender, EventArgs args) => Dispose();

    public void Dispose()
    {
        if (!Windows.Remove(_window)) return;
        _window.FormClosed -= Release;
        _window.Disposed -= Release;
        ResetHover();
        _hover.Dispose();
        Unbind(_window);
        Tips.Dispose();
    }

    private void Unbind(Control control)
    {
        if (control is ButtonBase) control.TextChanged -= SetCaption;
        control.MouseEnter -= EnterControl;
        control.MouseLeave -= LeaveControl;
        control.MouseMove -= TrackTab;
        control.MouseMove -= TrackDisabledChild;
        foreach (Control child in control.Controls) Unbind(child);
    }

    internal void BindMenu(ToolStrip menu)
    {
        // ToolStrip owns its native tip. Only the status line follows menu hover.
        menu.ShowItemToolTips = true;
        foreach (ToolStripItem item in menu.Items) BindItem(item);
        menu.ItemAdded += (_, args) => BindItem(args.Item);
        menu.ItemRemoved += (_, args) => Leave(args.Item);
        if (menu is ToolStripDropDown popup)
            popup.Closed += (_, _) =>
            {
                if (_owner is not ToolStripMenuItem item) return;
                for (ToolStrip? parent = item.Owner; parent is ToolStripDropDown drop; parent = drop.OwnerItem?.Owner)
                    if (drop == popup) { Leave(item); break; }
            };
    }

    private void BindItem(ToolStripItem? item)
    {
        if (item is not ToolStripMenuItem action) return;
        action.AutoToolTip = false;
        void Refresh() => action.ToolTipText = Sentence(Describe(action.Text ?? ""));
        Refresh();
        action.TextChanged += (_, _) =>
        {
            Refresh();
            if (_owner == action) Enter(action, action.Text ?? "");
        };
        action.MouseEnter += (_, _) =>
        {
            ResetHover();
            Enter(action, action.Text ?? "");
        };
        action.MouseLeave += (_, _) => Leave(action);
        BindMenu(action.DropDown);
    }

    internal static string Describe(string label)
    {
        var key = label.Split('\n')[0].Trim();
        if (key.StartsWith("今晚玩 (", StringComparison.Ordinal)) key = "今晚玩";
        if (key.StartsWith("批量", StringComparison.Ordinal))
            key = Regex.Replace(Regex.Replace(key, @"（\d+ 个）$", ""), @"，\d+ 个）$", "）");
        return key switch
        {
            "已缓存与独立游戏" => "查看本地列表，双击或按 Enter 确认启动，右键打开全部操作。仅选择不会访问 NAS。",
            "今晚玩" => "查看预缓存队列。加入时只更新本机偏好，启动预缓存可能访问 NAS。",
            "+ 添加游戏 ▾" => "登记目录或压缩包。选择网络来源时可能访问 NAS。",
            "隐藏预览" or "显示预览" => "切换本地预览并保存偏好，也可按 Alt+P。不探测 NAS 或改动存档。",
            "更多操作 ▾" => "打开存档、补丁、路由和移动端工具。写入前请核对目标和备份。",
            "存档时间线" => "查看本地存档配置和快照。恢复会写入存档，请先备份。",
            "本地补丁" => "查看本地差异和补丁归档。还原前需要核验，不用于存档恢复。",
            "打开缓存目录" or "打开本地缓存目录" => "只打开已验证的本机固定盘缓存目录。不会回退到 NAS，手动修改前请备份。",
            "游戏预览" => "只读本地封面、缓存图标和限量摘要。不会访问 NAS，补丁匹配仍需核验。",
            "？使用说明" => "查看常用操作、备份和回滚条件。也可按 F1 打开。",
            "切换到专家视图" => "打开完整游戏列表、批量操作、修复和诊断页。",
            "切换到玩家视图" => "回到已缓存游戏和今晚玩队列。",
            "打开控制台" => "从托盘恢复控制台窗口。",
            "完全退出" => "结束控制台，正在处理的玩家任务可能需要先收尾。",
            "缓存盘" => "显示缓存所在固定磁盘的总使用比例，包含其他程序占用。",
            "一键释放空间" => "先预览再确认，按近期使用情况清理可释放缓存。自动跳过固定项和识别到的保护资产。",
            "玩家搜索" => "按名称、状态、固定情况或策略筛选左侧列表。",
            "玩家列表" => "方向键切换本地预览，双击或按 Enter 确认启动，右键管理游戏。选择不访问 NAS，启动按策略读取源。",
            "开始游戏" or "启动" => "按当前模式和策略启动所选游戏。缓存未就绪时可能读取 NAS。",
            "停止游戏" => "请求停止受支持的运行会话。请先在游戏内保存进度。",
            "固定保留 ▾" => "为所选缓存设置自动清理豁免期限。重要存档仍需单独备份。",
            "启动策略 ▾" => "选择离线、智能或严格校验，也可调整全局默认值。离线只用缓存，严格校验可能访问 NAS。",
            "存档雷达与时间线" => "扫描已有存档，确认目录后可建立快照或恢复历史进度。",
            "薄壳切换" or "薄壳路由管理 (117 KiB v2)" or "打开薄壳路由管理…" => "管理已接管 Vnite 游戏的启动入口。切换前先停止游戏，回滚依赖首次快照。",
            "发送到 ZScripter" => "预览可导出的游戏和资产，按需打包给移动端。存档需另行选择。",
            "接回存档" or "接回移动端存档" => "对比导出基线、PC 和回传存档。双方都有改动时保留冲突副本。",
            "撤销接回" or "撤销移动端存档接回" => "从 Imported 选择回传包，恢复接回前的备份。接回后有新改动时停止。",
            "启动模式" or "修改启动模式" => "选择直接启动或翻译相关模式。翻译工具需已配置。",
            "添加目录" => "为独立游戏登记源目录和启动程序。选择网络目录会访问 NAS。",
            "添加压缩包" or "导入压缩包" => "从压缩包导入游戏，准备缓存时需读取源包。网络路径可能唤醒 NAS。",
            "今晚选择" => "输入名称或选择已接管、独立游戏，再加入今晚玩。",
            "今晚列表" => "查看预缓存顺序，选中条目后可移出队列。",
            "加入今晚玩" => "把所选游戏加入待缓存队列，稍后再开始复制。加入只写本机偏好，不读取 NAS。",
            "移除" => "从今晚玩移除所选条目，保留现有缓存。",
            "开始预缓存" => "依次准备队列中的游戏，读取源文件时可能唤醒 NAS。",
            "取消预缓存" => "请求停止预缓存，等待任务收尾。已完成的缓存会保留。",
            "请先选择一款游戏" or "请先选择一个游戏" => "先在游戏列表选中一项，再打开此菜单。",
            "永久固定（免自动清理）" => "持续跳过此游戏的自动清理，直到取消固定。",
            "临时保留 7 天" => "七天内跳过自动清理，到期后重新参与筛选。",
            "临时保留 30 天" => "三十天内跳过自动清理，到期后重新参与筛选。",
            "取消固定" => "移除固定保护，允许后续自动清理重新评估此缓存。",
            "纯本地离线（OfflineLaunch · 零 NAS 访问）" => "只用本地缓存启动，不探测 NAS 源。缓存不足时需先另行准备。",
            "智能 / 跟随全局（FastLaunch）" => "优先使用就绪缓存，按全局设置和缓存状态决定是否访问源。",
            "严格校验（StrictLaunch）" => "启动时加强源与缓存校验，可能唤醒 NAS 并延长等待时间。",
            "设置全局默认启动策略…" or "全局启动策略" => "设置跟随默认值的游戏如何检查源。严格校验可能访问 NAS。",
            "启动策略" or "修改启动策略" => "调整所选游戏的源校验策略。纯本地离线需可用缓存。",
            "数据库" => "查看登记数量，点击回到全部游戏。",
            "已缓存" => "查看缓存数和记录占用，点击筛选已缓存游戏。",
            "待处理" => "筛选未接管或存在问题的游戏。",
            "后台任务" => "打开缓存任务页，查看复制进度和近期活动。",
            "启动失败" => "筛选启动或缓存失败的游戏，按问题提示排查。",
            "跳过" or "跳过/残留" => "查看接管跳过项或残留问题，便于逐项处理。",
            "游戏管理" => "搜索游戏，管理缓存、启动入口和存档。",
            "缓存任务" => "查看复制进度和清理建议，可清除选中游戏的缓存。",
            "修复中心" => "检查接管和还原条件，先预览再修改启动入口。",
            "操作记录" => "查看本地日志和最近启动详情。",
            "设置与诊断" => "管理默认策略、状态备份和诊断工具。",
            "专家搜索" => "按游戏名、路径或启动程序过滤当前列表。",
            "视图筛选" => "按待处理、失败或最近游玩等条件切换列表。",
            "管理筛选" => "按已接管、未接管或独立游戏筛选。",
            "缓存筛选" => "按缓存准备、运行或失败状态筛选。",
            "模式筛选" => "按启动模式过滤游戏，保留现有配置。",
            "只看异常 / 未接管" => "仅显示有异常或尚未接管的游戏。",
            "刷新" => "重新读取控制台状态，源可达性需单独刷新。",
            "刷新任务" => "重读当前复制进度和最近活动。",
            "刷新源状态" or "刷新此游戏源状态" => "主动探测游戏源是否可访问，可能唤醒 NAS。",
            "诊断" or "查看诊断" or "验证缓存" => "查看游戏路径和缓存诊断，检查源路径时可能访问 NAS。",
            "导出复制诊断" => "打包复制任务的诊断信息，分享前请核对路径等隐私内容。",
            "启动前预检" => "预览启动条件和潜在问题，检查源时可能访问 NAS。",
            "自动修复" or "一键修复接管" or "接管" => "请求 Vnite 插件检测并接管启动入口，可能读取游戏源。",
            "手动修复" or "选择启动程序" or "选择游戏根目录" or "修改启动程序" => "手动指定游戏根目录或程序以修正启动配置，浏览网络目录可能唤醒 NAS。",
            "启动程序" or "启动程序管理" => "检查候选程序，可验证或更改默认入口。查找文件可能读取源。",
            "立即缓存" or "刷新缓存" => "请求准备本地缓存，可能读取 NAS 并占用 SSD 空间。",
            "核算实际占用" => "扫描目录统计实际占用，大型目录可能耗时。涉及网络路径时可能唤醒 NAS。",
            "导入结果" => "查看最近一次压缩包导入的处理结果。",
            "自动发现结果" => "查看插件最近自动发现压缩包的结果。",
            "清理 / 删除 ▼" => "选择清缓存、解除接管或删除记录。先核对选中项和存档备份。",
            "更多操作" => "展开当前选择对应的右键菜单，多选时显示批量操作。",
            "批量接管" => "请求 Vnite 接管选中的未接管游戏，可能读取游戏源。",
            "批量缓存" => "为选中的已接管游戏启动缓存任务，可能集中读取 NAS。",
            "批量诊断" => "汇总所选游戏的诊断信息，检查源时可能访问 NAS。",
            "批量重新接管" => "请求重新接管所选游戏，可能改写 Vnite 启动配置。",
            "批量忽略" or "批量永久忽略" or "永久忽略" => "将所选游戏标记为忽略，后续可取消忽略。",
            "批量暂停" or "暂停接管" => "暂停管理所选游戏，稍后可恢复管理。",
            "批量清除缓存" or "清除缓存" or "清除选中缓存" => "清理所选本地缓存，默认移入隔离区。同盘隔离不会立即释放空间，请先备份重要资产。",
            "批量清除接管属性" or "清除接管属性" or "清除 VGC 启动设置（保留记录）" => "清除 Vnite 中的 VGC 启动设置，保留管理记录。原生入口可能需要手动指定。",
            "取消选择" => "清除列表多选状态，保留游戏和缓存。",
            "批量扫描接管残留（Dry Run）" => "只预览所选游戏的接管残留，暂不清除启动设置。",
            "批量清除后重新接管" or "清除后重新检测" or "清除后重新检测并接管" => "清除旧启动设置后重新检测并接管，可能访问 NAS。",
            "批量解除 VGC 接管并删记录（保留缓存）" or "解除 VGC 接管并删记录（保留缓存）" => "先清除 Vnite 启动引用，再删 VGC 记录并保留缓存。请先核对存档和备份。",
            "批量仅删孤立 VGC 记录（高级）" or "仅删孤立 VGC 记录（高级）" => "仅删除无 Vnite 关联的孤立记录。有存档配置或活动隔离缓存时受限。",
            "批量解除接管" or "解除接管" => "将所选游戏标记为不再管理。请另行核对前端启动入口。",
            "游戏正在运行，停止后才能执行危险操作" => "先保存进度并退出游戏，再重新打开清理菜单。",
            "恢复最近隔离缓存" => "尝试将最近可恢复的隔离副本移回缓存位置，先核对当前目录。",
            "取消忽略" or "恢复管理" => "恢复所选游戏的管理状态，启动入口仍需核对。",
            "从 Vnite 删除（高级危险操作）" => "预览从 Vnite 游戏库删除条目的风险。请先备份前端数据。",
            "打开游戏根目录" => "在资源管理器中打开源目录，可能唤醒 NAS。",
            "定位游戏压缩包" => "在资源管理器中定位源包，可能唤醒 NAS。",
            "打开游戏缓存目录" => "打开本地运行副本，手动改动前请备份。",
            "重新扫描可翻译状态" => "重新识别翻译工具和游戏资源，读取源时可能唤醒 NAS。",
            "打开待接管向导" => "查看待接管游戏，按向导核对候选路径。",
            "查看历史" or "查看最近启动" or "查看最近启动详情" => "打开最近启动记录，核对启动过程和退出结果。",
            "薄壳路由 (117 KiB v2)" => "查看或切换此 Vnite 游戏的启动入口，运行中请先停止。",
            "切换为 v2 薄壳" or "批量切 v2 薄壳" => "为目标游戏切换到共享运行时薄壳，保留首次回滚快照。",
            "回滚为 Legacy 共享" or "批量回滚 Legacy" => "依据首次快照恢复旧共享启动入口，无法核验时请先检查状态。",
            "查询薄壳状态" or "查选中状态" => "检查目标游戏当前的启动路由，不执行切换。",
            "在新版 MTool 中添加游戏…" => "打开添加游戏所需的工具或位置，按提示完成配置。",
            "打开选中游戏 MTool 模板" => "定位所选游戏的 MTool 启动模板，修改前请备份。",
            "打开选中游戏 MTool EXE" => "定位所选游戏的 MTool 程序，核对启动路径。",
            "同步存档" => "将所选文件夹导入存档目录，先核对目标和备份。选择网络路径可能唤醒 NAS。",
            "本地差异与补丁" => "对照本地清单检查改动，可将识别的补丁备份到保险箱。还原会写入本地缓存，存档请用存档雷达。",
            "清理建议" => "查看空间和候选缓存，确认清理前核对固定项和存档。",
            "检查可还原性" => "检查是否有可用的原始启动信息，缺失时需手动处理。",
            "预览还原计划" => "列出可安全还原和需人工确认的入口，暂不应用。",
            "执行全部安全还原" => "应用通过检查的还原项，修改 Vnite 启动入口。请先预览计划。",
            "恢复上次接管状态" => "尝试撤销上次还原，依赖对应的接管状态备份。",
            "检查接管一致性" => "比对接管记录与前端启动配置，生成差异报告。",
            "一键安全修复" => "应用一致性检查允许的修复项，可能修改前端配置。",
            "打开一致性诊断" => "查看最近的接管一致性检查报告。",
            "打开接管诊断" => "查看接管结果和跳过原因。",
            "打开接管残留诊断" => "查看未清理的启动引用和残留报告。",
            "扫描过期记录" => "生成疑似失效记录报告，检查路径可能访问 NAS。不会自动删除记录。",
            "扫描重复游戏" => "生成疑似重复游戏报告，保留全部记录。",
            "刷新记录" => "重读本地日志，显示最近操作。",
            "打开日志目录" => "在资源管理器中查看日志，分享前请检查隐私信息。",
            "维护模式" => "切换维护标记，维护期间插件会跳过自动接管。",
            "备份状态" => "备份 VGC 管理状态。游戏存档请另建快照。",
            "恢复状态" => "从所选备份恢复管理状态，可能覆盖后续修改。游戏进度需单独恢复。",
            "撤销上次操作" => "用可用的上次操作备份恢复管理状态，不能撤销所有文件改动。",
            "发布校验" => "运行发布检查，核对构建和交付结果。",
            "自检报告" => "查看健康检查结果，排查配置和运行异常。",
            "打开项目目录" => "在资源管理器中打开当前解析到的项目位置。",
            "打开 MTool/MCenter" => "打开翻译工具，需已安装并可定位。",
            "生成 MTool Bridge 探针" => "生成桥接测试文件，用于验证 MTool 集成。",
            "打开 MTool 链接目录" => "查看 VGC 管理的 MTool 链接文件。",
            "路由筛选" => "按迁移状态和 MTool 模式筛选已接管的 Vnite 游戏。",
            "路由搜索" => "按游戏名或启动模式缩小当前列表。",
            "路由勾选" => "勾选本次要处理的游戏。执行前请核对当前可见的勾选项。",
            "全选当前" => "勾选当前筛选结果，尚未执行路由切换。",
            "清空选择" => "取消勾选，保留现有启动路由。",
            "取消执行" => "请求取消后续操作，等待当前项收尾。已完成项需单独回滚。",
            "关闭" => "关闭路由管理窗口，已执行的变更仍保留。",
            "扫描已有存档" => "查找本地已有存档候选，核对目录后再登记。",
            "确认为 Save Profile" => "登记选中目录作为存档配置，确认它只包含需要保护的文件。",
            "存档配置" => "选择要查看历史、设置快照或恢复的存档目录。",
            "所选 Profile 退出后自动快照" => "为所选配置启用受支持会话退出后的快照，点击保存设置生效。",
            "保留数" => "设置自动快照保留数量（1 至 10），已固定快照不计入份数。",
            "保存设置" => "保存所选存档配置的自动快照开关和保留数。",
            "只看已固定" => "只显示带星标的节点，差异仍与完整时间线的上一份有效存档比较。",
            "编辑备注" => "编辑选中快照的本地备注，留空可清除。",
            "节点备注" => "输入最多 120 个字符，首尾空白会移除。",
            "保存备注" => "保存本地备注，留空清除，保持固定状态。",
            "固定 / 取消固定" => "固定后自动轮换会保留此快照，取消后重新参与轮换。手动备份不参与轮换。",
            "立即手动快照" => "备份所选配置的当前存档，建议先保存并退出游戏。",
            "恢复选中快照" => "完整替换目标存档。先备份现有非空存档，目标缺失或为空时跳过事前备份。",
            "打开快照目录" => "打开所选快照的存放目录，手动移除文件会影响恢复。",
            "重新扫描" => "对照本地记录核查缓存差异，无需访问 NAS 源。",
            "差异列表" => "逐项勾选补丁、其他新增文件或译文。存档请使用存档雷达，无法核验的项目不可选。",
            "仅选补丁" => "只勾选可备份的补丁和 Mod，清除其他勾选。",
            "全选可备份项" => "勾选可备份的补丁、Mod、其他新增文件和译文。",
            "清空勾选" => "取消本次所有勾选，不删除文件。",
            "备份补丁到保险箱" => "重新扫描核验后，仅将勾选的文件备份到保险箱。存档请用存档雷达。",
            "还原匹配补丁" => "核验后将匹配补丁写回缓存，先备份已有目标。发现其他改动或无法验证时停止。",
            "包含游戏本体（取消后仅导出存档）" => "打包本地游戏文件。取消后需选存档目录，译文和词典注入随本体关闭。",
            "包含已确认译文与补丁" => "将确认的翻译资产和补丁随本体打包，导出前请核对预览。",
            "注入 MTool 词典（实验性 · 仅写入导出 ZIP，不改 PC 缓存与 NAS 原件）" => "实验性地将词典译文写入导出副本，请先核对预计替换数。",
            "词典" => "选择可注入的 MTool 词典，需包含本体并启用注入。",
            "导出存档" => "选择一份已确认的当前存档随包导出，默认不包含。回传需对应的导出基线。",
            "压缩" => "Store 优先兼容，Deflate 可减小体积但需复测移动端兼容性。",
            "输出" => "选择交接目录的 Outbox 或本机目录，网络交接目录可能唤醒 NAS。",
            "更改交接目录" => "选择并记住交接根目录，网络位置可能唤醒 NAS。请与游戏源分开。",
            "导出 ZIP" => "按预览生成 ZIP，不改 PC 游戏缓存或 NAS 原件。包含存档时请妥善保管。",
            _ => ""
        };
    }
}
