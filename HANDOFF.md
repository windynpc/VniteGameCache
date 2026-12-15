# VniteGameCache 维护交接给反动力

请作为第二维护者接手。第一轮先用独立检出建立构建和测试基线，再回执。后续可以负责缺陷复现、测试和提出修复。

## 项目入口

- 仓库 https://github.com/windynpc/VniteGameCache
- 已核对的本地检出 `共享源码仓库`
- 本地 `main` 的 HEAD 是 `fc36dbc`，已知发布基线是 `v0.2.10-beta.1`。先记录实际分支和提交。原检出的研究记录已迁入共享检出的 `docs/research`。
- 从 `README.md`、`CONTRIBUTING.md`、`VniteGameCache.sln` 和仓库已有 CI 配置开始。部署目录历史位置为 `<本机部署根目录>\dist\current\bin`，检查时区分源码、构建产物和实际安装。

## 第一轮接手

1. 在独立工作目录中按仓库说明构建和运行 Release 测试。已有 .NET 测试入口为 `dotnet test VniteGameCache.sln -c Release --no-build`，应先完成 Release 构建。插件按仓库指定的目录和命令验证。报告实际命令、成功项、失败项和跳过项。
2. 核对 NAS 游戏目录迁移到 ZIP 的现有计划。第一批工作是梳理只读预览所需的目录、容量、命名冲突、输出位置和可逆性。历史记录显示批量迁移尚未实现，先与当前源码对照。
3. 单列真实界面、RAR／NAS 性能和停止按钮的验收状态。需要复现时用隔离样本。生产游戏库、部署目录、NAS 原件和 GitHub 发布由后续明确任务处理。

## 回执

提交实际提交号、构建和测试结果、迁移现状及下一步建议。测试未跑通时写清缺少的环境或权限。第一轮验收以能独立复现构建和测试流程并指出未验证范围为准。


---

## 第二维护者接手与进展回执（2026-11-27）

### 1. 基线验证（`main` @ `fc36dbc`）
- 独立检出目录：`共享源码仓库`（部署目录 `<本机部署根目录>\dist\current\bin` 与生产库未触碰）。
- 工具链：.NET SDK `8.0.423`、Node.js `v24.6.0`、npm `11.5.1`、7-Zip `26.01 (x64)`。
- Release 构建：`dotnet build VniteGameCache.sln -c Release --no-restore` 通过（0 警告、0 错误）。
- .NET 测试：`dotnet test VniteGameCache.sln -c Release --no-build` 全部通过（**149 通过 / 0 失败 / 0 跳过**）。
- 插件验证：`src\VniteGameCache.Plugin` 下 `npm test` 与 `npm run build` 均退出码 0。

### 2. 新增：NAS 目录 → ZIP 只读预览（已修复 SQLite 只读并合入 `main`）
- 工作树与分支：`独立预览工作树`（`feat/dir-to-zip-dry-run`，提交 `7e35950` + `f0641d6`，已合并入本地 `main`，尚未推送远端）。
- 新增实现：
  - `src\VniteGameCache.LibraryImport\DirectoryToZipMigrationPreview.cs`：纯只读评估目录识别、容量与最低剩余空间核算、目标 ZIP 与跨源根命名冲突、输出目录重叠、ReparsePoint 跳过、存档/配置可变数据检测、非空缓存与可逆性提示。
  - `src\VniteGameCache.Persistence\Sqlite.cs` 与 `ArchiveSourceRepository.cs`：`DatabaseOptions` 增加 `ReadOnly = true` 模式（`SqliteOpenMode.ReadOnly` + `PRAGMA query_only = ON`，不创建目录、不切 WAL/synchronous）；无 `archive_sources` 表的旧库安全返回空集合。
  - `src\VniteGameCache.Agent\AgentProgram.cs`：新增只读子命令 `archive-migration-dry-run`（支持 `--library-root`、`--output-root`、`--db-path`、`--min-free-mb`、`--registered-only`），带 `--db-path` 时改走 `OpenReadOnlyFactory`，完全跳过 `MigrationRunner.Initialize()` 与 `RecoverStaleActiveTasks()`。
- 隔离回归测试：新增 4 项 `DirectoryToZipMigrationPreviewTests` + 2 项 `ArchiveCacheTests` CLI 测试（含 `FileAttributes.ReadOnly` 锁定隔离库、执行前后 SHA-256 哈希零变化、无 `-wal`/`-shm` 生成且超时活跃任务未被改写的严格只读验证）；Release 构建 0 警告 0 错误，全量 .NET 测试 **155 通过 / 0 失败 / 0 跳过**，插件 `npm test` / `npm run build` 均通过。

### 3. 仍未验证范围
- 已安装控制台与日常 Vnite 生产库的真实界面验收；
- 真实 RAR 游戏样本与 NAS → SSD 大包传输/解压性能；
- Vnite“停止游戏”按钮对 MTool BAT 模板及 `MTool_Game.exe` 派生进程树的端到端实测。

---

## 底座收口与部署／验收状态更新（2026-12-09）

### 1. 构建入口、发布边界与当前部署快照（`3bfc44e`）
- **唯一源码与构建入口**：`共享源码仓库`。严禁使用历史部署目录中的旧源码 `<本机部署根目录>\src` 进行编译。
- **本机部署与远端推送分离**：本机自用部署（从明确的本地提交导出并构建）与推送 GitHub（`origin/main`）属于两个独立动作；向远端推送仍须按当次任务明确授权执行。
- **当前运行部署快照**：`<本机部署根目录>\dist\current\bin` 已于 2026-12-08 替换为基于提交 `3bfc44e`（版本号沿用 `0.2.10-beta.1`）重新构建的 Agent、ControlPanel、Wrapper 及配套 DLL；部署前旧版 `bin` 备份于 `<本机部署根目录>\dist\bin-backup-before-3bfc44e-f61524e5`。Vnite 插件（`index.js` SHA-256 前缀 `8DD44F17DF67`）、MTool 与生产 SQLite 数据库未受本次 `bin` 替换改动。
- **独立校验清单**：当前 `bin` 部署快照的独立校验文件位于 `<本机部署根目录>\dist\current\SHA256SUMS.bin-3bfc44e.txt`（纳入 `bin/` 下 65 个有效运行文件，排除 33 个历史 `*.bak-*` 文件，合计 98 个文件；生成后已回读复验 65/65 匹配、0 不匹配、0 缺失）。外层既有 `SHA256SUMS.txt`（2026-10-30）不适用于校验本套 `3bfc44e` 快照。
- **组装方式差异与后续约定**：`3bfc44e` 本次采用“复制旧 `dist\current\bin` 并覆盖重建组件”的方式组装，因此历史 `*.bak-*` 文件仍留在当前 `bin/` 中（非本次重建的运行时依赖与配套文件亦沿用自上一版部署）。后续更新应改为从干净的发布产物目录组装，先核对运行时依赖、启动器与配置齐全后再执行整目录切换。

