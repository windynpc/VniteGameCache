# VniteGameCache 维护交接给反动力

请作为第二维护者接手。第一轮先用独立检出建立构建和测试基线，再回执。后续可以负责缺陷复现、测试和提出修复。

## 项目入口

- 仓库 https://github.com/windynpc/VniteGameCache
- 已核对的本地检出 `E:\AI\projects\VniteGameCache`
- 本地 `main` 的 HEAD 是 `fc36dbc`，已知发布基线是 `v0.2.10-beta.1`。先记录实际分支和提交。原检出的研究记录已迁入共享检出的 `docs/research`。
- 从 `README.md`、`CONTRIBUTING.md`、`VniteGameCache.sln` 和仓库已有 CI 配置开始。部署目录历史位置为 `E:\VniteGameCache_Project\dist\current\bin`，检查时区分源码、构建产物和实际安装。

## 第一轮接手

1. 在独立工作目录中按仓库说明构建和运行 Release 测试。已有 .NET 测试入口为 `dotnet test VniteGameCache.sln -c Release --no-build`，应先完成 Release 构建。插件按仓库指定的目录和命令验证。报告实际命令、成功项、失败项和跳过项。
2. 核对 NAS 游戏目录迁移到 ZIP 的现有计划。第一批工作是梳理只读预览所需的目录、容量、命名冲突、输出位置和可逆性。历史记录显示批量迁移尚未实现，先与当前源码对照。
3. 单列真实界面、RAR／NAS 性能和停止按钮的验收状态。需要复现时用隔离样本。生产游戏库、部署目录、NAS 原件和 GitHub 发布由后续明确任务处理。

## 回执

提交实际提交号、构建和测试结果、迁移现状及下一步建议。测试未跑通时写清缺少的环境或权限。第一轮验收以能独立复现构建和测试流程并指出未验证范围为准。


---

## 第二维护者接手与进展回执（2026-11-27）

### 1. 基线验证（`main` @ `fc36dbc`）
- 独立检出目录：`E:\AI\projects\VniteGameCache`（部署目录 `E:\VniteGameCache_Project\dist\current\bin` 与生产库未触碰）。
- 工具链：.NET SDK `8.0.423`、Node.js `v24.6.0`、npm `11.5.1`、7-Zip `26.01 (x64)`。
- Release 构建：`dotnet build VniteGameCache.sln -c Release --no-restore` 通过（0 警告、0 错误）。
- .NET 测试：`dotnet test VniteGameCache.sln -c Release --no-build` 全部通过（**149 通过 / 0 失败 / 0 跳过**）。
- 插件验证：`src\VniteGameCache.Plugin` 下 `npm test` 与 `npm run build` 均退出码 0。

### 2. 新增：NAS 目录 → ZIP 只读预览（已修复 SQLite 只读并合入 `main`）
- 工作树与分支：`E:\AI\projects\VniteGameCache-wt-dir-to-zip-preview`（`feat/dir-to-zip-dry-run`，提交 `7e35950` + `f0641d6`，已合并入本地 `main`，尚未推送远端）。
- 新增实现：
  - `src\VniteGameCache.LibraryImport\DirectoryToZipMigrationPreview.cs`：纯只读评估目录识别、容量与最低剩余空间核算、目标 ZIP 与跨源根命名冲突、输出目录重叠、ReparsePoint 跳过、存档/配置可变数据检测、非空缓存与可逆性提示。
  - `src\VniteGameCache.Persistence\Sqlite.cs` 与 `ArchiveSourceRepository.cs`：`DatabaseOptions` 增加 `ReadOnly = true` 模式（`SqliteOpenMode.ReadOnly` + `PRAGMA query_only = ON`，不创建目录、不切 WAL/synchronous）；无 `archive_sources` 表的旧库安全返回空集合。
  - `src\VniteGameCache.Agent\AgentProgram.cs`：新增只读子命令 `archive-migration-dry-run`（支持 `--library-root`、`--output-root`、`--db-path`、`--min-free-mb`、`--registered-only`），带 `--db-path` 时改走 `OpenReadOnlyFactory`，完全跳过 `MigrationRunner.Initialize()` 与 `RecoverStaleActiveTasks()`。
- 隔离回归测试：新增 4 项 `DirectoryToZipMigrationPreviewTests` + 2 项 `ArchiveCacheTests` CLI 测试（含 `FileAttributes.ReadOnly` 锁定隔离库、执行前后 SHA-256 哈希零变化、无 `-wal`/`-shm` 生成且超时活跃任务未被改写的严格只读验证）；Release 构建 0 警告 0 错误，全量 .NET 测试 **155 通过 / 0 失败 / 0 跳过**，插件 `npm test` / `npm run build` 均通过。

### 3. 仍未验证范围
- 已安装控制台与日常 Vnite 生产库的真实界面验收；
- 真实 RAR 游戏样本与 NAS → SSD 大包传输/解压性能；
- Vnite“停止游戏”按钮对 MTool BAT 模板及 `MTool_Game.exe` 派生进程树的端到端实测。
