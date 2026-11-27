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
