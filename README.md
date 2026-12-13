# Vnite Game Cache (VGC)

Vnite Game Cache 是一个面向 Windows 与 NAS 游戏库的**持久游戏缓存与运行资产管理层（Persistent Game Cache & Runtime Management Layer）**：

- **NAS（如 SMB / fnOS）**：只读原始游戏主库（目录或 ZIP / 7z / RAR 压缩包）。
- **本地 SSD**：按需准备、可随时安全重建的高速运行缓存。
- **前端与工具分工**：适配 **Vnite 4.x**、**Playnite（可选 `net462` 适配器）** 与 **独立模式**；可选薄集成 **MTool**（翻译模板与译文保护）及 **ZScripter**（移动端打包导出与三方存档接回）。

---

## 核心架构与边界

- **无常驻后台守护进程（No Daemon）**：按启动/操作按需唤醒 `VniteGameCache.Agent.exe` 与 `VniteGameCache.Wrapper.exe`，游戏退出即收尾。
- **原生薄壳 + 内容寻址共享运行时**：每游戏独立入口 `launchers-v2/<guid>/VGC.Launcher.exe`（~117 KiB 静态 CRT Win32 C++ 薄壳 + 外层 Windows Job Object），通过 `runtime/current.json` 无缝拉起版本化共享运行时，实现双开单停互不干扰与免改快捷方式热升级。
- **单一数据源与状态存储**：SQLite（WAL 模式，Schema v6）集中维护游戏索引、多前端绑定（`game_frontend_bindings`）、启动配方与会话回执、存档配置与隔离区记录。
- **数据安全底线**：永不修改 NAS 游戏本体；隔离区中含疑似存档或本地独有译文的条目永不按保留天数静默删除；存档恢复与缓存切换采用同卷原子暂存/切换/回滚机制。

---

## 主要能力

1. **按需高速缓存与热启动**
   - 目录源使用 Robocopy 增量复制，归档源（ZIP / 7z / RAR）使用 7-Zip 按需解压并记录成员级基线；冷启动超过 1.7 秒弹出带封面、进度与取消按钮的延迟浮窗，热命中零弹窗秒开。
   - 重建成本感知的分层 LRU 清理（`Locked / Cold / Warm / Hot`）与超龄暂存目录回收。
2. **启动配方、短回执与多前端身份**
   - 记住“上次真正成功启动的入口与模式”（`Direct` / `TranslationPreferred` / `MTool`），会话落库结构化退出状态与一行短回执。
   - 支持 Vnite、Playnite 与无前端独立模式共享同一内部游戏身份与运行锁，并提供可逆安全还原中心（接管一致性检查、安全还原与撤销）。
3. **资产保护与跨端交接**
   - 内置轻量引擎指纹与零配置「存档雷达」（Save Radar）+ 可选退出后本地快照（与 Vnite 原生备份自动避让，不互相覆盖）。
   - MTool 本地译文（`ManualTransFile.json` / `TrsData.bin` / `MTool挂载翻译.txt`）在清缓存与重建前自动归档保护，支持目录与归档源。
   - ZScripter 跨端工作流：导出兼容引擎游戏包，并支持三方比对（导出基线 / PC 当前 / 移动端回传）的原子存档接回与撤销。
4. **双视图 WinForms 控制台（`.NET 10` 原生深色模式）**
   - 默认极简「玩家视图」（缓存盘空间、已缓存列表、释放空间、手动「今晚玩」队列、托盘驻留）与完整「专家视图」（批量管理、可执行程序管理器、修复中心、诊断与在线备份/恢复），自动跟随 Windows 系统浅色/深色主题。

---

## 运行环境要求

- Windows 10 / 11 x64
- **.NET 10 Desktop Runtime x64**（核心工程基于 `.NET 10 LTS`；Playnite 可选适配器基于 `net462`）
- Vnite 4.x（使用 Vnite 插件时）
- 7-Zip（使用 ZIP / 7z / RAR 压缩包游戏源时）

---

## 开发与构建入口

开始开发前请阅读：

1. [AGENTS.md](AGENTS.md) — 协作与工作树边界
2. [CONTRIBUTING.md](CONTRIBUTING.md) — 提交与代码规范
3. [HANDOFF.md](HANDOFF.md) — 最新版本状态与验收回执
4. [docs/v2-architecture-blueprint.md](docs/v2-architecture-blueprint.md) — V2 架构蓝图
5. [docs/decisions.md](docs/decisions.md) — 架构决策记录（ADR）

### 本地构建与验证

```powershell
# 1. .NET 10 解决方案还原、构建与全量回归测试
dotnet restore VniteGameCache.sln
dotnet build VniteGameCache.sln -c Release --no-restore
dotnet test VniteGameCache.sln -c Release --no-build

# 2. Playnite 适配器（net462，独立于 .sln）
dotnet build src\VniteGameCache.Playnite\VniteGameCache.Playnite.csproj -c Release

# 3. Vnite 插件测试与全量模块语法检查
Push-Location src\VniteGameCache.Plugin
npm test
npm run build
Pop-Location

# 4. 生成正式发布包（含 MSVC 原生薄壳、Playnite 适配器与 SHA256SUMS.txt）
.\scripts\build-release.ps1
```

> 发布脚本默认从 `Directory.Build.props` 读取版本号，输出至 `release/VniteGameCache-v<Version>-win-x64.zip`。依赖包版本由根目录 `Directory.Packages.props`（Central Package Management）统一管理。
