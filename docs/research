# 单游戏记录删除与文案收口（2026-10-30）

## 原因与改动

- 旧“仅删除插件记录”会保留 Vnite 的 VGC 启动引用；“完全重置”只是同一删除动作的别名。
- 控制台现将关联 Vnite 的游戏引导到“解除 VGC 接管并删记录（保留缓存）”；仅删 SQLite 的高级入口只接受未关联 Vnite 的孤立记录。
- 有 Save Profile 的游戏会在两条删除入口被阻止，因为 SQLite 级联删除会抹掉备份索引，而备份 ZIP 仍留在磁盘。
- 预览说明明确列出 Vnite 启动字段、SQLite、快捷方式、缓存、Manifest、备份 ZIP、日志、NAS 源文件的处理范围；移除误导性的“完全重置”菜单。
- 仅删孤立记录现在检查并尝试删除该 Game ID 的全部可确认归属的 VGC `.lnk`，并报告未删除项。
- Vnite 插件的清除请求原本只遍历 `scan.residues`，健康接管游戏会零处理；现同时包含 `scan.normal_managed`。没有执行真实游戏记录删除。

## 验证与安装

- `dotnet build VniteGameCache.sln --configuration Release --no-restore -m:1 -nr:false`：通过，0 warning、0 error。
- 控制台测试：11/11 通过。其余 .NET 项目测试在更名前的完整运行中通过；当时控制台有 2 项旧文案断言失败，更新断言后控制台单项重跑通过。
- 插件 `npm run build` 与 `npm test`：通过（沙箱不允许创建测试用符号链接，完整测试在提权环境通过）。
- 发布控制台到 `dist/current/bin`，发布插件到 `dist/current/plugin` 和 `%APPDATA%/vnite/app/plugins/vnite-game-cache`；更新 `SHA256SUMS.txt` 的 120 个文件校验项，安装脚本校验通过。
- 最终安装的 ControlPanel DLL SHA-256：`B492A7F18EFDE922AC4C089EE06801D30548FC8120B5E4A09130B92EC79895B6`；旧文件备份在 `update-backups/record-delete-ui-20261030`。
- 最终安装的插件 `index.js` SHA-256：`6837AB04A6D0B02CD290DB7AC22E2B114BE2689129CDF089FDC3AA4778D1ACDE`。
- Vnite 正常退出后重新启动；实际插件日志记录 `activate`。控制台进程从 `dist/current/bin/VniteGameCache.ControlPanel.exe` 启动。

## 边界

- 没有删除任何实际游戏记录、缓存或备份，也没有点击破坏性按钮进行真实验收。
- 有 Save Profile 的游戏目前必须先另行处理存档配置才能删除 VGC 记录；没有提供单游戏备份索引迁移或自动清理全部残留文件。
- 解除接管后 Vnite 的 VGC 启动字段会清空；重新接管或手动设置启动程序前，该条目可能不能直接启动。