### 2. 历史目录与私有研究记录登记（暂不搬动）
- **旧版源码目录**：`<本机部署根目录>\src`（冻结于 2026-10-30；仅登记位置，暂不搬动）。
- **历史 `.bak-*` 备份文件**：`<本机部署根目录>\dist\current\bin` 下 33 个、`<本机部署根目录>\dist\current\plugin` 下 4 个，共 37 个（仅登记位置，暂不搬动）。
- **研究记录边界**：共享仓库已将误拷为单文件的 `docs/research` 恢复为规范目录 `docs/research/2026-10-30-single-game-record-delete-ux.md`（移位前后 SHA-256 校验一致）。`<本机部署根目录>\docs\research\` 下的其余 45 篇原始调研与验收记录包含本机路径与具体游戏名，继续仅保留在本机私有目录，不迁入共享 Git 仓库。

### 3. 停止按钮与 MTool 实测状态（历史实测与 Vnite 4.15.0 待测分列）
- **2026-10-23 历史实测（已复现，未通过）**：在旧版 Vnite 上对已就绪缓存、经 `TranslationPreferred` 回退到 `MTool_Game.exe` 的样本执行停止测试时，Wrapper 已成功附加 Windows Job Object；用户点击 Vnite「停止游戏」后，按钮切回「开始游戏」并记录 `game:stopped`（source `monitor`），但 Wrapper 与 `MTool_Game.exe` 均未退出。随后仅手动结束目标 Wrapper 进程，`MTool_Game.exe` 随之退出。该结果证明 Job Object 清理机制对已附加进程有效，当时故障点在于 Vnite 点击停止后未终止 Wrapper（完整原始记录存本机私有目录 `<本机部署根目录>\docs\research\2026-10-23-vnite-stop-button-real-retest.md`）。
- **Vnite 4.15.0 下一轮实机待测（第一优先级，先于目录→ZIP 批量迁移）**：在 Vnite 4.15.0 上优先使用两款已接管游戏复测：① 启动游戏 A 后，Vnite 是否将会话正确归属到 A；② 点击「停止游戏」时，这一局对应的 Wrapper PID 是否真的退出。仅当确认 Wrapper 已退出而游戏进程仍在运行时，才继续排查 Job Object；否则优先核查 Vnite 停止命令及 `monitorMode=process` / `monitorPath=VniteGameCache.Wrapper` 的匹配链路。
- **其余未验证范围**：`archive-migration-dry-run` 目前仅在隔离目录与测试库完成验证（尚未在真实 NAS 游戏库执行）；真实 RAR 样本、NAS → SSD 大包传输/解压耗时，以及已安装控制台的真实界面验收仍待后续进行。

---

## P0 实测回执：Vnite 4.15.0 停止按钮与 Wrapper PID（2026-12-09）

- **测试环境与监听模式**：Vnite `4.15.0` 使用**普通监控器（Polling monitor，界面显示「监控器：普通」，非增强模式）**；两个已接管、缓存 `Ready` 的样本条目均为 `launcher.mode = file`、`monitorMode = process`、`monitorPath = VniteGameCache.Wrapper`。
- **实测结果（两个样本均复现，不外推全库）**：
  - **样本 A（MTool BAT + `MTool_Game.exe`）**：点击「开始游戏」后，Vnite 创建了对应游戏会话并启动计时；Wrapper 成功附加 Job Object（`Assigned processes: 2`，覆盖 6 个 `nw.exe` 与 `MTool_Game.exe`）。点击 Vnite「停止游戏」后，按钮切回「开始游戏」，`app.log` 记录 `Game ... Exit` 与 `game:stopped (source: monitor)`，但本局 Wrapper 与全部 7 个子进程均仍存活，SQLite 仍为 `Running`。随后**仅单杀本局 Wrapper PID**，7 个子进程在 3 秒内全部退出，`Agent.exe runtime-state` 将状态恢复为 `Ready`。
  - **样本 B（非 MTool · Direct 对照样本）**：同为点击「开始游戏」后创建会话并计时，Wrapper 附加 Job Object（`Assigned processes: 1`，覆盖 `Game.exe`）。点击 Vnite「停止游戏」后，按钮切回「开始游戏」并记录 `game:stopped (source: monitor)`，但本局 Wrapper 与 `Game.exe` 仍存活。随后**仅单杀本局 Wrapper PID**，`Game.exe` 立即退出，状态恢复为 `Ready`。
  - **结论**：两个样本上的 Windows Job Object 均正常工作，可将其从这两个样本的首要排查项中移开。
- **源码边界与独立设计问题**：
  - 启动后计时归属正确，只说明 Vnite 为该游戏创建了会话；实测期间 `app.log` 未出现 `[Game] Updated active game info` 记录（即 `session.processStarted` 未被触发）。
  - 静态核对 Vnite `4.15.0` `app.asar` 与插件 `index.js`：Vnite `match(path)` 按含 `.exe` 的文件名（或精确完整路径）查表，而插件写入的是不含 `.exe` 的 `VniteGameCache.Wrapper`；不过本轮未直接拦截运行期传给 `native.terminateProcesses` 的实际参数。
  - 独立设计约束：Vnite `4.15.0` 使用 `Map<normalizedMonitorPath, gameId>` 存储 `known`，因此不能简单把全库所有游戏的 `monitorPath` 统一改为 `VniteGameCache.Wrapper.exe`（会造成键覆盖冲突）。
- **下一步验证路线**：
  - **优先验证路线 A（两条隔离测试条目）**：为各自 Wrapper 提供**唯一的实际可执行文件路径**（仅 `.lnk` 名称不同不算通过），确认 Vnite 监控器上报的是这两个不同路径，并分别验证「正常退出会停止计时」与「双开时点停止只结束目标条目 Wrapper、另一条目会话与进程不受影响」。
  - **暂缓路线 B**：`game:stopped` 仅表示会话结束事件，无法确认是用户主动点击了「停止」，且迟到事件可能误杀同一款游戏的新一局。

---

## 路线 A 隔离沙盒验证回执（2026-12-10）

- **测试环境与监听模式**：便携版 Vnite `4.15.0`（普通监控器 `Polling monitor` / 界面「监控器：普通」，数据库与日志均落在会话隔离沙盒内）。两条隔离 `TestGame` 条目分别指向各自独立的 Wrapper 实际可执行文件路径（`w1\VniteGameCache.Wrapper.exe`、`w2\VniteGameCache.Wrapper.exe`，`monitorMode = file`）。
- **验证结论（全项通过）**：
  - **不同路径归属**：便携版 `app.log` 的 `[Game] Updated active game info` 原文分别记录到 `...\w1\vnitegamecache.wrapper.exe` 与 `...\w2\vnitegamecache.wrapper.exe` 两个完整不同路径及其各自 PID，准确绑定至对应条目会话。
  - **正常退出自动停计时**：`TestGame`（8 秒）自然退出后，Wrapper 与 `TestGame` 全部退出（残留 `0`），`app.log` 自动记录 `Game ... Exit` 与 `game:stopped (source: monitor)`，界面按钮自动回到「开始游戏」。
  - **双开并发单停互不干扰**：两条条目长驻（300 秒）同时运行（4 个进程同时在线）时，仅点击条目 2「停止游戏」后，条目 2 的 Wrapper 与 `TestGame` 立即退出、`app.log` 仅记录条目 2 的 `Exit` / `game:stopped`，而条目 1 的 Wrapper 与 `TestGame` 仍保持运行。
- **隔离边界与清理披露**：
  - 本轮沙盒使用 `TestGame` 验证机制，因此生产环境下的 MTool 链路仍需在可回滚迁移原型验收通过后再做日常实机验证。
  - 沙盒初始化阶段调用 `index-game` 时曾向默认 `%LOCALAPPDATA%\VniteGameCache\manifests` 写入 2 个临时测试文件（`11111111-...json`、`22222222-...json`），收尾时已立即清除；后续沙盒轮次已显式传入 `--manifest-root` / `VGC_MANIFEST_ROOT` 彻底隔离。
  - 生产 SQLite 主库大小与修改时间前后完全一致（`8,577,024 bytes`、`2026-12-09T16:00:09.8785189Z`）。
- **下一步**：实现可回滚的每游戏独立 Wrapper 目录迁移原型（同一次构建的文件副本、暂缓硬链接），并完成「迁移两条隔离条目 → 双开单停 → 升级 Wrapper → 双开单停 → 恢复旧启动配置并验证可启动」五阶段端到端验收。

---

## 路线 A 可回滚独立 Wrapper 迁移原型与五阶段 E2E 验收回执（2026-12-10）

### 1. 原型实现与单测基线（`a19744f`）
- **实现模块**：`src\VniteGameCache.Plugin\per-game-wrapper-migration.js`（纯 Node 内置模块导出 `collectSameBuildRuntimeFiles`、`deployPerGameWrapper`、`readShortcutInfo`、`writeShortcut`、`migrateEntryToPerGameWrapper`、`upgradePerGameWrapper`、`rollbackEntryFromPerGameWrapper`），暂不改动 `index.js` 的生产接管行为。
- **架构决策**：`docs\decisions.md` 新增 `ADR-058`（每游戏独立目录 + 同一次构建文件副本 + 暂缓硬链接；排除 `ControlPanel*`、`TestGame*`、`*.pdb`、`*.bak*`、`integrations/` 与非 `win-x64` 运行时）。
- **每游戏目录占用**：单游戏仅复制 **24 个运行时文件（4,750,836 bytes，约 4.53 MB；升级后连同 `.vgc-wrapper-manifest.json` 合计 25 个文件 / 4,759,852 bytes）**。
- **自动化测试**：
  - `src\VniteGameCache.Plugin`：`npm run build`、`npm test` 全部通过（**5 通过 / 0 失败**，含 `tests\plugin-per-game-wrapper-migration.test.js`）。
  - `.NET`：`dotnet test VniteGameCache.sln -c Release --no-build` 全部通过（**149 通过 / 0 失败 / 0 跳过**）。

### 2. 便携版 Vnite 4.15.0 五阶段隔离 E2E 验收（全项通过）
- **沙盒条件**：便携版 Vnite `4.15.0`（普通监控器 `Polling monitor` / 界面「监控器：普通」），两条隔离 `TestGame` 条目（`Proto-1`：`aaaa1111-...`、`Proto-2`：`bbbb2222-...`，`launch_mode_override = Direct`），均通过 `--manifest-root` 将 Agent 清单写入隔离目录。
- **五阶段实测证据**：
  1. **阶段 1（Migrate 迁移两条隔离条目）**：通过，`ok: true`，两条条目分别部署独立 Wrapper 副本（`v1` `VniteGameCache.Wrapper.dll` SHA-256 `D963B4F8...`），`.lnk` 指向各自独立 `VniteGameCache.Wrapper.exe`，`monitorMode = file`、`monitorPath` 为各自完整路径，回滚快照（原 `.lnk` 目标、`monitorMode = process`、`monitorPath = VniteGameCache.Wrapper`）写入便携版 `PluginDB`。
  2. **阶段 2（v1 双开与单停）**：通过。双开启动 `Proto-1`（Wrapper `PID 38940` + TestGame `PID 41156`）与 `Proto-2`（Wrapper `PID 28600` + TestGame `PID 19060`），`app.log` 的 `[Game] Updated active game info` 分别记录到两个不同独立路径及对应 PID。仅点「停止游戏」关闭 `Proto-2` 后，`28600` 与 `19060` 退出并记录 `Game bbbb2222-... Exit` / `game:stopped (source: monitor)`，而 `Proto-1`（`38940` / `41156`）继续运行；再停止 `Proto-1` 后残留进程清零（`0`）。
  3. **阶段 3（热升级 Wrapper `v1 → v2`）**：通过。仅更新独立 Wrapper 目录副本（`upgraded: true`），两个独立目录中的 `VniteGameCache.Wrapper.dll` SHA-256 均变为 `v2`（`E21E4AC0ADE602FDF067349D203B7D9ABA50B4B35D439CCDB1245B36B38DA31B`），同时 `p1.lnk` / `p2.lnk` 修改时间与体积（`2614 bytes`）及 `monitorPath` 配置保持未改。
  4. **阶段 4（v2 双开与单停）**：通过。升级后再次并发启动 `Proto-1`（Wrapper `PID 27480` + TestGame `PID 44480`）与 `Proto-2`（Wrapper `PID 38984` + TestGame `PID 45292`），`app.log` 准确归属各自独立路径；仅停止 `Proto-2` 后 `38984` / `45292` 退出而 `27480` / `44480` 保持存活；停止 `Proto-1` 后残留进程清零（`0`）。
  5. **阶段 5（Rollback 回滚旧配置并验证可启动）**：通过。执行 `rollback` 后，两个独立 `wrappers\<game_id>` 目录全部清除，`p1.lnk` / `p2.lnk` 目标恢复为共享旧版 `shared-bin-v1\VniteGameCache.Wrapper.exe`，`monitorMode` / `monitorPath` 恢复为 `process` / `VniteGameCache.Wrapper`。随后在便携版 Vnite 界面直接启动 `Proto-1`，实测成功拉起共享 `shared-bin-v1\VniteGameCache.Wrapper.exe`（`PID 43244`）与 `TestGame`（`PID 32208`）；终止该 Wrapper PID 后子进程一并退出，残留进程 `0`。

### 3. 隔离审计与下一步边界
- **生产零触碰审计**：
  - 沙盒已完整清理，残留 `Vnite*` / `VniteGameCache*` / `TestGame*` 进程为 `0`。
  - 默认 `%LOCALAPPDATA%\VniteGameCache\manifests` 文件数保持 **19 个（零新增）**，2 个测试清单全部隔离在沙盒目录内。
  - 生产 SQLite 主库（`%LOCALAPPDATA%\VniteGameCache\data\vnite-game-cache.db`）大小与 `LastWriteTimeUtc` 完全未变（`8,581,120 bytes @ 2026-12-10T01:25:24.3054212Z`）。
  - `<本机部署根目录>` 与生产 `%APPDATA%\vnite` 均未触碰。
- **下一步**：本次沙盒使用 `TestGame` 验证原型链路；待用户与 Codex 复核本回执后，再决定面向生产环境的 `index.js` 接入与单一日常 MTool 游戏实机验收。

---

## 路线 A 生产插件接入、打包校验与便携版五项 E2E 回执（2026-12-10）

### 1. Codex 三项前置要求落实
1. **先存回滚快照，再改快捷方式与回滚先验再删**：
   - [per-game-wrapper-migration.js](src/VniteGameCache.Plugin/per-game-wrapper-migration.js) 新增 `preparePerGameWrapperMigration`、`migrateEntryTransaction`、`rollbackEntryTransaction`：迁移前先将原始 `local_doc` 与 `.lnk` 元数据以 `state = 'migrating'` 持久化至 `PluginDB`（中途失败重试时保留原始快照不被半迁移状态覆盖）；`GameDB` 写入失败时自动补偿恢复 `.lnk` 与 `GameDB`；回滚先校验原启动目标存在并回读确认 `.lnk` 与 `GameDB` 恢复成功，再删除每游戏独立目录。
   - 修复空 `Description` 配合 `WindowStyle = 7` 触发 PowerShell AMSI 拦截的问题（`description` 为空时不写入 `$sc.Description`）。
2. **单条目显式接入与打包安装同步**：
   - [index.js](src/VniteGameCache.Plugin/index.js) 接入 `per-game-wrapper-migration.js`，提供单条目显式 IPC（`vgc:per-game-wrapper-status` / `migrate` / `upgrade` / `rollback`）与 `per-game-wrapper-request.json` 控制命令，拒绝空值或批量 `game_ids`；并将独立 Wrapper 条目纳入 `migrateLaunchRoutes`、`isWrapperManagedLocalDocComplete` 与 `inspectVgcShortcut` 保护，防止重启或一致性修复误回退为共享 `VniteGameCache.Wrapper`。
   - `getLocalAppDataRoot()` 新增 `VGC_DATA_ROOT` / `--vgc-data-root=` 支持（未设置时与原 `%LOCALAPPDATA%\VniteGameCache` 完全一致）。
   - [build-release.ps1](scripts/build-release.ps1) 与 [install-vnite-plugin.ps1](scripts/install-vnite-plugin.ps1) 已同步打包、校验并安装 `per-game-wrapper-migration.js`。
3. **运行中停机延迟升级**：
   - `upgradePerGameWrapperSafe` 与 `index.js` 生命周期监听（`game:launched` / `game:stopped` + 启动兜底扫描）实现运行中自动返回 `deferred = true` 并登记待升级队列，待目标游戏退出后自动补升级。

### 2. 单测与正式打包验证
- **插件测试**：`src\VniteGameCache.Plugin` 下 `npm test` 与 `npm run build` 全部通过（**5 套件全绿**，[plugin-per-game-wrapper-migration.test.js](tests/plugin-per-game-wrapper-migration.test.js) 覆盖先存快照、中途写入失败补偿与重试、回滚失败保护、运行中延迟升级及 `index.js` 模拟 Vnite API 集成）。
- **.NET 测试**：`dotnet test VniteGameCache.sln -c Release` 全部通过（**155 通过 / 0 失败 / 0 跳过**）。
- **正式安装包校验**：运行 `scripts\build-release.ps1` 生成 `VniteGameCache-v0.2.10-beta.1-win-x64.zip`（SHA-256 `119228986B9D8196D18FF91525E8D185C251889782B403055347E00A869B7D90`）；核对 `SHA256SUMS.txt` 中 `plugin/per-game-wrapper-migration.js`（`A6278A2FECB5D95156C7E54FFB7D5AFBEDC624C0D4DD3433EA21E4BFA675DCB9`）匹配；使用 `scripts\install-vnite-plugin.ps1` 安装至便携版沙盒并通过 `node require(.../index.js)` 加载验证。

### 3. 正式打包插件便携版 Vnite 4.15.0 E2E（全项通过）
- **Check A（单条目显式迁移）**：通过 `per-game-wrapper-request.json` 仅迁移 `Pkg-1`（`cccc1111-...`），确认 `Pkg-2`（`dddd2222-...`）独立目录未生成；随后显式迁移 `Pkg-2`。干净发布产物每游戏仅 **18 个运行时文件 / 3,017,009 bytes（约 2.88 MB）**，`v1` `VniteGameCache.Wrapper.dll` SHA-256 为 `52E9A4DF...`。
- **Check B（`v1` 双开与单停）**：并发启动 `Pkg-1`（Wrapper `2140` + TestGame `40912`）与 `Pkg-2`（Wrapper `39868` + TestGame `24220`），`app.log` 分别记录两条独立路径；仅停止 `Pkg-2` 后 `39868`/`24220` 退出并记录 `game:stopped`，`Pkg-1` 保持存活。
- **Check C（运行中延迟升级 + 退出后自动补升级）**：`Pkg-1` 运行期间提交 `upgrade`（指向 `v2` `BBA52432...`），插件返回 `status: "deferred"`、`reason: "game_running"` 且 `Wrapper.dll` 仍为 `v1`；随后在 Vnite 界面停止 `Pkg-1`，残留进程清零且插件自动触发 `per_game_wrapper_deferred_upgrade_applied`，`Pkg-1` `Wrapper.dll` 变为 `v2`（`BBA52432...`）；对已停机的 `Pkg-2` 执行 `upgrade` 则立即完成升级。
- **Check D（重启持久化 + `v2` 启停）**：重启便携版 Vnite 后 `status` 确认 `Pkg-1` 仍为 `is_per_game_managed: true`、`state: "migrated"`、`v2` 哈希（未被 `activate` 回退）；界面以 `v2` 拉起 `Pkg-1`（Wrapper `7084` + TestGame `35444`）并正常停止清零。
- **Check E（回滚与旧版共享启动验证）**：执行 `rollback` 后，`wrappers\cccc1111-...` 被清除、`p1.lnk` 恢复指向共享 `bin\VniteGameCache.Wrapper.exe`、`monitorMode/monitorPath` 恢复为 `process/VniteGameCache.Wrapper`；界面拉起 `Pkg-1` 成功启动共享 `Wrapper.exe`（`42560`）与 `TestGame`（`18384`），单杀该 Wrapper PID 后子进程一并退出，残留 `0`。

### 4. 隔离审计与待办边界
- **未部署，未发现生产业务数据变更**：本轮**未部署**至 `<本机部署根目录>` 或生产 `%APPDATA%\vnite`，亦未推送 GitHub。沙盒收尾后残留进程为 `0`；默认 `%LOCALAPPDATA%\VniteGameCache\manifests` 保持 **19 个**、生产 SQLite（`8,589,312 bytes @ 2026-12-10T01:58:21.8179064Z`）与 `config\settings.json`（`575 bytes @ 2026-12-09T15:59:12.5865638Z`）在测试前后完全一致。**日志例外**：沙盒运行 Wrapper 时按默认配置向 `%LOCALAPPDATA%\VniteGameCache\logs\20261210.jsonl` 写入了几条沙盒运行日志，不涉及业务数据变更。
- **下一步**：待 Codex 与用户复核本回执并批准部署后，更新本地运行插件与二进制，再用一款日常 MTool 游戏完成实机体验验收（正常退出停计时、点「停止」结束本局、回滚后仍可按原方式启动）。

---

## Codex 复核问题修复回执（2026-12-10）

- **1. 修复已迁移条目时保留首次回滚快照**：`preparePerGameWrapperMigration` 在 `existingBackup && existingBackup.local_doc` 存在时（含 `state === 'migrated'`）始终保留首次迁移前的 `local_doc` 与 `original_shortcut`；`already_migrated` 快检同步核对独立目录 `VniteGameCache.Wrapper.exe` 与 `VniteGameCache.Wrapper.dll` 存在性，确保快捷方式损坏或文件缺失时触发修复而不污染回滚快照。
- **2. 进程探测失败闭环保护与旧版共享 Wrapper 检测**：
  - `probeWrapperProcessState` 改为三态返回（`running` / `stopped` / `unknown`）：`Get-CimInstance` 查询失败、异常或候选进程信息不可读时返回 `unknown`，`migrateEntryTransaction` 与 `rollbackEntryTransaction` 拒绝执行（`PROCESS_STATE_UNKNOWN`），`upgradePerGameWrapperSafe` 返回 `deferred`（`reason: 'process_probe_failed'` / `'process_state_unknown'`）。
  - 同时按命令行 `--game-id` 匹配正在运行的旧版共享 `VniteGameCache.Wrapper.exe` / `dotnet.exe`，防止插件重载前已启动的共享 Wrapper 在首次迁移时被误判为已停机。
- **回归测试**：[plugin-per-game-wrapper-migration.test.js](tests/plugin-per-game-wrapper-migration.test.js) 新增「迁移成功 → 损坏 `.lnk` 与删除 DLL → 修复 → 回滚恢复旧入口」、「进程探测异常 (`unknown`) 闭环推迟/拒绝」及「共享 Wrapper 按 `--game-id` 识别运行中」三组用例；插件 5 套件与 .NET 155 项测试全部通过。


---

## 路线 A 本机 MTool 验收与运行态收尾（2026-12-10）

- 首次单条目生产试点（`be204ea`，Vnite 4.15.0 普通监控器）：正常关闭游戏及 MTool 窗口后，Wrapper 自行收尾，Vnite 自动结束计时。点击 Vnite「停止游戏」时，本局 Wrapper、MTool 及游戏进程均退出，但 SQLite 仍显示 `Running`。显式回滚后，已验证同一条目能用原共享 Wrapper 启动 MTool；正常退出后 SQLite 恢复 `Ready`，手动结束了 Vnite 旧监听留下的会话。
- 修复提交 `530de04` 复用既有 `launch_sessions` 记录 Wrapper 会话 ID、PID 与启动时间。停止事件与激活兜底只处理有会话身份的记录，进程状态未知时跳过。Agent 再核验进程，事务只更新仍归属于同一会话的 `Running` 状态。旧版本留下且无会话身份的 `Running` 记录不自动推断。
- 干净发布包 ZIP SHA-256 为 `993DC57085229EC6A194140A356B9172607019699EE0BF206EEA954EC6BD8CFE`。插件 5 套件及 .NET 156 项通过。已备份旧运行目录与插件，部署后回读独立清单 `dist/current/SHA256SUMS.local-530de04.txt`，35 项匹配。仅重新迁移同一 MTool 样本，对照条目仍使用共享 Wrapper。
- 生产补测：Vnite 点击「停止游戏」后，本局跟踪的 9 个 PID 全部退出，Vnite 停止计时，SQLite 在 Vnite 记录退出后约 3.7 秒恢复 `Ready`，插件回执为 `recovered`。第二次停止后约 1.7 秒重开同一条目，新 Wrapper 与新会话身份均已确认，在延迟收尾窗口过去后仍为 `Running`。最后点停止，约 3.8 秒后恢复 `Ready`，无样本相关进程残留。
- 验收后样本保留独立 Wrapper，回滚快照仍可用。未扩大迁移或推送，压缩包暂存清理另行推进。


---

## P0 2.1 压缩包暂存回收（2026-12-10）

- 只在已登记缓存目录的安全父目录识别带 32 位 GUID 后缀的两类 VGC 暂存目录，计入 `StagingBytes`。既有 `Staging` 和 `.staging` 继续统计。自动与手动 LRU 应用入口会先回收超过 6 小时的暂存，再按释放后的用量决定是否清理游戏缓存。建议入口保持只读。
- 回收跳过活跃提取租约、近期写入、与已登记源目录或缓存重叠的路径，以及根或子树包含重解析点的目录。先核对整棵树，再清除普通文件的只读属性并删除。归档解压的失败／取消收尾复用同一删除逻辑。
- 隔离回归覆盖两类目录统计、超龄回收、近期目录及近期写入保留、活跃租约、只读文件删除、非 VGC 目录和重解析点保护。.NET 158 项与插件 5 套件全通过。
- 本轮仅本地提交。当前生产部署保持原样。历史待推提交中仍有本机布局路径，统一推送前需处理历史记录及当前路线图中的路径。


---

## P1 2.2 第 1 步：7-Zip 进度协议（2026-12-10）

- 归档冷准备在配置的日志根目录原子替换 `archive-<requestId:N>.progress.json`。Wrapper 请求沿用协议中的请求 ID，手动准备为每次调用分配 ID，热缓存命中不生成快照。Robocopy 保留原字段与路径，复用同一原子写入方法。
- 快照字段为 `request_id`、`phase`、`percent`、`is_indeterminate`、`updated_utc`。阶段为 `checking`、`extracting`、`verifying`、`ready`、`cancelled`、`failed`。仅在解压且收到有效完整帧时报告 0–100 百分比；分析不了的活动阶段明确标为不定进度。当前没有可靠采样以提供速度或 ETA。
- .NET 165 项与插件 5 套件全部通过。新增测试覆盖回车帧、截断与无效输出、并发快照隔离、取消后的只读暂存与租约清理；另以真实 7-Zip 和隔离 SQLite 验证冷准备产生请求级快照、热命中无快照。本轮提交待发布，尚未改动浮窗或启动配方。


---

## P1 2.2 第 2 步：延迟冷启动浮窗（2026-12-11）

- Wrapper 在 Agent 准备超过 1.7 秒时才建立窗口，支持 `VGC_DISABLE_PREPARATION_WINDOW=1` 与无界面测试注入。WinForms 使用 `ShowWithoutActivation` 与非激活窗口样式，准备完成、失败或取消时关闭，等待销毁后才进入游戏启动链。按请求 ID 读取归档及 Robocopy 快照，缺少进度时显示不定进度，速度与 ETA 只显示有效值。
- 插件在支持的 Vnite 版本上尝试通过 GameDB 只读取封面附件并缓存小图。图片不可用时保留标题。取消通过单次准备使用的私有管道通知 Agent，等待其结束并清理。归档取消清除只读暂存，目录复制沿用可重试的部分缓存与取消状态。
- 隔离 Windows 真窗口冒烟：慢解压样本验证标题兜底；正式包中抽出的独立 Wrapper 展示测试封面，窗口内进度从 37% 刷新到 68%。点取消后退出码 50，任务 `Cancelled`，无暂存或租约残留。用实际 7-Zip 重试成功；独立 Wrapper 的热命中准备约 247ms，无进度快照。首轮冒烟的少量 Wrapper 测试日志落到默认日志目录，其余测试数据在隔离目录。真实 Vnite 游戏的封面缓存与系统前台焦点未做独立实机对照。
- .NET 169 项、插件 5 套件通过。正式包的 35 项 SHA-256 复验通过；独立副本仍为 18 文件，比对旧包增加 37,185 字节，未纳入控制台、测试游戏或符号文件。Wrapper 依赖已是控制台安装前提的 .NET 8 Desktop Runtime。本轮未部署、未推送，启动路由与配方留待第 3 步验收。


---

## P1 2.2 第 3 步 启动配方与一行回执

- 复用 games、game_launch_candidates 与 launch_sessions。玩家已确认的候选优先。有效的同模式成功配方随后参与解析。缓存重建、配置入口变化、候选被禁用或文件指纹失效时重新解析。已成功的 MTool 配方在降级时保留。
- 会话保存实际模式、一行回执与降级或失败诊断，并更新匹配的候选成功记录。MTool 配方需要观察到目标游戏进程。原脚本保留既有执行行为。Wrapper 强制结束时保留待退出回执，运行状态恢复后可区分没有正常退出结果的会话。
- 控制台游戏详情增加「上次成功入口」与「最近一行短回执」。隔离测试覆盖热命中真实 Wrapper 启动并落库、配方复用与失效、明确的降级回执、冷准备、取消退出码 50、启动失败及运行会话身份保留。
- .NET Release 全量 174 项通过、0 失败、0 跳过。插件构建与 5 套件全绿。本轮仅本地提交。真实 Vnite 游戏封面读取、前台焦点及本机使用体验留待 2.2 联合验收。


---

## P1 2.2 本机联合验收与部署回执

- 从提交 c1ee242 干净导出，执行正式发布脚本。ZIP SHA-256 为 B1288FD04505CB3644DB8356A57CB25AFEBAB9697833B6E9A532F923A2C613F2。发布包 35 项与本机独立清单 SHA256SUMS.local-c1ee242.txt 的 35 项分别复验通过。切换前确认 Vnite 和托管游戏退出，备份运行目录与生产插件，另保留样本 Wrapper 与快捷方式副本。
- 通过生产插件的单条目 upgrade 同步原 MTool 样本。独立 Wrapper DLL 哈希与新共享包一致，快捷方式 SHA-256 未变，升级后 GameDB 仍识别同一独立监控路径，PluginDB 回滚快照仍在。独立目录计数仍为 1。
- A 通过。真实 Vnite 启动约 0.70 秒完成热准备，约 0.98 秒记录启动，采样未见准备浮窗。正常关闭游戏及同一会话启动的 MTool 伴随窗口后恢复 Ready，成功配方落库。新版控制台确认显示 MTool 成功入口和「SSD 缓存命中 → MTool 启动 → 游戏已退出」。
- B 部分通过。未缓存的已接管样本经 Vnite 启动，约 17.25 秒完成准备。观察到浮窗显示游戏标题和不定进度，随后窗口消失并启动游戏，正常关闭后恢复 Ready。未找到封面缓存文件，未确认缺失原因。Agent 生成了请求级 Robocopy 进度快照，但写在日志目录的 robocopy 子目录，浮窗在日志根目录读取同名文件，真实复制进度未显示。前台窗口采样存在空值且没有覆盖有效游戏焦点，焦点项待复验。
- 部署仍为 c1ee242。本次仅本地提交验收记录，等待确认后再处理冷启动缺项、发布及 2.3。


---

## P1 2.2 冷启动进度与封面补测

- 修复提交 70a5714。Wrapper 按启动请求从 robocopy 子目录读取目录复制快照，归档仍从日志根目录读取。插件通过 Vnite 4.15 的 GameDB 读取封面 WebP 附件，复用 Vnite 自带 sharp 转成有尺寸与容量上限的 PNG，Wrapper 继续只读缓存图。
- .NET Release 全量 174 项通过，插件构建与 5 套件通过。以干净发布脚本生成 ZIP，SHA-256 为 C8D82AD0E9AC2C66E5703A2C8A168C99340922D2C4991C6F621313E17779A7CE。发布及部署各 35 项哈希通过复验，旧部署已备份。仅升级既有 MTool 独立 Wrapper，DLL 与共享包一致，快捷方式哈希未变，监控路径及回滚快照复核通过。独立条目仍为 1。
- 真实 Vnite 目录冷启动约 21 秒。浮窗显示从 Vnite 生成的 144 × 184 封面，复制进度从 1% 刷新到 99%，速度和 ETA 随采样更新。准备结束后浮窗关闭，游戏完成启动，正常退出后恢复 Ready，无运行会话残留。
- 前台焦点仍待补测。窗口工具与原生采样均未取得有效的前台窗口句柄，无法实机判定弹出瞬间是否保留原焦点。现有非激活窗口配置未变。等待桌面可取得有效前台窗口后补采样，推送及 2.3 暂缓。


## P1 2.3 第一步 · 只读引擎指纹

- 2.2 使用普通推送发布，远端 main 回读为 d0aa2eb。2.3 第一步仅本地提交。
- 内置静态特征覆盖 RPG Maker MV/MZ 与 VXAce/VX/XP、Ren'Py、KiriKiri 2/Z、Unity、Wolf RPG、TyranoScript。输出主引擎、置信度、候选与相对路径证据。强度并列时主引擎保留 Unknown。MV/MZ 与 Ren'Py 的候选标记仅供后续筛选，兼容性仍需实测。
- Agent 新入口 engine-fingerprint 支持三选一。--game-id 读取现有 SQLite 目录索引，可指定 --db-path。--manifest-path 读取现有 Manifest。--archive-path 走已有 7-Zip 成员清单，保留原归档预览 JSON。控制台详情只读已有索引。无 Schema 变更，无目录扫描或归档解压。
- Release .NET 191 项与插件构建、5 套件通过。实测 Agent 可识别隔离 Manifest 与真实 ZIP，ZIP SHA-256 前后相同。2.3 第一步未推送、未部署。

### 2.3 第二步 · 存档雷达待确认方案

1. 仅对本次游戏缓存根和引擎推导出的存档子目录建立启动前基线。用户区限定到能关联本游戏的 AppData Local、LocalLow、Roaming、Documents 或 Saved Games 子目录。退出后以该会话的实际启停时间为窗复查，限制深度、条数和耗时，跳过重解析点、同窗其他会话歧义、日志、临时文件和已登记位置。无可靠路径时不扫描用户区。
2. 在现有游戏详情显示候选路径、变动时间与命中理由。一键确认复用 SaveProfileService 的 AddOrUpdate 与 Validate。以游戏 ID 和规范化路径去重，重试应返回同一条记录。自动发现只生成候选。
3. 已配置的 Vnite 原生备份继续负责其登记范围。VGC 仅对用户显式启用、已验证且未由 Vnite 同时管理的 Save Profile 做退出后本地快照。Vnite 覆盖范围未知时跳过自动快照。同一 Profile 串行比较内容指纹，内容相同不写，成功落盘后再登记并按保留份数清理。手动推回 NAS 单独确认。


## P1 2.3 第二步 · 存档雷达与可选快照

- Wrapper 在游戏进程启动前委托独立 Agent 做只读基线，最多等待 900 毫秒，超时跳过。正常退出先完成既有 Ready 路径，再发送本局时间窗。雷达与打包在独立进程完成，退出阶段有 8 秒硬截止。Wrapper 被强制终止且未送达完整时间窗时跳过本局雷达。
- 候选限当前缓存的常见存档子目录，以及 Vnite 已关联该游戏且位于用户区白名单下的路径。单文件关联只登记该文件。缓存目录可用引擎指纹解释高置信命中。每根限制深度 3、检查 1024 项，跳过日志、临时文件以及重解析点。控制台游戏详情提示候选，右键菜单「存档雷达」可确认并复用现有 Profile 登记。重复确认保留同一条记录。
- 每游戏可显式开启一个 Profile 的退出后本地快照，默认关闭，保留 1–10 份。插件只读取得 Vnite 原生备份使用的路径，覆盖重叠、旧结果、相对路径、链接或覆盖未知均跳过。实际写入前重新核对游戏空闲，单次数据量上限 32 MiB，快照操作预算 3 秒。内容相同跳过归档，仅清理同一 Profile 专用目录内的旧自动快照。遇到占用、超限或异常跳过并记录诊断。NAS 操作继续独立手动触发。
- Release .NET 198 项、插件构建与 5 套件通过。隔离 Agent 实测基线握手、模拟退出和候选报告。未推送、未部署，也未在生产 Vnite 启用快照。

### 2.4 前置只读盘点

- 在 11 个有效缓存根找到 3 份根目录 ManualTransFile.json，约 1.69、3.07、6.72 MB。另发现 A翻译.json、翻译文件.json、MTool挂载翻译.txt，以及同一缓存的 output 子目录中地点、其他、角色、组织、生物、物品六类词典 JSON。文件名及位置可以确认，生成工具与重建时的恢复规则仍待验证。
- 工具安装根未发现同名译文文件、TrsData.bin 或按词典命名的文件。工具根下存在 gameLib、gameSaveBackup、www 等目录，现有元数据不足以认定它们存有可恢复译文。盘点未改本机文件。


## P1 2.4 · 译文资产保护与逻辑分层

- 对 11 个有效缓存根的 12 项候选按对应 NAS 相对路径逐个比对 SHA-256。3 份 ManualTransFile.json、A翻译.json、翻译文件.json、MTool挂载翻译.txt 与 6 份 output 词典 JSON 均与 NAS 同路径文件一致。此次 0 项本地独有、0 项内容变化。词典与其他译文别名仅作为盘点记录，尚无证据用于自动识别本地生成规则。
- 目录源自动识别游戏根或已登记启动工作目录内的 ManualTransFile.json、TrsData.bin、MTool挂载翻译.txt。与 NAS 同路径内容一致则跳过；本地新增或修改先复制、校验 SHA-256 后发布每游戏独立资产清单，再允许 LRU、手动清除及干净重建继续。清单记录相对路径、SHA-256、体积、源索引版本、版本指纹与归档时间。LRU 不将这些已处理文件混入通用用户数据隔离。只读文件原属性保持，重解析点不跟随。
- 本地保护区为 VGC 数据目录下的 translation-assets。可配置 VGC_TRANSLATION_SIDE_ROOT，目标需先存在 .vgc-translation-backup-root 标记；按已登记源与缓存做路径重叠检查，再同步到独立命名空间。侧边同步失败会保留本地归档并阻止本次清理。侧边同步使用隔离目录验证，尚无真实 NAS 写入验收。
- 从源重建时核对现有索引指纹并复用源快速探测。只有目标缺失才写入，已存在同内容则跳过，目标不同或版本不明时保留归档并在准备结果和启动短回执中提示。干净重建绕过自动取回通用隔离副本。归档源缺少可证明的成员级原始内容基线，识别到相关资产时先阻止破坏性操作，未启用自动比较或还原。
- Release .NET 203 项与插件构建、5 套件通过。本轮仅本地提交，未部署、未推送。盘点过程未改动本机缓存或 NAS 原件。


---

## P1 2.3 / 2.4 本机部署与快速验收

- 从 d338e6a 干净导出并运行正式发布脚本，.NET 203 项与插件构建、5 套件通过。ZIP SHA-256 为 5BDFCC7C422BD90060E2E98B9AD599E9BAF1DC578E67F05F1ADDAC19891F2982。发布清单与部署独立清单 SHA256SUMS.local-d338e6a.txt 各 35 项复验通过；切换前确认 Vnite、控制台及托管游戏退出，备份原 bin、plugin、生产插件与样本独立 Wrapper。
- 仅对既有 MTool 样本执行单条目 upgrade。新版独立 Wrapper DLL 与共享包一致，快捷方式哈希不变，GameDB 独立监控路径及 PluginDB 回滚快照校验通过。独立迁移条目仍为 1。
- 生产控制台选中已有样本，确认显示 Wolf RPG 指纹、上次成功入口及最近一行短回执，详情查询可响应。通过更多操作打开存档雷达对话框，确认登记、可选快照与保留份数控件可见，未执行登记或开启快照。生产 Save Profile 数量切换前后均为 0。
- 退出闭环用新部署的 Wrapper、Agent 加隔离 TestGame 实测。真实状态从 Running 到 Ready，雷达报告约晚 33 ms，含 1 个由 RPG Maker MV 特征增强的候选。游戏正常退出，Profile 与快照均为 0。未运行生产游戏，未改生产存档和 NAS 原件。译文归档/还原沿用隔离自动回归，未对真实缓存执行清除或真实侧边 NAS 同步。
- 本轮仅本地提交回执。P2 2.5 仅拆分方案，待确认后实施。


## P2 2.5 前两步 · 玩家视图、托盘与调试设置

- P1 已普通推送，远端 main 回读为 1b8d693。备份分支保留在本地。
- 新装默认玩家视图，切换偏好独立保存。玩家视图提供缓存盘空间、已缓存列表、按现有空间限制释放缓存，以及本次控制台会话内的「今晚玩」队列。专家视图沿用原有管理、修复和诊断界面。现有 LRU 清理排序未改。
- 队列只接受显式选取，点击开始后顺序准备。点击取消沿用 Agent 的私有 stdin 取消信号，未完成项留在队列。启动时复核接管和运行状态。正常关闭或最小化可缩入托盘，托盘提供打开控制台与完全退出。完全退出在活动预缓存时先发送取消，再等待该任务收尾。
- 插件普通设置隐藏 testExecutablePath、testWorkingDirectory、testArgumentsRaw、autoRunValidationOnActivate。保留旧配置读取和测试 IPC。隔离插件测试覆盖隐藏字段、旧参数解析、启动时禁用旧自动验证标志。
- .NET Release 全量 206 项，插件构建与 5 套件通过。隔离桌面验证默认玩家视图、双向切换、保存偏好和真实关闭按钮隐藏窗口。完全退出的策略由单测覆盖。另用实际 Agent 确认取消退出码 50 且未创建缓存。本轮未部署、未推送。

## P2 2.5 第 3 步验收（2026-12-12）

- 自动清理在既有资格与保护检查后，按最近游玩和缓存刷新的较晚时间分层。7 天内为 Hot，超过 7 天至 30 天为 Warm，超过 30 天或无活动记录为 Cold。清理依次选 Cold、Warm、Hot，同层先选重建较快的项，成本相同时保持旧顺序。
- 完整目录冷准备成功后，将实际耗时存入已有 Ready 标记，并匹配当前源与缓存版本。旧缓存和缺少可靠耗时的条目使用索引体积 ÷ 80 MiB/s 加索引文件数 ÷ 400 文件/s，最低 1 秒。现有归档缓存 LRU 资格规则延续。
- Locked 包括固定、运行、活跃任务、暂存租约、未解决的存档保护或译文保护阻断等。暂存租约缺少游戏归属时保守保护同父目录。执行时复查资格并获取单游戏运行锁，保留存档隔离与译文归档完成后才删除的前置条件。
- Agent 的 cache-lru-suggest 与控制台预览展示同一批合格条目的旧排名、新排名、温层和成本依据，同时展示 Locked 原因。预览使用 SQLite 只读连接且不写预览文件。隔离验证确认主库、WAL 与文件清单未变。SQLite 可更新临时共享内存中的读取标记。
- 全量 .NET Release 测试 210 项通过，插件构建和 5 套插件测试通过。此次仅提交本地，生产部署与推送留待统一验收。

## P2 2.5 本机部署与实机核验（2026-12-12）

- 从 be3a555 干净导出运行发布脚本，.NET Release 210 项与插件构建、5 套测试通过。ZIP SHA-256 为 9343783F6AB9BF8D6D803C46588D7BDD168176C47149D2D6F51186C6C6FFF592。发布包和部署独立清单各核验 35 项。确认没有运行中的受管游戏及任务后，备份并切换共享 bin、plugin、生产插件，另留样本独立 Wrapper 和快捷方式的副本。
- 生产插件成功响应单条目 upgrade 和 status。独立迁移仍只有 1 条，快捷方式 SHA-256 不变，独立文件监控匹配且回滚快照仍在。样本的 18 个运行文件全与新版发布包匹配。Wrapper 主 DLL 与上一版字节相同，Caching DLL 已更新。
- 生产控制台首次进入玩家视图，确认 SSD 空间、11 个已缓存条目、释放空间入口和手动「今晚玩」队列。玩家和专家视图可双向切换，玩家偏好已回读。点击释放空间显示排名和成本预览，当前无需释放，窗口没有执行按钮。关闭控制台后窗口隐藏、进程留在托盘。桌面自动化未能操作托盘菜单，未实测「打开控制台」及「完全退出」按钮。测试启动的相关进程已收尾，结束时无 Vnite 或 VGC 进程残留。
- 真实库的 Agent 只读预览返回 11 个候选（Cold 6、Hot 5，均为估算），其中 8 条新旧排名不同。现场没有 Warm 或 Locked 候选，覆盖沿用隔离回归测试。预览前后主库和非空 WAL 哈希、已缓存目录存在性一致，未执行删除。生产插件已加载并响应命令，安装包设置定义中 4 个调试项确认移除。Vnite 设置页桌面采集超时，界面层未复核。
- 2.6 仅读既有索引。14 条有索引，检出 3 个 MV、3 个 MZ、2 个 Ren'Py 高置信候选。性能实验建议选择小文件密集、中等体积和低文件数对照。待确认后，仅在隔离副本用相同树内容比较 Robocopy、7-Zip Store ZIP 与 Deflate ZIP，校验文件路径、数量与 SHA-256，记录准备阶段、总耗时、归档字节和 SSD 峰值；每种至少三次并轮换顺序。跨端先用一个小体积 MZ 副本测试导入、读档与回传；引擎指纹仅用于筛选。此次未在 NAS 打包或改动原件。

## 2.6 · SMB 冷准备与跨端副本（2026-12-12）

2.5 已普通推送并回读 b385f1c。以下为隔离实测。原目录经 Robocopy /MT:8 复制，或从 NAS 临时目录用 7-Zip 直接解压 Store（-mx0）与 Deflate（-mx5）到新建空 SSD 目录。每轮次序依次为目录、Store、Deflate，然后每轮左移一位。每次准备后逐文件对照相对路径和 SHA-256，27 次全部一致。NAS 原件仅用于读取，压测未调用生产库及缓存。三款测试临时目录及压缩包均已清理。

表中每轮为准备秒数 / 校验秒数 / 合计秒数。中位数按各列独立计算。体积为源文件合计或压缩包逻辑 MiB，非实际网络字节。打包耗时只测一次，含从本地隔离副本写入 SMB 的时间。未采样 SSD 峰值。计时范围为缓存准备与额外全量校验，不含游戏进程启动。

| 样本 | 方法 | 文件数 | MiB | 打包秒 | 第 1 轮 | 第 2 轮 | 第 3 轮 | 准备中位秒 | 合计中位秒 |
|---|---|---:|---:|---:|---|---|---|---:|---:|
| S02 | Directory | 3075 | 617.6 | — | 11.90/9.23/21.13 | 18.13/9.34/27.47 | 10.35/9.36/19.71 | 11.90 | 21.13 |
| S02 | Store | 3075 | 618.3 | 29.61 | 20.77/1.86/22.63 | 19.44/1.71/21.15 | 19.23/1.78/21.00 | 19.44 | 21.15 |
| S02 | Deflate | 3075 | 536.9 | 10.814 | 15.37/1.75/17.11 | 8.61/4.71/13.32 | 7.83/4.10/11.93 | 8.61 | 13.32 |
| S01 | Directory | 4515 | 1306.2 | — | 30.60/10.70/41.30 | 21.33/10.77/32.11 | 21.76/10.87/32.63 | 21.76 | 32.63 |
| S01 | Store | 4515 | 1306.9 | 26.433 | 38.94/2.37/41.31 | 38.57/2.48/41.05 | 76.92/2.49/79.42 | 38.94 | 41.31 |
| S01 | Deflate | 4515 | 1024.7 | 28.665 | 26.15/2.53/28.68 | 26.19/2.45/28.64 | 44.66/2.51/47.17 | 26.19 | 28.68 |
| S12 | Directory | 216 | 428.7 | — | 6.03/0.66/6.68 | 4.46/1.41/5.88 | 4.26/1.50/5.77 | 4.46 | 5.88 |
| S12 | Store | 216 | 428.7 | 9.88 | 4.65/0.48/5.13 | 0.33/1.38/1.71 | 4.54/0.50/5.04 | 4.54 | 5.04 |
| S12 | Deflate | 216 | 107.3 | 18.092 | 2.12/0.76/2.88 | 1.44/1.42/2.86 | 1.44/1.39/2.82 | 1.44 | 2.86 |

仅保证应用目标目录为空。源校验与打包可能预热 Windows、SMB 或 NAS 页缓存，未清空系统缓存。S12 Store 第二轮准备仅 0.33 秒，S01 Store 第三轮达 76.92 秒。轮换与中位数只能减弱顺序影响。

本链路暂不建议统一转 Store。S02 含校验基本持平，S01 变慢，S12 收益不足一秒。Deflate 含校验中位数在三个样本中均最低，但 S01 单看准备阶段仍以目录更快。后续优先对高压缩率样本复测 Deflate，保留目录源。

S07 为 MZ 高置信候选。已在本机输出无压缩 ZIP，排除原存档、日志等，1814 个成员全部为 Store 并逐项核验哈希。等待 PC 副本新建测试存档、移动端导入读档、移动端另存、回传 PC 副本读档。跨端兼容性尚待实测。

## 2.6 最终验收 · ZScripter 手机端（2026-12-12）

- 用户实测确认，S05（RPG Maker MZ，约 909 MiB）通过飞牛 App 下载后成功导入 ZScripter，能正常启动和游玩。保留 S05 测试包供日常使用。
- S07 导入时提示游戏包不完整。原目录和 ZIP 均缺少独立的 data/ 目录，启动程序中可见 System.json 相关字符串，推测游戏数据封装在 Windows 启动程序中。提交 2634933 收紧了 MV/MZ 跨端候选判定，要求存在独立的 data/System.json 或 www/data/System.json。引擎识别与跨端候选提示分别判定。
- 本轮以手机端成功导入、启动和游玩完成验收。PC 与移动端之间的存档双向读写本轮未测，留待日常使用验证。本机继续使用 be3a555。

## 2026-12-12 V2 Phase 1 结构拆分验收

基线 6fe10de，开发分支 refactor/v2-architecture。蓝图见 docs/v2-architecture-blueprint.md。仅结构与打包调整，未部署、推送或合并，无数据库迁移。

- 1A a1d4243 发布包递归收录 lib 下的 JS，安装器校验后暂存切换，清理遗留模块。控制台指纹覆盖入口、元数据、迁移模块与 lib。
- 1B 186d981 插件入口保留生命周期和测试导出，拆出 31 个 CommonJS 模块。34 个测试导出保留，180 个函数经共享状态与模块路径规范化后逐一对照一致。
- 1C 472373e 控制台拆出 28 个 MainForm 分文件，菜单测试读取范围同步扩展，保留原断言。未做真实桌面逐项点击验收。
- 1D 本提交按职责拆分 Agent 命令、Wrapper 协调与进程启动监控、实体仓储和缓存规划执行。原有路由、协议与数据模型沿用。

四步分别通过 .NET 211 项、插件五套测试与构建。最终隔离发布 ZIP SHA-256 为 4004CC0BF8EBF85783B5CBCF1864D4BD23F9F5B84B1D12E133C1234FC8527881。清单 66 项复验通过，包内安装脚本隔离安装后插件 35 项哈希一致，Node 加载全部 33 个 JS 文件。模拟旧模块已清理，无关文件保留。另用隔离包验证嵌套模块安装和篡改拒绝。未在生产 Vnite 中激活。Phase 2 待审定。

## V2 Phase 2A · 绑定与身份

Schema 6 回填默认 Vnite 绑定，保留内部 ID，以触发器同步旧字段。显式前端按实例解析，源路径仅用于只读匹配。封面来源与存档覆盖分离，未知覆盖跳过自动快照。原先要求源匹配改写外部 ID 的用例改为防串写断言。正式构建 .NET 213 项、插件五套通过，隔离安装清单 66 项，加载 33 个 JS 文件。未迁移生产库。

## V2 Phase 2B · 独立会话

玩家视图与详情复用 GameSessions 和 Wrapper。独立导入不生成前端 ID，停止信号限定当前请求，由 Wrapper 终止所属 Job 并沿用退出收尾。正式包隔离测试使用合成目录和 ZIP，两个样本均无前端绑定，冷启动进入 Running，精确停止后 Ready，退出码 0，旧会话重复停止被拒绝。未操作生产前端或真实游戏。一次中间构建的延迟子进程测试未捕获第二个进程，保留断言重跑全量 214 项通过。插件五套、清单 66 项、33 个 JS 加载通过。

## V2 Phase 2C · 还原与阶段验收

2A 1fc5bb3，2B 52a2387，2C 本提交。仅开发分支。正式发布脚本三轮分别通过 .NET 213、214、214 项及插件 5、5、6 套。最终隔离 ZIP SHA-256 为 50F34B9B4C8985531AF0DDB39918A356B38E854F805C1633A762C6C65C280AE1。包清单 69 项、安装插件 38 项哈希通过，显式加载全部 36 个 JS（含延迟模块）。未安装至生产环境。未对真实桌面逐项点击验收。

隔离库中由两个不同外部 ID、不同前端实例调用正式 Wrapper，退出码均为 0，内部 ID、缓存目录、原 Vnite ID、两条绑定及 Ready 状态符合预期。未接入 Playnite 实际宿主。独立模式实测为 Direct 合成游戏，验证目录源和 ZIP 源。未以日常 MTool 游戏测试。

修复中心支持资格检查、预览、安全还原和撤销。仅写十个明确的启动与监控字段，保留链接及独立运行目录供撤销。执行持久暂停接管，记录逐项日志与回读状态。双层快照直退、空基线、冲突、运行或未知、用户设置保留、中断重试、静默写入失败、部分失败撤销均在模拟库验证。另以正式包插件、真实临时快捷方式、模拟 GameDB 和 PluginDB 验证 Managed → Detached → Managed。

只读统计以 266 个内部游戏为分母，前端离线时核对副本当前文档和原始备份，内部库以只读不可变连接取数。266 条均有备份，1 条通过结构检查，265 条原始启动路径为空（MissingBaseline），其余冲突与运行中均为 0。空路径不自动写回。未探测真实源文件可达性，不代表已验证可启动。实际执行还须校验文件与快捷方式。临时数据库及身份列表已清理。未还原生产条目，未部署、合并或推送。Phase 3 等待复核。

## V2 Phase 3A · 原生入口

MSVC x64 + Windows SDK，静态 CRT、asInvoker 清单与产品资源。独立路径 launchers-v2/<id>/VGC.Launcher.exe 只接受小写规范 GUID，运行时仅从同级安装根 runtime/current.json 选择 64 位十六进制构建目录。外层 Job 通过创建属性分配，不继承句柄。正式包与独立构建均为 119808 字节，SHA-256 5E635C3141D2D8265A05135FF502063DC702C3DA21D65E2941FC540396B98A15。隔离子进程验证 Job 归属和 ID 后返回 37，非法目录返回 13。全量 214 项、插件 6 套、发布清单 70 项通过。

### V2 Phase 3B

Legacy、独立副本和薄壳可按单条目切换，保留首次快照。共享运行时按内容寻址，单独发布并原子切指针，旧版本保留。进程识别、封面及存档覆盖支持薄壳。214 项 .NET 与 6 套插件测试通过，正式包清单 71 项、隔离插件 39 项。

### V2 Phase 3C · 便携版隔离验收

分支提交顺序为 3A d158457（原生入口）、3B 28332e8（三代迁移与共享版本）、3C 本提交（损坏版本拒绝切换、非法目录名回归与实测）。三轮分别通过 .NET 214/214、插件构建和 6 套测试。3C 仅增加测试及记录。末轮 ZIP SHA-256 为 173A85BE269542C56F17E1A7ED21D26489B966487F7C976AAE1E6ECE660D25AF，发布清单 71 项、隔离安装插件 39 项通过，薄壳大小及摘要同 3A。

使用 3B 正式包插件、3A/3B 两个独立发布目录和便携 Vnite 4.15.0 普通轮询监控器。三个合成条目、独立前端数据库及缓存库。测试插件经实际启动及停止 IPC 调用同一处理器，不含桌面点击或手工计时读数。

- 自然退出出现 Exit 和 game:stopped，缓存 Ready。三个条目均生成合成封面缓存，自然退出样本有 final 覆盖记录与无诊断错误的雷达结果。首局显式指定测试 Agent，后续取消环境覆盖，按版本目录启动 Agent。
- 双开单停仅目标进程树退出，另一局的薄壳、Wrapper 和游戏 PID 不变。A（7e4379b3）在线时切 B（260acd43），新局 Wrapper 与 Agent 均取 B，三份薄壳哈希和修改时间不变。停止返回立即重启，五秒后新进程树与另一局均为 Running。
- Robocopy 中断后 NotCached，重试可运行。切换合成夹具到归档源，7-Zip 解压中断后薄壳、Wrapper、Agent、7-Zip 均退出，未卡 Running。新鲜暂存保留，将该隔离目录及内容时间模拟为七小时前，清理命令回收 1 目录、2994 文件、12263424 字节，错误为零。重试后进入 Running，停止后三条均为 Ready。
- Legacy → v2 → v1 → v2 → Legacy，逐次回读监控配置，首次 original_shortcut、local_doc 一致，最终快捷方式恢复共享 Wrapper 和 process 监控。沙盒进程已退出。未部署、合并、推送或操作生产库与 NAS。原生入口重建另列后续，Phase 4 待复核。

## V2 Phase 4 · Playnite 适配器

PlayniteSDK 6.18.0 与 net462 参考程序集通过 .NET 8 SDK 编译。适配器为正式 ZIP 的可选组件，构建可用 SkipPlaynite 省略。安装脚本要求显式指定扩展目录，核对 SHA-256 后暂存安装。绑定按 Playnite 实例与游戏 ID 索引。共享 Wrapper 使用相同内部游戏 ID 和运行锁。游戏动作通过共享 Agent 查询本次 PID 对应的会话，转发标题和可读取的封面。SDK 的 PlayController 提供启动及退出回调，自定义停止动作通过游戏菜单发送会话级信号。

全量 .NET 215 项、插件构建与 6 套测试通过。ZIP 74 项、隔离安装 Vnite 插件 39 项通过校验。ZIP SHA-256 为 7168FBC923F6EDB4B7CF7F8D072FBA366439F0BE6CCD4228DD5D6BBDE8D8BFA1。隔离协议测试覆盖 Vnite/Playnite 双绑定共享缓存身份、切换模式、旧会话拒绝与解绑后独立身份。正式包进程测试覆盖自然退出、并发独立启动拦截、旧令牌拒绝、精准停止、解绑后独立启停与最终 Ready。真实 Playnite 宿主激活、菜单操作和宿主计时留待实机验收。Phase 5 待复核。

## V2 Phase 5A · 归档译文成员基线

用户已正式验收 Phase 4（dd82ff3）。真实 Playnite 宿主纳入后续联合实机验收。开发继续在 refactor/v2-architecture。

已解压成员按 7-Zip 清单、源路径/元数据和源修订绑定。仅译文与允许的可变目录成员计算 SHA-256，其余记录路径、长度与缓存时间戳。清理归档本地新增或修改译文，缺可靠基线阻止。相同版本缺失或仍为原基线时可恢复，版本或目标冲突保留资产包。归档干净重建先核对用户数据与成员版本，再暂存旧缓存、切换新缓存、失败恢复旧缓存。旧目录成功切换后清理；下次进入可识别中断。检测到非译文用户改动时保留缓存，提示复核。

正式 Release 221 项 .NET、6 套插件及构建、74 项 ZIP 清单（含 Playnite）和 git diff --check 通过。ZIP SHA-256 为 9D226B5526DF1010782B574CA754FBE450CE00873CD05CC9004F0E15D69E1D1E。隔离覆盖新增/改动、缺基线、原版或缺失目标恢复、版本及目标冲突、切换异常和取消回滚、隔离旧目录后中断恢复。本阶段未部署，未写入 NAS 原件或生产库。

## V2 Phase 5B · 发送到 ZScripter

Agent 提供 zscripter-export-preview / zscripter-export。玩家视图及游戏菜单提供发送入口，预览核对引擎、核心脚本、松散系统与地图数据并估算文件量。默认 Store ZIP，Deflate 标注待手机兼容复测。可导出到交接 Outbox 或本机目录。只在用户确认后加入选定的当前存档或已识别的译文与补丁，支持仅存档。导出时基线依据实际入包的存档内容产生，单独保存在本机。缓存是导出读取入口，SQLite 使用只读连接。

正式 Release 225 项 .NET、6 套插件及构建、74 项 ZIP 清单（含 Playnite）和 git diff --check 通过。ZIP SHA-256 为 A54D17B444622050BF3494A6C2A96BDA66BE2FF300B19B7C4C41509FCA1E0471。隔离 S05 结构样本验证根目录和 www/ 布局、ZIP 压缩方式和选项过滤；S07 结构样本验证缺 System.json、缺地图均拒绝。正式包 Agent 另以隔离库验证拒绝及成功导出，ZIP 全成员均为 Store，索引库和模拟源摘要未变。未部署或接触生产库，移动端实测留待联合验收。

## V2 Phase 5C · 移动端存档接回与 Phase 5 收口（2026-12-13）

5A 为 1a4d17f，5B 为 4e29da2，5C 为本提交。三笔均在 refactor/v2-architecture。Phase 4 已获用户正式验收。Playnite 真实宿主激活、菜单与计时排入后续联合实机。

交接根目录有 Outbox/、Inbox/、Imported/、Conflicts/。回传需对应本机的导出编号、所选游戏和版本指纹。手机提供完整存档 ZIP，用户用导出编号关联来源。PC 未变且手机更新时，预览确认后先保存并验证 PC 快照，再同卷切换存档目录，原包移入 Imported/。仅 PC 更新保留 PC，两端内容一致跳过，两端不同更新归档 PC 和 Mobile.zip，基线缺失或版本不符暂停。预览确认包含回传包摘要及两端存档指纹。撤销先核对当前进度与接回结果，后续修改会阻止覆盖。回传支持约定的游戏内 MV/MZ 或 Ren'Py 存档；实际手机回传布局和来源关联方式待联合实测。

正式发布脚本（scripts/build-release.ps1）最终通过 .NET 237 项（0 失败、0 跳过）、Vnite 6 套插件与构建、包含 Playnite 的 74 项 ZIP 清单逐项核对及 git diff --check。最终 ZIP SHA-256 为 E3A6D8CECEBB4531B4F7B5629901F0E5D0499236964A0205F161EDC3A94950C9。5C 首轮既有 LRU 只读文件清单用例失败。新样本的连接池清理已限于自身数据库，正式全量重跑通过。隔离回归包含三方判定、缺基线和版本变化、撤销和撤销阻断、中断切换的两种恢复、预览过期、路径/设备名拒绝及 ZIP 成员 CRC 校验。

最终正式包 Agent 使用两个本机隔离夹具。归档夹具验证原装译文去重、本地新增与修改、干净重建、安全清缓存、LRU 后重新解压恢复，源 ZIP 摘要一致。MZ 夹具验证缺 System.json 拒绝、Store 导出、移动端更新接回、Imported/ 归档、撤销恢复。隔离 SQLite 及模拟源文件摘要一致。

工作停在 Phase 5 收口，等待用户审阅。联合验收含真实 Playnite 宿主、控制台桌面交互、真实 ZScripter 往返及 Deflate 兼容性。脱敏核查、合并、推送和部署留待用户安排。本轮仅本地源码分支与隔离构建、测试，无生产库或 NAS 原件写入。

## V2 上线前闸口演练 · 第一闸口停止（2026-12-13）

用户已审阅通过 V2 五大阶段。计划验收的构建来自 af061a4，正式 ZIP SHA-256 与 Phase 5C 回执一致。预检开始时 refactor/v2-architecture 指向 af061a4，main 指向 6fe10de，工作树干净。git diff --check main..HEAD 通过。范围内共 14 笔提交。

**停止原因**：以只读文件句柄锁定生产 SQLite 主文件并复制到系统临时目录。复制时该库无 -wal 或 -shm。隔离副本的 migration_history 最大 schema_version 已为 6，预期为 5。副本含 266 条 games，266 条具有可用于 Vnite 回填的原始 external ID 字段。launch_sessions、save_profiles、archive_sources 的迁移前行数分别为 6、0、0。PRAGMA integrity_check 为 ok，foreign_key_check 为零行。这是副本的起始状态，未执行 Agent 迁移，也未将可回填数当作迁移后绑定验证。临时副本随预检退出清理。

依据任一项未通过即停的指令，逐提交新增行脱敏扫描与命中统计尚未执行。第二闸口全部未进入。未关闭应用、备份或替换生产文件、安装插件、迁移 MTool 样本或开展实机操作。本轮没有生产 SQLite 写入、NAS 原件改动、main 合并或 Git 推送。恢复演练须以可信的 Schema 5 历史副本作为输入，当前 Schema 6 库留在原位。

## V2 第一闸口补验 · Schema 6 溯源与逐提交脱敏（2026-12-13）

- main（6fe10de）的最高版本为 Schema 5。1fc5bb3 将 Game Frontend Bindings 挂在 Schema 6，当前分支保持该定义。生产副本使用 migration_history，schema_migrations 不存在，PRAGMA user_version 为 0。迁移记录为 006_frontend_bindings，应用时间 2026-12-12 22:37:39.582（UTC+8）。完整 SQL SHA-256 与 1fc5bb3 的 CRLF 构建文本一致，lf 与 crlf 校验差异已区分。可确认应用的是 Phase 2A 迁移，现有进程记录未能归因到具体可执行文件或调用。先前交接中“未迁移生产库”的表述不能用来判断生产库现状。
- 生产 SQLite 副本存在 16 张表，经 sqlite_master 枚举：archive_sources、conflict_records、directory_fingerprints、file_entries、game_frontend_bindings、game_launch_candidates、games、launch_sessions、migration_history、mutable_paths、operation_records、quarantine_entries、save_backups、save_profiles、task_records、tombstones。266 款游戏对应 266 条 vnite/default/Managed 绑定，内部 ID 和原 Vnite ID 逐条匹配。绑定未记录 last_verified_utc，迁移时间来自 migration_history。launch_sessions / save_profiles / archive_sources 分别为 6 / 0 / 0。
- af061a4 正式包摘要回读一致。Agent 对隔离 Schema 6 副本连续执行两次 game-list，退出码均为 0。迁移历史、游戏全行、绑定全行和三张业务表全行一致。历史备份中找到两份有 266 款游戏的 Schema 5 库，选一份隔离副本执行 5 → 6。内部 ID 与游戏全行不变，266 条绑定逐一正确，三张业务表原行数为 0 / 0 / 0 且内容一致。迁移后再执行一次 Agent，结果幂等。两份受测副本前后 integrity_check 为 ok，foreign_key_check 为 0。生产库与所用历史备份的主文件及存在的旁挂文件哈希一致，临时副本已清理。无版本撞车，沿用 Schema 6。

逐提交统计按新增文本行计数。同一行可落入多个类别。对照 266 个不同生产标题、本机用户名、803 个私有路径输入，并匹配通用绝对路径、本地文件 URI 与常见密钥特征。证据只保留计数及代码位置。

| 提交 | 新增行 | 标题 | 用户名 | 已知私有路径 | 通用路径候选 | 本地文件 URI | 密钥特征 |
|---|---:|---:|---:|---:|---:|---:|---:|
| a1d4243 | 130 | 0 | 0 | 0 | 0 | 0 | 0 |
| 186d981 | 4772 | 0 | 0 | 0 | 1 | 0 | 0 |
| 472373e | 5773 | 0 | 0 | 0 | 2 | 0 | 0 |
| cd7e96d | 3638 | 0 | 0 | 0 | 3 | 0 | 0 |
| 1fc5bb3 | 209 | 0 | 0 | 0 | 0 | 0 | 0 |
| 52a2387 | 325 | 0 | 0 | 0 | 0 | 0 | 0 |
| c794a7c | 464 | 0 | 0 | 0 | 0 | 0 | 0 |
| d158457 | 167 | 0 | 0 | 0 | 0 | 0 | 0 |
| 28332e8 | 288 | 0 | 0 | 0 | 0 | 0 | 0 |
| 009e1e4 | 23 | 0 | 0 | 0 | 0 | 0 | 0 |
| dd82ff3 | 351 | 0 | 0 | 0 | 0 | 0 | 0 |
| 1a4d17f | 453 | 0 | 0 | 0 | 0 | 0 | 0 |
| 4e29da2 | 580 | 0 | 0 | 0 | 0 | 0 | 0 |
| af061a4 | 751 | 0 | 0 | 0 | 0 | 0 | 0 |
| cba5797 | 8 | 0 | 0 | 0 | 0 | 0 | 0 |

6 行候选均已人工复核：1 行 Windows 系统目录回退值，4 行 7-Zip 默认安装路径，1 行控制台生成模拟游戏的路径。逐提交与累计 git diff --check 均通过。

第一闸口按补验范围完成。第二闸口未执行，等待用户放行。无部署、NAS 原件或生产 SQLite 写入、main 合并或推送。

## V2 第二闸口 · 本机部署完成，退出短回执未通过（2026-12-13）

- 干净构建来源为 13468b6。正式包全量 .NET 237 项、Vnite 插件 6 套及构建、74 项 ZIP 清单均通过。ZIP SHA-256 为 B4097F4B5C941FC23747F17548DE7DF4579C7800342EB6CD0D2389FD1F1817C5。
- 备份前确认 Vnite、控制台、已登记源与缓存内的游戏进程及 MTool 均无运行。独立备份与回读核验涵盖 VGC SQLite 主库（当时无 WAL/SHM）、旧 bin 27 项、旧 dist 插件 4 项、旧生产插件 4 项、Vnite 宿主数据库 95 项、配置 2 项、原副本目录 19 项和快捷方式 266 项。备份与清单在本机部署根目录的 update-backups/gate2-13468b6 下。使用正式包安装脚本切换生产插件，共 36 个模块加入口。共享运行时发布 18 项，指针为 ef0c3b231993c9ea5f465672b47b3f45bfcf46be23e80172747f4347cae3d0a8。独立部署清单逐项复验 125 项。验收期间使用维护模式阻止自动接管与归档发现，标记保留至验收收口。自动清理预检释放需求为零，实测后隔离区记录仍一致。
- 生产插件有新激活记录和单款迁移成功回执。唯一既有 Route A v1 样本换为 v2，旧副本通过哈希核对后退休，生产独立目录仅有 119808 字节薄壳。核对 Vnite 监控方式为 file 并指向对应薄壳，快捷方式目标和工作目录与薄壳一致。PluginDB 首次回滚快照中的原快捷方式和原本地文档逐值等于 v1 保存的原件。迁移后宿主快照只观察到该样本的本地路由变更，SQLite 其余 265 条游戏全行一致，266 个绑定及存档配置、归档源、隔离区记录一致。
- 已在实际 Vnite 游戏页面点击开始和停止。MTool 与游戏正常拉起，观测薄壳、共享 Wrapper、MTool 游戏进程及其 NW.js 进程共 9 个 PID，停止后全部退出。实际界面从停止按钮回到开始按钮，宿主记录 Exit 与 stopped。SQLite 会话在宿主 Exit 后约 4.3 秒完成，样本为 Ready，运行中条目为零。**退出短回执未过**。会话已结束，仍保存“SSD 缓存命中 → MTool 启动 → 等待退出”，退出码为空。宿主结束后由运行状态恢复收尾，尚未证实 Wrapper 来得及写入结束回执。
- 正式控制台打开并读出 Schema 6、266 款。玩家与专家视图已双向切换，玩家页独立启停按钮及发送到 ZScripter 入口可见。专家修复中心的检查可还原性、预览还原计划、执行全部安全还原、恢复上次接管状态四入口均可见。验收仅查看这些入口。本轮未操作 NAS 原件或执行全库还原。
- 第二闸口仍待退出短回执复验通过。当前保留已部署版本和单款 v2 路由供复验。未合并 main、未推送。

## V2 第二闸口复验通过 · 外部停止回执（2026-12-13）

- 修复提交 793ee46。已确认 Wrapper 停止的安全恢复路径在同一事务内写入 Ready、会话完成时间和终态短回执。保留启动、降级与译文提示，exit_code 仍为 NULL。定向回归覆盖仍在运行、进程状态未知、旧会话竞争、外部终止后的持久回执与控制台读回，以及重复恢复。全量 .NET 237 项、Vnite 6 套及插件构建通过。
- 从修复提交干净导出构建，正式 ZIP 74 项校验通过，SHA-256 为 946E17BEA22DD2C34F7DB45E1443C1B0F802716E68F083BB3AB1D80D7F4A1C18。版本化运行时新版本为 0868503893c1f5599a8aec9b62c0857371545fe0257193737b942137c4977547，共 18 项，经 current.json 原子切换。同步切换共享 bin，覆盖生产插件调用的 Agent 和控制台，生产插件文件逐项与新包一致。旧 bin、旧指针和独立部署清单保存在本机部署根的 update-backups/gate2-receipt-fix，125 项部署校验通过。唯一薄壳的 SHA-256 和修改时间切换前后及复验后均一致。
- 在生产 Vnite 对唯一 MTool 样本点击开始和停止。确认本次共享 Wrapper 从新版本运行时启动。观察到薄壳、Wrapper、MTool 游戏和 6 个 NW.js 进程，连同辅助进程共 16 个 PID，停止后全部退出。Vnite 回到开始游戏按钮，宿主 Exit 后约 3.6 秒 SQLite 恢复 Ready。SQLite 与新版控制台均读到“SSD 缓存命中 → MTool 启动 → 已停止并恢复 Ready”，数据库 exit_code 为 NULL。其余 265 条游戏记录全行与备份一致。
- 通过后移走维护标记并回读确认，恢复日常使用。Vnite 保持开启，需在激活时注册的自动任务下次正常启动时按原设置注册。无 NAS 原件修改、main 合并或推送。第二闸口已过，等待用户拍板。

## V2.1B + V2.1A 独立分支完成与隔离验收回执（2026-12-14）

- **分支与提交范围**：独立分支 `feat/v2.1-hardening-net10`（基于 `main` / `origin/main` 基线 `0346759`），共 10 笔实现提交（不含本回执提交）：
  - **V2.1B（框架与构建现代化）**：`9e18488`（16 个工程升级 `.NET 10 LTS` + CPM `Directory.Packages.props` + `Microsoft.Data.Sqlite 10.0.16` / `SQLitePCLRaw 2.1.14` + 单一版本源与路径修复；Playnite 保持 `net462`）、`e161d90`（抽出 `VniteGameCache.Launching` 斩断 `Wrapper -> Agent` 与 `ControlPanel -> Wrapper` 编译依赖）、`106c6ae`（WinForms `.NET 10` 原生深色模式 `Application.SetColorMode(SystemColorMode.System)` + `ThemeColors` + 刷新 `README.md`）。
  - **V2.1A（数据安全、并发与工程止血）**：`4bf3640`（隔离区含潜在存档或本地独有译文永久免按天数清理）、`96dcd78`（在线 `BackupDatabase()` 备份与原子恢复、`SqliteCacheMode.Private`、Wrapper 超时 `1500ms`、只读 CLI 切 `OpenReadOnlyFactory()`、`GameRepository` 按字段局部更新）、`0cdce13`（统一 `SaveRadarWorker` 与 `MainForm.GameDetails` 使用内部 `gameId`、修复独立模式自动快照被判 `Unknown` 跳过、普通存档恢复复用原子暂存/切换/回滚并延后 Vnite 路径追加请求）、`d75f768`（引擎感知关键数据文件分类与 `Fast` vs `Standard`/`Full` 校验分层、`ArchiveCachePreparer.DeletePrevious` 清除只读属性）、`6880dcb`（`Contracts` 收口 `VgcPaths` / `SafePath` / `AtomicFile` 根治沙盒漏日志、冷启动封面 >256 KiB 内存缩放、会话退出状态结构化 `SessionExitStatus`）、`b640eb7`（`commands.js` 升级 `fs.watch` + 30s 兜底、插件全量 37 个 JS 语法检查、CI 补齐原生薄壳与清单门禁、新增带 `-WhatIf` 预览的 `scripts/upgrade-local.ps1`）、`b9f1289`（修复 SQLite `PRAGMA busy_timeout` 先于条件性 `journal_mode = WAL` 执行，消除并发首开 `SQLITE_BUSY`）。
- **工具链与自动门禁**：
  - 本机已安装官方 `.NET SDK 10.0.405`（与既有 `8.0.423` 并存，SHA-512 校验通过，临时安装包与脚本已清理），运行时为 `Microsoft.NETCore.App 10.0.16` + `Microsoft.WindowsDesktop.App 10.0.16`；Playnite 工程仍以 `net462` 构建。
  - `dotnet build VniteGameCache.sln -c Release`：0 警告、0 错误；`VniteGameCache.Playnite`（`net462`）：0 警告、0 错误。
  - `dotnet test VniteGameCache.sln -c Release --no-build`：**269 / 269 通过**（0 失败、0 跳过；在既有 237 项基础上新增 32 项回归测试）。
  - Vnite 插件（`src/VniteGameCache.Plugin`）：`npm test` **7 / 7 套通过**，`npm run build` 全量 **37 个 JS 文件（含 35 个 `lib` 模块）** 语法检查通过。
  - `git diff --check main..HEAD` 零问题。
- **正式发布包与原生薄壳校验**：
  - `scripts/build-release.ps1` 干净产物 `VniteGameCache-v0.2.10-beta.1-win-x64.zip` SHA-256：`741C6695CA80065203E3232541B90E6F934D13B5EBC301E5604FA93CE68D203F`。
  - `SHA256SUMS.txt` 全量逐项核验：**76 / 76 匹配（0 缺失、0 不匹配）**。
  - 117 KiB 原生薄壳 `VGC.Launcher.exe`：**119,808 bytes**，SHA-256 `5E635C3141D2D8265A05135FF502063DC702C3DA21D65E2941FC540396B98A15`（与 `0346759` 基线逐字节一致）。
- **全隔离沙盒 E2E 验收（全项通过）**：
  - `scripts/upgrade-local.ps1 -WhatIf`：预览输出完整，沙盒目标目录零写入。
  - `scripts/upgrade-local.ps1` 实跑：发布内容寻址 `.NET 10` 共享运行时（19 项，版本 `a454b7876f106666543eaff6b12c1fe02c51c4bbccbbdb98950eae3cb51c750d`），原子写入 `runtime/current.json`（76 bytes ASCII）并完成 68 项独立部署清单回读复验。
  - 旧版 117 KiB 原生薄壳无缝拉起 `.NET 10` 共享运行时：正常启停 `ExitCode = 0`、`Status = NormalExit|Ready`；双开并发启动（`runtime-sessions = 2`）后单停实例 2，实例 1 保持运行，随后全停残留进程为 0。
  - 日志全部收敛在隔离 `VGC_DATA_ROOT` 内（5 份日志文件），默认生产日志目录零新增。
- **零生产触碰审计**：本轮未修改生产 SQLite 主库、未修改 NAS 原件、未覆盖本机生产部署（`dist/current` 与 Vnite 生产插件目录）、未合并 `main` 且未执行 `git push`。等待用户拍板部署与推送。

## V2.1B + V2.1A 复核后修复与隔离验收（2026-12-14）

分支 `feat/v2.1-hardening-net10` 保留 `0346759..436ee39` 的 11 笔提交。Codex 在其后追加以下 21 笔实现与测试提交，待 Antigravity 复核。

| 范围 | 提交 | 变化 |
|---|---|---|
| P0-01 | `5b8d8dd` `723bc87` `4901439` | Import 合并，Restore 完整切换，保护路径，识别单文件和目录，重试时恢复中断改名 |
| P0-02 | `55262b1` `519c389` | 共享存档目录提示，深层存档与归档基线比对，无压力或维护时禁止自动到期删除 |
| P0-03 | `fd4918b` `968db81` | 恢复锁、独占 SQLite 连接、同一快照校验、配置失败回滚、并发迁移二次判断 |
| P0-04 | `8f57c85` `92f322d` `025d3b8` | 打包固化文件集合，Agent 按配置在线备份并复查，跨目录逆序回滚，最后提交指针，隔离宿主插件暂存副本 |
| P1-01 | `8663083` `bd4dc43` | 非交互准备、索引和记录变更互斥，拒绝覆盖 Running，修正压缩包 revision 与刷新时间 |
| P1-02 | `9386c2a` | 优先内部 ID，兼容旧配置，保留显式停用，释放启动锁后等待 Worker 收尾 |
| P1-03 | `0ff3368` | 明确关键资源名单，排除存档，Full 无基准拒绝通过，复制失败强校验 |
| P1-04 | `f3e2c3e` `5dd983a` `7f5ca67` | 启动候选与配方共享决策，导入成功后登记，命令队列与停用等待，监听重建，路径与状态收口 |
| 构建 | `f07bc85` | 默认拒绝同名异哈希，固定 SQLite Windows 资产，更新 .NET 10 贡献要求 |
| 回归与隔离 | `504dee3` `4423d72` `f3d1ab6` | WAL、互斥、旧目录、缺项、回滚和真实薄壳快照测试 |

- 将用例移植至独立的 `436ee39` 源码副本，适配旧 API 后观察到 11 个 .NET 反例和插件队列反例失败。旧脚本在 WhatIf 下接受仅一条的清单。
- 最终实现 `025d3b8` 使用 SDK 10.0.405 执行 `scripts/build-release.ps1`。Release 及 Playnite net462 构建零警告零错误，.NET 278/278，npm test 7 套，JS 语法 37 项。中间构建曾因发布项目间 Caching.dll 内容漂移被门禁拒绝，固定源码重新全量构建通过。
- 发布 ZIP SHA-256 为 `74730C4E0ABB49A2C0238D4DFF36E7339972FCA97B81C4DB99964FC67516B896`。独立读取 ZIP 校验成员集合和 SHA-256，76/76。薄壳 119,808 字节，SHA-256 仍为 `5E635C3141D2D8265A05135FF502063DC702C3DA21D65E2941FC540396B98A15`。
- 在项目根执行 `python tests/upgrade-isolation.py`。模拟旧 V2 目录和 18 文件旧运行时，截短清单、同时删除文件和清单条目均拒绝，WhatIf 未生成目标。锁住旧指针强制最后一步失败，验证旧组件、指针、未托管文件保留。再次升级成功，独立复验 127 项（bin 29、plugin 39、宿主副本 39、运行时 19、指针 1），自定义路径数据库备份可读。运行时指纹为 `0890adee8c209608b2c3428d4de84ca9b13ce4a196c9dadd4b3a0db92c038b23`。
- 用相同哈希的 117 KiB 原生薄壳拉起真实 Wrapper 与 TestGame，退出后读取自动快照 ZIP 中的 slot.sav 并逐字节匹配。该测试使用独立模式。退出后数据库为 Ready，源和缓存版本均为 1，未结束会话为 0，integrity_check 返回 ok。Schema 保持 6。
- 边界包括 Windows 正常异常及文件占用回滚。未模拟升级进程被强杀、断电或回滚本身再次失败。保留备份与事务目录供人工恢复。尚未验收真实宿主、MTool、深色窗口与生产游戏。未操作生产库、NAS、生产部署、main 或远端，未访问 Notion。

## V2.1 本机原子部署与实机验收回执（2026-12-14）

- **部署来源与预检**：来源分支 `feat/v2.1-hardening-net10` 提交 `ef36cd0`，实测最终发布包 `VniteGameCache-v0.2.10-beta.1-win-x64.zip` SHA-256 为 `74730C4E0ABB49A2C0238D4DFF36E7339972FCA97B81C4DB99964FC67516B896`。部署前确认 Vnite、ControlPanel、Wrapper、Agent、Thin Stub 及 MTool/游戏进程全部退出（0 残留），开启维护模式（`config/maintenance-mode.json`），从发布包解压目录运行打包版 `scripts/upgrade-local.ps1 -WhatIf`（`BackupTag = v21-ef36cd0`），退出码 0 且零写入。
- **原子部署与全量复验**：正式运行 `scripts/upgrade-local.ps1 -BackupTag v21-ef36cd0` 成功，输出 `Verified 76 package files and 127 deployment entries`。独立逐项回读复验 `<本机部署根目录>\dist\current\SHA256SUMS.local-v21-ef36cd0.txt` 全部 **127 / 127 项匹配（0 缺失、0 不匹配）**：`bin` 29 项、`plugin` 39 项、Vnite 宿主插件 `host` 39 项、`.NET 10` 共享运行时 `runtime` 19 项（指纹 `0890adee8c209608b2c3428d4de84ca9b13ce4a196c9dadd4b3a0db92c038b23`）、`runtime/current.json` 1 项（精确 76 字节 ASCII）。
- **在线备份、薄壳与数据一致性**：`<本机部署根目录>\update-backups\v21-ef36cd0\database.db` 经 `sqlite3` 只读核验 `PRAGMA integrity_check = ok`、`PRAGMA foreign_key_check = 0` 行、Schema 6、266 款游戏与 266 条绑定完整。唯一已迁移 MTool 样本（`a3cec613-...`）的 117 KiB 原生薄壳 `VGC.Launcher.exe` 升级前后与实机启停后均保持 **119,808 字节**、SHA-256 `5E635C3141D2D8265A05135FF502063DC702C3DA21D65E2941FC540396B98A15`、修改时间 `2026-12-13T01:19:55.4526862+08:00` 完全不变；其余 265 条游戏记录及 266 条绑定与备份逐行一致。
- **实机启停验收（117 KiB 薄壳 → `.NET 10` 共享运行时）**：维护模式下启动生产 Vnite 4.15.0，确认单插件 `vnite-game-cache` 激活成功且跳过自动接管。在 Vnite 点击唯一 MTool 样本「开始游戏」后，观测到薄壳无缝拉起新 `.NET 10` 共享运行时（`0890adee...`）下的 Wrapper 与 Agent，连同 `MTool_Game.exe` 及 6 个 `nw.exe` 共 10 个 PID 正常拉起，SQLite 实时为 `Running`（未结束会话 1）。点击 Vnite「停止游戏」后，全部 10 个 PID 干净退出（残留 0），Vnite 恢复「开始游戏」并在 `app.log` 记录 `Exit` 与 `game:stopped`；SQLite 约 4.1 秒恢复 `Ready`，未结束会话为 0，最新会话记录 `exit_code = NULL`、结构化退出状态 `ExitStatus = ExternallyStopped`、终态短回执为 `SSD 缓存命中 → MTool 启动 → 已停止并恢复 Ready`。
- **`.NET 10` 控制台、深色模式与封面验收**：本机处于系统深色模式（`AppsUseLightTheme = 0`）。启动新版 `.NET 10` `VniteGameCache.ControlPanel.exe`，正常读出 Schema 6、266 款游戏、`Ready 11 / Running 0 / Failed 0`（初始加载 878 ms），无崩溃或乱码；专家视图与玩家视图双向切换流畅；WinForms 原生深色模式整体对比度清晰（专家视图表头与下拉框受 WinForms 原生控件限制呈浅底黑字，可读性正常；玩家视图全深色清晰）；`preparation-covers`（2 份封面，最大 43,371 字节）及运行日志无解码/缩放异常。
- **只读命令与关键文件校验实盘抽查**：
  - `VniteGameCache.Agent.exe game-list` 对锁只读属性的非 WAL 备份副本（退出码 0、266 条、SHA-256 零变化、无 `-wal`/`-shm` 生成）以及直查生产库（退出码 0、266 条、主库及既有 WAL 哈希与修改时间零变化）均通过。
  - 加载已部署 `.NET 10` `CacheVerifier` 对全部 11 款 `Ready` 缓存游戏（含 5 款 RPG Maker MV/MZ，共 541 个引擎关键文件）只读抽查：热启动 `VerifyFast` **11 / 11 通过（0 误报）**；`Standard` 校验中 5 款 RPG Maker MV/MZ **5 / 5 通过（0 误报）**，另 1 款非 MV/MZ 游戏仅因游玩期增长的 `action_log.txt`（非关键文件，`critical = 0`）未过 `Standard` 且热启动不受影响。
- **收口与边界**：已移走 `config/maintenance-mode.json` 并回读确认退出维护模式，临时解压与校验目录已清理，Vnite 保持运行。本轮未修改 NAS 原件、未扩大迁移其余 265 款游戏、未合并 `main` 且未推送远端；提交本回执后将对照 266 个生产标题执行 `main..HEAD` 全量新增行脱敏扫描与 `git diff --check`，等待用户拍板合并与推送。

---

## V2.2 独立分支实现与全量隔离验收回执（2026-12-14）

- **分支与提交清单**：独立分支 `feat/v2.2-fast-launch-thin-ui`（基于 `main` / `origin/main` 基线 `15f27b5`），共 4 组实现提交（不含本回执提交）：
  1. `bdc73a3`（V2.2-1）：开放三档启动策略（`FastLaunch` 智能 / `OfflineLaunch` 纯本地 / `StrictLaunch` 严格），`VgcSettings` 新增 `default_launch_policy`（`SchemaVersion == 1`）并补充无损更新与插件 `syncSharedSettings` 透传保留；`GameRepository` 新增局部更新 `UpdateLaunchPolicy`、Agent 新增 `game-set-launch-policy`；目录源与压缩包源 `OfflineLaunch` 就绪时实现零 NAS 访问并写入 `offline_launch: true` 与「纯本地 SSD 缓存命中（未检查源更新）」回执，`StrictLaunch` 强制探源并将校验至少提升至 `Standard`；`CacheRequest.PreloadedFiles` 消除热启动二次读库；`FileSystemScanner.Walk` 与 `SourceQuickProbe` 改用单次 `FileSystemEnumerable`（显式 `AttributesToSkip = 0`）+ 4 并发探测；`RobocopyRunner` 内存输出上限 2,000 行、`Planning.cs` 支持 `VGC_ROBOCOPY_NO_Z=1`；收口热路径临时 `JsonSerializerOptions` 为静态单例。
  2. `f104437`（V2.2-2）：抽出无 WinForms 依赖 `SourceAvailabilityProber`（按 UNC 共享根/盘符 `Lazy<bool>` 并发熔断，266 款同根不可达仅探测根 1 次）；控制台 `LoadStatus` 改为默认本地优先零 NAS 访问，保留唯一 6 参数 `MainForm.BuildRows` 与 3 参数 `DescribeTranslationCapability` 反射入口，详情页/右键菜单/后台翻译扫描默认仅查本地 SSD；专家视图新增「刷新源状态」按钮与右键「刷新此游戏源状态」。
  3. `a184994`（V2.2-3）：插件 `lib/commands.js` 将 `per-game-wrapper` 结果文件按请求 ID 严格配对（`per-game-wrapper-<id>-result.json`，兼容无 ID 旧名）并确定性排序队列；新增 `ThinShellRouting.cs` 与 `MainForm.ThinShell.cs` 实现「薄壳路由管理 (117 KiB v2)」弹窗与单款右键入口（只读扫描 `launchers-v2/<id>/VGC.Launcher.exe`、支持「未迁 MTool 游戏」筛选、`117 KiB × N` 空间预览、确认后串行迁移/回滚、运行中自动跳过、可取消并保留首次回滚快照）；接入全局与单款启动策略切换入口。
  4. `2749cac`（V2.2-4）：`GameRepository` 新增局部更新 `UpdatePinned`，新增 `PinRetentionStore`（`VgcPaths.ConfigRoot/pin-retention.json` 原子写入，不升 Schema 6）并在 `CacheManagementService.Planning` 实现永久与 7 天/30 天限时 Pin 到期前 LRU 保护、到期自动释放；玩家视图新增顶部纯本地即时搜索框、列表固定/策略标识、「固定保留 ▾」「启动策略 ▾」「薄壳切换」入口、「今晚玩」队列持久化到 `ui-preferences.json`、预缓存进度条及单项失败跳过并留队标明原因；`RadarResult.SnapshotStatus` → `SaveRadarWorker` → `WrapperRunner` → `LaunchFeedback.SaveNotice` 仅在配置自动快照时追加「存档已快照 / 存档无变化 / 存档快照已跳过(...)」。
- **自动化门禁与新增测试**：
  - `dotnet build VniteGameCache.sln -c Release`：0 警告、0 错误；`VniteGameCache.Playnite`（`net462`）：0 警告、0 错误。
  - `dotnet test VniteGameCache.sln -c Release --no-build`：**306 / 306 通过**（0 失败、0 跳过；较 V2.1 基线 278 项新增 **+28 项**自动化回归测试）。
  - Vnite 插件（`src/VniteGameCache.Plugin`）：`npm test` **7 / 7 套通过**（含双并发 `per-game-wrapper-<id>-request.json` 与 `-result.json` 严格配对回归），`npm run build` 全量 **37 个 JS 文件（含 35 个 `lib` 模块）** 语法检查通过。
  - SQLite 保持 **Schema 6**，无新增守护进程，`ArchitectureDecouplingTests`、`ControlPanelLoadTests`（6 参数反射）、`MToolCapabilityTests`（3 参数反射）、`WrapperTests` / `LaunchFeedbackTests`（普通热启动短回执）全量通过。
- **发布包与隔离升级实跑验收**：
  - `scripts/build-release.ps1` 干净产物 `VniteGameCache-v0.2.10-beta.1-win-x64.zip` SHA-256：`E48C67582F0CD7229070CEC4EFCEDBA91928A414ECCF4B9AA5A6C58ED6849443`。
  - `python tests/upgrade-isolation.py` 全项通过：`ZIP 76/76` 成员与 `SHA256SUMS.txt` 全量匹配；117 KiB 原生薄壳 `bin/VGC.Launcher.exe` 保持 **119,808 bytes**、SHA-256 `5E635C3141D2D8265A05135FF502063DC702C3DA21D65E2941FC540396B98A15` 逐字节不变；截短清单/缺项拒绝、强锁指针回滚、正式升级 `127/127` 部署哈希复验、自定义库在线备份均通过；117 KiB 薄壳实跑 `TestGame` 生成自动快照 ZIP 并逐字节校验 `slot.sav`，隔离 SQLite `launch_sessions` 实测回读终态短回执为 `SSD 缓存命中 → 直接启动 → 游戏已退出 → 存档已快照`。临时 `artifacts/gate-*` 目录已清理。
- **脱敏与边界审计**：
  - `git diff --check main..HEAD` 零问题；4 笔实现提交共 3,173 行新增代码逐提交脱敏扫描命中 `username = 0`、`file_uri = 0`、`secret = 0`、`abs_path = 0`。
  - 本轮未触碰生产 SQLite、NAS 原件、本机生产部署（`dist/current` 与 Vnite 生产插件）、未合并 `main`、未推送远端、未访问 Notion；真实桌面交互（薄壳批量迁移弹窗、玩家视图搜索/固定/今晚玩 UI、休眠 NAS 零唤醒实测）留待审阅放行与本机部署阶段验收。

## 2026-12-14 · V2.2 四项 P1 补丁回执（本地分支，待独立复核）

- 从 `feat/v2.2-fast-launch-thin-ui` 的干净起点 `d5d6476` 追加 `227d17f`。薄壳筛选按全局默认和单游戏覆盖判定，批量重绘保留勾选，操作只针对当前可见勾选项。
- 按需刷新在后台构建行和根目录统计，同一轮缓存每条目录和文件的探测结果，旧刷新不能覆盖较新的状态。详情和菜单不再同步探源，源包显示可达性，不再现场读取大小。翻译能力仍在后台扫描。
- 固定记录损坏或无法读取时以 `pin_retention_unreadable` 锁定 LRU，四个写入口在改动前检查文件。插件拒绝缺失、无效、未来或超过 60 秒的时间戳。取消或超时尽力撤回原请求，无法中止已被插件取走的操作。
- Release 构建 0 警告、0 错误。`dotnet test VniteGameCache.sln -c Release --no-build` 313/313（新增 7，跳过 0），插件 `npm test` 7/7 套，`npm run build` 检查 37/37 个 JS 文件。首次沙箱 .NET 运行中断，插件符号链接测试受限，已用独立数据根在沙箱外全量重跑通过。
- `scripts/build-release.ps1` 成功（本次进程关闭 NuGetAudit），产物 `VniteGameCache-v0.2.10-beta.1-win-x64.zip`，SHA-256 `B2DE7A359AA4B8733F7FEB3D98CEBAEF96B70D81404EB2EBC9D347443122BBDF`。旧包保存在 `artifacts/before-p1-*`。
- `python tests/upgrade-isolation.py` 通过，清单 76/76，部署哈希 127/127，隔离回滚、在线备份、原生薄壳运行 TestGame 和快照内容校验通过。`git diff --check main..HEAD` 通过。实现提交 288 行新增内容扫描有 2 行模拟 UNC 测试路径，未见真实私有路径、用户名、文件 URI、内网 IP 或凭据。
- 未验证真实桌面批量勾选、在线 Vnite 迁移、休眠 NAS 与真实库刷新耗时。未部署，未修改生产库、NAS、main 或远端，未访问 Notion。后续仍需独立复核。

## 2026-12-14 · V2.2 本机原子部署与实机闸口（待合入审阅）

- 基线：`9d3ff3f`，发布包 `VniteGameCache-v0.2.10-beta.1-win-x64.zip` SHA-256 `B2DE7A359AA4B8733F7FEB3D98CEBAEF96B70D81404EB2EBC9D347443122BBDF`。部署脚本使用项目根目录而非当前发布目录，备份标签 `v22-9d3ff3f`。停机后相关进程和未结束会话均为 0；维护模式下 `-WhatIf` 退出码 0，所核对部署文件、运行指针、配置、主库的哈希及时间戳不变，未产生本次备份目录。
- 原子升级成功；脚本验证包内 76 项，独立逐项复验本机部署 **127/127**，包括控制台/Agent、Vnite 宿主插件、76 字节指针和运行时 `b6f8f358dcb247543148d324c4e4c0d40b3c5082253d9716d063a528ceeb17db`。在线备份只读核验：integrity_check = ok、外键检查 0 行，Schema 6，266 个游戏及 266 条绑定。启动前库表双向逐行一致；实机后其余 265 条与备份双向一致。
- A · Vnite 4.15.0 激活新插件，已迁 MTool 样本走旧薄壳到新运行时 Wrapper/Agent。点击停止后，观测的 11 个相关 PID 全部退出，Vnite 恢复「开始游戏」并记录 game:stopped；SQLite 恢复 Ready，未结束会话 0，exit_code 为 NULL，ExitStatus 为 ExternallyStopped，短回执为「SSD 缓存命中 → MTool 启动 → 已停止并恢复 Ready」。薄壳 119,808 字节、SHA-256 和修改时间均保持不变；已迁薄壳仍仅 1 个。
- B · 新控制台按应用计时首次本地优先加载 541 ms，显示 Schema 6、266 个游戏和未唤醒 NAS 状态；系统深色模式实看可读。手动后台探源 2668 ms，其间窗口可继续读取；玩家视图本地搜索、固定保留、启动策略、今晚玩和薄壳切换入口均可见，随后切回专家视图。无独立 NAS 电源/网络抓包。
- C · 只读查看：已迁 v2 筛选显示 1 条；未迁 MTool 筛选命中继承全局 MTool 的条目。仅为预览勾选 262 个可见筛选条目，显示预计 30,654 KiB（29.94 MiB）；清除选中并关闭弹窗，未执行迁移或回滚。
- D · 以已部署 Agent 和新共享运行时 Wrapper 验证独立缓存副本。缓存就绪后令隔离源不可达，OfflineLaunch 正常退出 0，SQLite 回到 Ready，运行记录为「纯本地 SSD 缓存命中（未检查源更新） → 直接启动 → 游戏已退出」。未改变生产游戏启动策略。
- E · 退出维护模式并回读确认，已清理本轮解压与隔离副本，不留测试 Pin、队列或策略改动。对 266 个生产标题和私有路径、账号名、凭据模式逐提交扫描，仅发现通用路径处理及合成测试路径，未发现生产标题及私有信息。`git diff --check main..HEAD` 通过。不改 NAS 原件、未批量迁移、未访问 Notion、未合并或推送。

## 2026-12-14 · V2.3-1 本地开发完成

- 基于 1b292b7。专家菜单与玩家视图共用「存档雷达与时间线」。Agent 提供 save-scan-existing、save-timeline 和需要 --confirm 的 save-restore-snapshot。恢复持有游戏锁，先验证档案和恢复前备份，再原子交换。登记失败回滚。
- 隔离 Release 构建 0 警告 0 错误，dotnet test 全量 325 通过，npm test 与 npm run build 通过。实测 Agent 子进程、静置库无新增文件、活跃 WAL 可见、隐藏窗口选项回显及扫描和手动快照。未实点恢复确认框或连接真实网络盘。
- 新时间线单档上限为 10,000 文件、解压后 256 MiB。当前存档为空或不可安全备份时拒绝恢复。旧备份缺少历史哈希，只能核验归属、统计与 ZIP 完整性。仅检查本次差异与合成样本，未比对生产标题。未部署、打包、合并或推送，止于 V2.3-1。

## 2026-12-14 · V2.3-2 本地开发完成

- 基于 08d7c5b。右键「本地差异与补丁」按需扫描，详情显示最近一次摘要。Agent 使用 cache-diff、patch-backup、patch-restore，均传 --game-id，还原另需 --confirm，可用 --bundle 指定受管包。重建不自动套用补丁，protected_local_patch 不自动到期。
- 缺少可用哈希的同大小目录文件标为未核验。原位刷新前留副本，清理时保留，可能占用大量空间。同路径还原要求完整 SHA-256 基线。新压缩包解压时对成员计算哈希，增加本地读取量。保险箱多文件还原逐文件交换，异常时回滚，未验证断电恢复。
- 隔离 Release 构建 0 警告 0 错误，全量 .NET 342 项通过。覆盖 Agent 子进程、隐藏窗口扫描和备份、版本及二次修改拒绝、旧隔离条目、目录联接、锁定与回滚。未实点还原确认框，未连接真实映射盘，未测大库性能。仅检查新增差异和合成数据，未比对生产标题。未打包、部署、合并或推送，止于 V2.3-2。

## 2026-12-14 · V2.3 独立复核点

- 本地开发分支 feat/v2.3-asset-safety-zscripter 基于 1b292b7。V2.3-1 存档雷达、时间线与恢复 08d7c5b，V2.3-2 本地差异与补丁保险箱 ec07b98，V2.3-3 MTool 词典注入 12dd638。未合并、推送或部署。
- 交接目录保存在 ui-preferences.json。zscripter-preview、zscripter-export-preview 和 zscripter-export 可选 --bake-mtool 相对路径。默认不注入。仅 MV/MZ 本体支持，词典限制 8 MiB，要求非空扁平字符串映射。仅改写 ZIP 内白名单展示文本。回执含实际替换数和影响文件数，版本基线来自原 PC 文件。存档仍需单独确认。
- scripts/build-release.ps1 通过。Release 与 Playnite net462 均为 0 警告 0 错误，.NET 全量 373 通过、0 跳过，较 313 新增 60 项（12、17、31）。npm test 与 npm run build 通过。python tests/upgrade-isolation.py 隔离模拟通过，ZIP 76/76，模拟部署 127/127，覆盖失败回滚、升级、在线备份及原生快照。薄壳 119808 字节，SHA-256 为 5E635C3141D2D8265A05135FF502063DC702C3DA21D65E2941FC540396B98A15。
- 候选沿用项目版本及文件名 release/VniteGameCache-v0.2.10-beta.1-win-x64.zip，SHA-256 为 CA36C1937DE6F6506B3C1023B4EFA7F158D6903DBA61A2F6DDB0B1DBAC7024E1。旧包与暂存产物保存在 artifacts/before-v23-ec07b98/。
- 已测 Agent 子进程、控件默认状态、偏好降级、PC 文件逐字节哈希不变、损坏输入无残留、MV/MZ 双档位 Desktop Saves 格式模拟回传与撤销。未做手机真机、完整交互式导出或 Playnite 宿主验收。逐提交脱敏范围为新增差异与合成样本，未使用生产资料，未比对真实标题。保留前两组未测边界，等待独立复核。

### 2026-12-14 V2.3 独立复核前修复（5966f08）

- 目录同版本才判同路径覆写，保留显式新增补丁检查。真实 NULL 哈希索引按大小和 UTC 时间差不超过 2 秒判断，无法识别窗口内同大小改写。有哈希严格校验，非法哈希不降级。隔离保留缓存版本。已测 LRU、到期清理、补丁还原、跨版本刷新和取消续传。
- 误删或空目录恢复跳过空备份，登记失败回滚。雷达补扫安全工作目录。词典跳过空白占位，重复键仍拒绝。已测本地 Outbox 同时导出存档和词典且原件不变。未实测 SMB、映射盘、手机或 Playnite 宿主。
- Release 和 Playnite net462 均 0 警告 0 错误。.NET 392 通过、0 跳过，本轮新增 19，较 313 新增 79。npm test、npm run build、build-release.ps1、upgrade-isolation.py 均通过。ZIP 76/76，隔离部署 127/127，回滚、在线备份及原生快照通过。旧版、包内与模拟部署薄壳均为 119808 字节，完整 SHA-256 与上条一致。
- release/VniteGameCache-v0.2.10-beta.1-win-x64.zip 的 SHA-256 为 553C52994D1A8728049DC976B633AAF578EFEDAF66E776AF65B820374DE689BA。旧产物在 artifacts/before-fixes-1b9c905/。逐提交检查新增差异，无授权真实标题样本，未比对生产标题。未部署、合并或推送，待独立复核。

## 2026-12-14 · V2.3 本机原子部署与实机验收回执（待最终合入审阅）

- **部署基线与 `-WhatIf` 预检**：来源分支 `feat/v2.3-asset-safety-zscripter` @ `0d9e688`，正式发布包 `VniteGameCache-v0.2.10-beta.1-win-x64.zip` SHA-256 核验为 `553C52994D1A8728049DC976B633AAF578EFEDAF66E776AF65B820374DE689BA`。停机后确认 Vnite、ControlPanel、Wrapper、Agent、Thin Stub 及 MTool 进程为 **0 残留**、未结束会话 **0**；开启维护模式（`config/maintenance-mode.json`），从临时解压目录运行打包版 `scripts/upgrade-local.ps1 -BackupTag v23-0d9e688 -WhatIf`，退出码 0 且目标零写入（无备份目录生成，主库与 `runtime/current.json` 哈希及时间戳不变）。
- **正式原子升级与全量复验**：执行 `scripts/upgrade-local.ps1 -BackupTag v23-0d9e688` 退出码 0（脚本校验包内 76 项与部署 127 项）。独立逐项回读复验 `SHA256SUMS.local-v23-0d9e688.txt` 全部 **127 / 127 项匹配（0 缺失、0 不匹配）**：`bin` 29 项、`plugin` 39 项、Vnite 宿主 `host` 39 项、共享运行时 `runtime` 19 项（新指纹 `2f58df89434244ff4f47066be9174cbcca795ad68d83e25c0207e8e05583b49d`）、`runtime/current.json` 1 项（精确 76 字节 ASCII）。
- **在线备份、薄壳与库一致性**：只读核验 `update-backups/v23-0d9e688/database.db`：`PRAGMA integrity_check = ok`、`PRAGMA foreign_key_check` 0 行、Schema 6、266 款游戏与 266 条绑定与生产库逐行一致、`save_profiles = 0`。唯一已迁移 MTool 样本（`a3cec613-...`）的 117 KiB 原生薄壳 `VGC.Launcher.exe` 保持 **119,808 bytes**、SHA-256 `5E635C3141D2D8265A05135FF502063DC702C3DA21D65E2941FC540396B98A15`、修改时间 `2026-12-12T17:19:55.4526862Z` 不变，`launchers-v2` 仍仅 1 个。
- **A · 旧 117 KiB 薄壳 → V2.3 新运行时启停**：维护模式下启动生产 Vnite 4.15.0，确认新插件激活并跳过自动接管。在 Vnite 点击唯一已迁 MTool 样本「开始游戏」后，实测旧薄壳无缝拉起新共享运行时（`2f58df89...`）下的 Wrapper 与 Agent，连同 `MTool_Game.exe` 及 6 个 `nw.exe` 共 10 个 PID 正常启动，SQLite 实时为 `Running`（未结束会话 1）。点击「停止游戏」后全部 10 个 PID 干净退出（0 残留），Vnite 恢复「开始游戏」；SQLite 恢复 `Ready`、未结束会话 0、`exit_code = NULL`、`ExitStatus = ExternallyStopped`、终态短回执为 `SSD 缓存命中 → MTool 启动 → 已停止并恢复 Ready`。其余 265 条游戏记录与备份逐行一致，薄壳哈希与修改时间不变。
- **B · V2.3-1 已有存档扫描（只读实测）**：调用已部署 Agent `save-scan-existing` 抽查 2 款已知含 `save/`/`www/save/` 的已缓存生产游戏（`059f2bf1-...`、`c4f0df38-...`），均退出码 0（361 ms / 309 ms），各准确命中 1 条已有存档候选（引擎指纹 RPG Maker MV）；生产主库与 `-wal` 零写入（仅 SQLite `-shm` 共享内存索引刷新时间戳、哈希不变）。
- **C · V2.3-2 无哈希目录源本地差异审计（只读实测）**：调用已部署 Agent `cache-diff` 抽查 3 款干净已缓存目录源生产游戏（`56386594-...`、`57137a85-...`、`fece609b-...`），均退出码 0（265 ms / 234 ms / 262 ms），全部返回 `has_unverified = false`、`total_changes = 0`（无误报、不唤醒 NAS、生产主库与 `-wal` 零写入）。
- **D · V2.3-3 真实 MTool 词典 ZScripter 注入预览与临时导出实测**：对 2 款含真实 `ManualTransFile.json`（57,612 键与 23,731 键，各含 1 条空白占位）的已缓存 MV/MZ 生产游戏（`059f2bf1-...`、`5e506876-...`）运行 `zscripter-preview --bake-mtool ManualTransFile.json`，均跳过空白占位、退出码 0、`ready = true`、`issues = []`（两份真实词典均为原装未译 `v == k`，预计替换数 0）。对 MV 样本另在临时目录执行一次 `zscripter-export --bake-mtool ManualTransFile.json --output-directory <temp>`，生成有效 ZIP（2,946 个文件，`testzip()` 通过）后删除临时目录；导出前后 PC 缓存全部文件 SHA-256 逐字节一致、生产主库与 `-wal` 零写入、`zscripter/` 无状态残留。
- **E · 新版控制台抽检与收口**：启动已部署 `VniteGameCache.ControlPanel.exe`，确认本地优先首开 **458 ms**（数据库 69 ms、游戏列表 30 ms、`本地优先（未唤醒 NAS）`、翻译扫描 97 ms），读出 Schema 6、266 款游戏，系统深色模式（`AppsUseLightTheme = 0`）正常；专家视图右键菜单确认可见「存档雷达与时间线」「本地差异与补丁」「发送到 ZScripter」，玩家视图确认可见「存档雷达与时间线」「发送到 ZScripter」「固定保留 ▾」。核验后恢复原 `Expert` 视图偏好并关闭控制台，移除 `config/maintenance-mode.json` 并回读确认退出维护模式，清理全部临时解压与导出目录；核验 `save_profiles = 0`、无测试配置残留、Vnite 保持运行。
- **边界与脱敏审计**：本轮未合并 `main`、未 `git push`、未修改 NAS 原件、未批量迁移其余 265 款游戏、未改动生产存档、未访问 Notion；手机真机 ZScripter 往返与实际交互式存档恢复留待后续联合实测。提交本回执后执行 `git diff --check main..HEAD` 与对照 266 个生产标题的脱敏扫描，停在最终合入审阅点。

## 2026-12-15 · V2.3.1 控制台悬停提示与使用说明（待独立复核）

- 从干净 main @ bb48041 创建 feat/v2.3.1-ui-tooltips-guide。实现与测试 cb66332。两视图顶栏「？使用说明」和 F1 共用只读指南，按需打开。主窗体和四个弹窗各自管理提示，动态菜单在添加时绑定。禁用控件通过祖先鼠标移动和局部计时器定位，不启用按钮或拦截输入。
- 隔离 WinForms 测试新增 5 项，覆盖双视图、五页签、状态卡、筛选、菜单分支、四弹窗、指南和释放。禁用按钮在透明窗体模拟鼠标移动和延时，确认 Popup 触发及禁用状态保持。未实测实体鼠标、托盘、不同 DPI、明暗主题观感、实际 F1 键盘路由或移动端往返。
- 使用用户目录 .NET 10 SDK。Release 和 Playnite net462 均 0 警告、0 错误。dotnet test VniteGameCache.sln -c Release --no-build -m:1 通过 397，跳过 0。插件 npm test、npm run build 通过。首次 scripts/build-release.ps1 复跑已有 Translation_protection_does_not_follow_linked_working_directory 失败，原因未确认。仅本次进程设 DOTNET_PROCESSOR_COUNT=1 后原脚本完整通过，397 项全绿。
- python tests/upgrade-isolation.py 通过，ZIP 76/76，模拟部署 127/127，回滚、在线备份和原生快照通过。包内及隔离薄壳 119808 字节，SHA-256 5E635C3141D2D8265A05135FF502063DC702C3DA21D65E2941FC540396B98A15，与基线一致。沿用发布版本，release/VniteGameCache-v0.2.10-beta.1-win-x64.zip 的 SHA-256 为 49675FB44C1AB4D0717108A3E5BD8C3D625646B1827D3EF125FFC446331761A2。原 ZIP 和摘要留在 artifacts/before-ui231-bb48041/。
- 按提交新增差异静态检查路径、标识、凭据及标题字段，未读取生产标题比对。未访问生产库、NAS 或 Notion，未部署、合并或推送。下一步独立复核，重点检查真实悬停、快捷键和文案边界。

## 2026-12-15 · V2.3.2 备注固定与逐项备份（待独立复核）

- 从干净的 feat/v2.3.2-timeline-pin-patch-select @ 6750b62 继续，保留 V2.3.1 两个提交。main 仍为 bb48041。
- 84c665a · 快照与元数据写入共用按 Profile 快照目录区分的跨进程互斥句柄。备注和固定信息保存在本地 timeline-meta.json（schema_version 1）。损坏、锁定或链接异常时保留可验证行并告警，拒绝编辑，创建和去重均跳过裁剪。仅未固定的自动快照参与保留份数计算。控制台支持星标、筛选和编辑，Agent 支持 save-timeline-meta。补充雷达窗体释放防护和指南 Esc 关闭，保留 F1。
- 48cacaf · 本地差异改为逐行勾选，默认选择可核验的补丁和 Mod，支持其他新增文件和译文。patch-backup 可重复传 --file。保险箱持锁复扫，任一项不合格即拒绝整批。无选择参数的旧接口保持原行为，恢复沿用原有指纹、目标校验、事前备份和回滚。
- Release 解决方案和 Playnite net462 构建均 0 警告、0 错误。dotnet test VniteGameCache.sln -c Release --no-build -m:1 通过 418，跳过 0，相对 397 新增 21 项。覆盖元数据异常、固定与去重、混选还原、拒绝非法项、真实 Agent 子进程、隔离窗体勾选和星标筛选、释放后成功与异常回调及指南按键事件。插件 npm test 和 npm run build 通过。
- 初期误判沙箱构建停滞，重叠构建触发文件占用 MSB3026 和 CS2012，结束后串行重建通过。发布脚本首次并发测试出现两处等待超时，Translation_protection_does_not_follow_linked_working_directory 等待 5 秒、RadarDialogLoadsOptionsScansAndSnapshots 等待 35 秒。未调阈值或跳过用例。设置进程级 DOTNET_PROCESSOR_COUNT=1，通过 scripts/build-release.ps1 -DotNetPath ./artifacts/v232-serial.ps1 仅给 test 追加 -m:1，原脚本完整通过 418 项。并发超时根因未确定。
- python tests/upgrade-isolation.py 通过，ZIP 76/76、隔离部署 127/127，回滚、升级、在线备份和原生快照均通过。薄壳 119808 字节，SHA-256 5E635C3141D2D8265A05135FF502063DC702C3DA21D65E2941FC540396B98A15。沿用 release/VniteGameCache-v0.2.10-beta.1-win-x64.zip，SHA-256 23C40A66E65C3019CAC89E7E5AFADB6F03DFE502123AFD9334154F367C9F97B1。上一版 ZIP 和摘要保留在 artifacts/before-v232-6750b62/。
- 逐提交静态扫描新增差异，路径和名称命中来自临时测试夹具。未读取生产标题或资料。未访问生产库、NAS 原件或 Notion，未部署、合并或推送。Schema 6、无守护进程、薄壳、插件和 Playnite 源码保持不变。下一步独立复核，重点检查多进程竞争、真实鼠标键盘与备注弹窗交互、不同 DPI 观感和宿主联动，本轮未做这些实机验证。

## 2026-12-15 · V2.3.1 / V2.3.2 本机原子部署与实机验收（待最终合入审阅）

- 基线 `e26ff5d`；候选 ZIP SHA-256 `23C40A66E65C3019CAC89E7E5AFADB6F03DFE502123AFD9334154F367C9F97B1` 匹配。热更新前未发现 Vnite、控制台、Agent、Wrapper、薄壳或 MTool 样本相关进程。维护模式下从发布包目录运行 `-WhatIf`，退出码 0；对照数据库、WAL、运行时指针、已部署控制台和宿主插件清单抽查哈希与时间戳均未变，未生成本轮备份或部署清单。
- 正式原子升级 `v232-e26ff5d` 退出码 0，包内 76 项通过；独立逐项回读部署清单 127/127 匹配。运行时指纹 `af363f6bcaf9443806a05051da12537d309be91a532a96ce78d326c22c1b0fcb`，指针 76 字节。备份库完整性 ok、外键错误 0、Schema 6、游戏与绑定各 266、Save Profile 0。正式升级后试跑前，游戏及绑定与备份逐行一致；试跑后其余 265 个游戏仍逐行一致。原薄壳 119,808 字节，完整 SHA-256 与原基线一致，部署前后 UTC 修改时间一致。
- A：维护模式启动 Vnite 4.15.0；唯一 MTool 样本从 Vnite 启动，看到「停止游戏」后立即停止，未操作游戏或存档。Vnite 恢复「开始游戏」，样本相关已核查进程无残留，SQLite 样本恢复 Ready，退出码 NULL、ExternallyStopped，短回执含 SSD/MTool/停止/Ready。
- B：首次本地优先加载 15,286 ms（数据库 74 ms、游戏列表 14,720 ms；翻译扫描另计 119 ms），界面报告未唤醒 NAS。双视图均见帮助入口，按钮和 F1 均打开指南，深色正文可读、可滚动；切换按钮提示和更多操作菜单正常。指南弹窗仅在父窗口树可见，远程输入未能独立送达弹窗，Esc 实机关闭未确认，留待实体键盘补验；不记为通过。首开只测一次，不判定性能回归。
- C：时间线新筛选与备注/固定按钮可见，关闭后未观察到异步异常，未登记 Profile。缓存目录源样本的补丁清单五列及三个勾选按钮显示正常；样本无差异，未实际勾选条目、备份或还原。回读 Save Profile 仍为 0，未见本轮新建补丁包。
- D：控制台已关闭，原视图偏好逐字节复验，维护标记与本轮解压目录已清理；Vnite 保持运行，样本未运行。未批量迁移、未主动修改生产存档或 NAS 原件，未访问 Notion，未合并或推送。Esc 实机补验仍待完成，停在最终合入审阅点。

## V2.3.3 第一步 · 玩家本地预览（2026-12-15，待阶段审阅）

- 基线为干净的 `feat/v2.3.3-explorer-preview-balloon`，开始时 HEAD 与 main 同为 `a93610e`。仅控制面板、对应测试及本节变更。保留 12 项玩家操作、注册表、原有方法签名与 Schema 6。
- 已缓存列表及今晚玩列表就地接入选择预览。125 ms 防抖、取消和序号校验，后台结果由控件持有，替换、拒收及释放窗体时回收图片。116×156 Zoom 按前端 ID、游戏 ID、缓存相对主程序图标、主题占位卡顺序回退。
- 玩家选择直接取行内本地字段，不调用专家详情，不向读取器传递源路径。仅接受直连固定盘，排除远程映射、所有 SUBST、设备路径、非法片段和逐级重解析点。SQLite 使用只读、私有缓存、禁用池化连接。预览不启动迁移，不检查源目录，不重算存档或补丁哈希。
- 摘要按游戏限读 2048 个索引路径、16 个存档配置、200 条备份记录、每配置最多 201 个自动快照候选、8 个补丁包候选。引擎为参考，时间线按文件名、备份记录及固定元数据统计。同游戏补丁仅比对清单游戏 ID 和用途，不保证完整、兼容或可恢复。
- 临时 VGC_DATA_ROOT 下执行 `dotnet test tests/VniteGameCache.ControlPanel.Tests -c Release --no-restore -m:1 --filter FullyQualifiedName~PlayerPreviewTests`，最终定向 21/21。沙箱内 VSTest 连接 testhost 超时，经审批在沙箱外以隔离目录执行 `dotnet test VniteGameCache.sln -c Release --no-restore -m:1 -p:UseSharedCompilation=false`，7 个测试项目 439/439，控制面板 67/67，无跳过。定向最终使用 --no-build 复用全量构建。
- 零 NAS 证据限于隔离夹具。未显示的 MainForm 实际列表选择含不可达 UNC 源和无效缓存的行，记录属性访问并拒绝夹具以外文件，断言没有 UNC 探测。模拟远程映射、SUBST 和链接验证提前拒绝。另测封面次序和无锁、图标、占位、过期结果、窗体释放及非空摘要。未用真实映射盘、网络抓包或并发替换链接验证，未实测生产界面、不同 DPI 及队列键盘交互。
- 停在阶段审阅。未接触生产库或 NAS，未部署、打包、合并、推送或访问 Notion。双页签、菜单、快捷键、气泡与底栏均不在本步。

## V2.3.3 玩家视图与悬停提示 · 2026-12-15，待独立复核

- 从干净的 `feat/v2.3.3-explorer-preview-balloon` @ `2af64b0` 继续，main 为 `a93610e`。代码与测试提交 `f7bfcbc`。仅变更控制面板、对应测试与本交接记录。保留第一阶段预览、原玩家 12 项操作、UiFeatureRegistry、BuildRows 六参、DescribeTranslationCapability 三参与 Schema 6。
- 顶部为缓存盘与释放操作，搜索行可添加游戏、切换预览。左侧用两枚互斥按钮切换缓存列表和今晚玩队列，保留选中项。双击或 Enter 仅对非运行项请求原有确认启动。右键含固定、策略子菜单及全部操作。右侧可拖动、滚动，含封面、徽章、四个主操作、活动与资产摘要和三个直达入口。打开缓存目录先校验本机固定盘和逐级重解析点，缺失时无源路径回退。
- Ctrl+F 选中当前视图搜索框内容，Alt+P 仅在玩家视图生效。折叠会取消预览并释放图像，`player_preview_visible` 默认 true，合并写入 ui-preferences.json。两视图共用底栏，启用与禁用控件、动态嵌套菜单显示全文。普通控件与四个弹窗使用独立窗口气泡，菜单保留原生单一提示。更新旧延迟断言为指定的 250/100/12000 毫秒，保留其余覆盖断言。
- 隔离验证使用临时 VGC_DATA_ROOT。提示和交互定向 11/11。以 DOTNET_PROCESSOR_COUNT=1 运行 `scripts/build-release.ps1 -DotNetPath ./artifacts/v232-serial.ps1`，沿用既有转发脚本，仅为测试追加 -m:1。Release 解决方案与 Playnite net462 各 0 警告、0 错误。脚本内 `dotnet test VniteGameCache.sln -c Release --no-build -m:1` 443/443（32+75+25+38+189+13+71），0 跳过，比 418 增 25，比 439 增 4。插件 npm test 和 npm run build 通过。
- 沿用项目发布版本。旧 ZIP 和校验文件保留于 `release/previous-23C40A66/`，旧包哈希复核一致。新 `release/VniteGameCache-v0.2.10-beta.1-win-x64.zip` SHA-256 为 `34EEF96377FB1630365A27F7417AEDB1ABCFF2935AE1167CA92F1D31F56426B1`。
- `python tests/upgrade-isolation.py` 通过，ZIP 76/76、隔离部署 127/127，回滚、升级、在线备份和原生快照通过。隔离夹具四处薄壳均为 119808 字节，SHA-256 均为 `5E635C3141D2D8265A05135FF502063DC702C3DA21D65E2941FC540396B98A15`。
- 零 NAS 证据为隔离玩家列表选择、路径探测记录及模拟拒绝测试。无真实远程盘、NAS 抓包、并发换链、生产游戏启动或停止、真实存档写回、Vnite/Playnite 宿主、多 DPI 和深浅主题人工视觉验收。未访问生产库和 NAS，未部署、合并、推送或访问 Notion。下一步仅待独立复核。

## V2.3.3 玩家停止入口修复 · 2026-12-15，待审阅

- 从 2ec0014 增量修复，代码 98073da。按游戏 ID 跟踪 Wrapper 等待、会话可停及退出。等待时阻止重复启动，发现会话后主按钮和右键同步可停，折叠仍可用右键。复用原停止确认与会话校验，仅正常退出后执行原有全量刷新。关闭窗体取消观察，不终止游戏。
- 临时数据目录内以真实 MainForm、模拟会话就绪与退出回调验证 2/2。覆盖等待、运行、切换、折叠、退出、失败、关闭和迟到回调。首次清理遇到预览占用夹具库，两项新增测试改用内存图片后通过。未实测生产游戏进程、真实停止信号或宿主交互，未访问生产库或 NAS。
- DOTNET_PROCESSOR_COUNT=1，scripts/build-release.ps1 -DotNetPath ./artifacts/v232-serial.ps1 完整通过。Release 与 Playnite net462 各零警告零错误，.NET 串行 445/445（控制面板 73，比上版增 2），npm test、npm run build 通过。
- 新 ZIP SHA-256 E4CFDAC4EB6076D084B13206627E38288853486944FD24D8204DA2BAF5553FAE，上版保留在 release/previous-34EEF963/。python tests/upgrade-isolation.py 通过，ZIP 76/76、模拟部署 127/127、回滚、在线备份与原生快照通过。薄壳 119808 字节，SHA-256 5E635C3141D2D8265A05135FF502063DC702C3DA21D65E2941FC540396B98A15 不变。未部署、合并、推送或访问 Notion。

## V2.3.3 本机原子部署与实机验收 · 2026-12-15（待合入审阅）

- 候选 68921cf，ZIP SHA-256 E4CFDAC4EB6076D084B13206627E38288853486944FD24D8204DA2BAF5553FAE。核对无活动游戏会话并退出宿主，开启维护模式。打包版升级脚本以 v233-68921cf 执行 -WhatIf，数据库、运行时指针、控制台、插件、薄壳等见证项哈希及时间戳均未变，无本轮部署清单或备份。随后正式升级通过。
- ZIP 76/76，独立逐项回读部署清单 127/127。共享运行时 8c263869a62aa9fe79d9018b8a2d51d27a7062187879380800d8304ee30030db，指针 76 字节；现有薄壳 119808 字节，哈希及修改时间均未变。在线备份 SQLite integrity_check=ok、外键错误 0、Schema 6、游戏和绑定各 266、Save Profile 0。试跑前游戏和绑定均与备份逐行一致，试跑后其余 265 个游戏和全部绑定仍一致。
- 隔离副本先用合成父子进程经真实控制台完成启停：主按钮切换、折叠后右键停止、零进程残留、库恢复 Ready、UserStopped。正式部署后仅从 Vnite 启动唯一既迁 MTool 样本，点「停止游戏」，追踪到的 12 个相关进程全部退出，Vnite 恢复「开始游戏」，SQLite 恢复 Ready，exit_code=NULL、ExternallyStopped，短回执为 SSD 命中、MTool 启动、已停止并恢复 Ready。未操作样本画面或存档。
- 生产控制台实测两视图切换、玩家双页签和右侧预览、气泡与底栏同步、Alt+P 隐藏/展开、Ctrl+F 聚焦本地搜索。未进行 NAS 抓包或多 DPI 验收，不据此宣称物理零 NAS 访问。未执行迁移、批量动作或存档操作。
- 已关闭控制台并按字节恢复原视图偏好，退出维护模式，清理临时目录；原宿主保持运行，样本无残留。未改 NAS 原件，未访问 Notion、合并 main 或推送。停在合入审阅点。
