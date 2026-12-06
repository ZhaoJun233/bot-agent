# 变更日志

本文件记录仓库对外可见的变化，格式参考 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)，
版本号遵循 [语义化版本](https://semver.org/lang/zh-CN/)。

- 只维护 **Unreleased** 与**最近两个已发布版本**；更早版本的完整说明在
  [GitHub Releases](https://github.com/ZhaoJun233/bot-agent/releases)。
- 版本号的**唯一真源**是 `Directory.Build.props` 的 `<Version>`（#122）。csproj 里再写 `<Version>`
  会悄悄压过它，ArchitectureProbe 与 CI 都会判红。
- 发版顺序固定：改 `<Version>` → 把 Unreleased 段改成新版本段 → 打 `vX.Y.Z` tag → CI 在 tag 上断言
  tag 与 `<Version>` 一致 → 发布。详见 [docs/operations/release-checklist.md](docs/operations/release-checklist.md)。

## [Unreleased]

## [2.4.0] - 2026-12-06

### Added

- **持久 Agent Session 内核与输入队列（[ADR-0012](docs/decisions/0012-persistent-agent-session-kernel-and-input-queue.md)）**：新增 SQLite Schema v16 四张会话内核表（`agent_sessions`、`agent_rollout_entries`、`agent_input_queue`、`agent_model_attempts`）、`agent-sessions.json` 一次性只读导入、`AgentSessionCoordinator` 5 类队列原语及非破坏性 Compact/Fork 与分级留存。
- **执行目标抽象、环境快照与工具级审批（[ADR-0013](docs/decisions/0013-execution-target-env-snapshot-native-tools-and-tool-approval.md)）**：引入 `IExecutionTarget` / `LocalContainerExecutionTarget`（`edit_file` / 有界异步 `write_stdin`）、确定性 `EnvironmentSnapshot` 与允许目录 `SKILL.md`/`AGENTS.md` 发现、`AgentModelClient` 原生 Tool Calling 与可观测 JSON 回退，以及 Schema v17 工具级挂起/恢复审批与重启对账（`lost_on_restart`）。
- **1 层持久异步子代理与受权检索（[ADR-0014](docs/decisions/0014-single-layer-subagents-authorized-search-and-workconsole-transcript.md)）**：新增 Schema v18 `agent_subagents` 与禁嵌套触发器、Owner-only 根授权与默认只读子代理协调、`search_sessions`/`spawn_agent`/`agent_control` 工具及 `19` 条 `/zba/v1/agent/sessions*` 控制面路由。
- **定时任务解耦与受控 Wake 端点（[ADR-0015](docs/decisions/0015-scheduler-decoupling-and-controlled-wake-endpoints.md)）**：为 `ScheduledJobRecord` 增加可选来源/执行/投递三元解耦（严格守卫 QQ 官方被动投递），新增 Schema v19 `agent_wake_endpoints` 与 `agent_wake_batches`（默认关闭、独立 Bearer/HMAC-SHA256 秘钥并拒绝 ZBA 令牌、防洪合并窗口与归档级联停用）。
- **POC 门控的远端 `.NET 10 NativeAOT` Execution Node（[ADR-0016](docs/decisions/0016-remote-nativeaot-execution-node.md)）**：新增默认关闭的零反射单文件 `BotAgent.ExecutionNode`、出站 WS + Server Pin + 一次性配对口令、32 字节命令级临时 Bearer Token 即时吊销、`switch_target` 句柄亲和与 `/zba/v1/execution-nodes*` 控制面，使 ZBA v1 契约扩展至 **125** 条路由与 **8** 条非 ZBA 宿主端点。
- **Web 控制台现代化重构（Phase 1–4）**：全新 Always-On Personal Agent Hub（默认 `#/chat` 线程化 Agent 工作台 + 4 组 10 项独立 `#/settings/:section` 设置中心）、Ink & Mineral 6 位色板双主题设计体系、零 `v-html` 的 `SafeMarkdown`、直连 `ExecutionNode`/`Wake`/`Attempts` 控制面及 6 视口双主题视觉与全浏览器 E2E 回归体系。

### Changed

- **清理 Retired `pi`/`Device` 死代码并拆分热路径**：下线已退役 `pi` 字段并拆分 `AgentCommandService` 与 `ServerAgentRunner`，将 `ServerAgentRunner.cs` 移出 `FileIoAllowedFiles`（`FileIoTotal` 收紧 `56 -> 55`）；`WorkspaceService` 接入统一会话历史同步；合成测试套件扩展至 **99** 个独立场景标签（**101** 项注册，`S1–S178`）。
- **前端导航、Hash 路由与 E2E 助手统一**：收敛旧 `WorkConsoleTranscript`/`AgentSubagentDrawer` 至统一工作台与设置中心体系，统一 `#/chat` / `#/settings/:section` Hash 路由守卫及全量 Playwright E2E 导航助手。

### Fixed

- **Phase A–E 对抗复审 Round 1 整改闭环**：修复 `/zba/v1/approvals` 工具级审批去重与 `DecideApprovalAsync` 直连恢复、补全 `NodeLocalExecutor` 逐段父目录/叶/循环符号链接防逃逸、`WakeEventDispatcher` 窗口/尾帧自动刷出与防洪驱逐落库、`StopRunAsync`/`TryReserveRunSlot`/取消幂等键防并发竞态、`DispatchToolBatchAsync` 防孤儿 `tool_call` 与同步进程超时强杀回收、`AgentScopeGuard` 隔离子代理同域访问与禁止分叉，并将无界回执缓存收敛为有界 `BoundedReceiptCache`（512 FIFO）。
- **前端现代化重构对抗复审 Round 1 整改闭环**：修复并发 `refresh()` / `loadSessionDetail()` 代次与 `busySeq` 竞态、草稿新建/分叉会话即时写回、`AgentQueueStrip` IME 组合键提交、`App.vue` + 工作台双重审批轮询去重、`hash-route` 并发历史跳转序列号去重、归档提示及设置导航草稿徽标与双 `listWakes()` 加载问题，并清理 `.smyw/` 仓库跟踪。

### Upgrade notes

- **数据库前向增量迁移（Schema `15 → 19`）**：从 `v1.5.0`/`v2.0.1` 原地升级时，SQLite `PRAGMA user_version` 将自动前向迁移至 `19`（增量新增 `agent_*` 会话内核/审批快照/1 层子代理/受控 Wake 表与触发器）；若数据根存在历史 `agent-sessions.json`，首次启动将由 `LegacyAgentSessionImporter` 一次性只读导入 `v16` 并归档为 `agent-sessions.json.migrated`。
- **SPI `2.0.0` 与市场插件兼容**：与既有 SPI `2.0.0` 及官方市场 `13` 枚 `preset.feature.*` `2.0.0` 插件完全兼容，无需重装；`ExecutionNode` 与 `Wake` 端点默认关闭，按需启用。
- **双回滚点护栏**：跨 schema 原地升级前须按[回滚预案](docs/operations/rollback-playbook.md)成对留存 Web 静态资源、数据库 `VACUUM INTO` 快照、`data/plugins/` 快照与上一版本容器镜像标签；仅在生产启用 `qqchat-bot` 热更新，严禁触碰协议端。

## [2.0.1] - 2026-12-04

### Fixed

- 修复 `PluginSharedContractRegistry.IsKnownHostContractIdentity` 在 `host-distribution://` 原地升级校验路径上的宿主契约版本判定，允许匹配同 `Name`/`Owner` 且 `contractVersion <= hostVersion` 的历史宿主契约（如 `v1.5.0` 留存的 `v1` 版 `BotAgent.Platforms.Contracts`），确保 `system.platform-qq-private`、`system.platform-feishu` 与 `system.platform-qq-official` 在 `v1.5.0 → v2.0.x` 跨主版本原地升级时自动迁移至 SPI `2.0` 而不再滞留 `plugin_metadata_unreadable`；常规导入、Strict 校验与运行期绑定仍严格 Fail-Closed。
- 修复 `OfficialPresetPolicy`（`IsApprovedOfficialOrLegacyManifest` / `AreSharedContractsAuthorized`）对 `1.x`（`1.0.0` / `1.1.x`）官方市场 `preset.feature.*` 插件历史自持 `v1` 契约清单的兼容识别，打通 `v1.5.0 → v2.0.x` 原地升级中 ZBA 从 `1.1.x` 升级至 `2.0.0` 的 `preserved_settings` 预检，同时保持运行时 `Bind` 严格锁定 SPI `2.0` 官方契约版本。
- 在 `BotAgent.PluginPackageProbe` 与 `BotAgent.PluginMarketProbe` 补齐 `v1.5.0 → v2.0.x` 跨主版本原地升级正向与 Fail-Closed 负向回归探针。

[Unreleased]: https://github.com/ZhaoJun233/bot-agent/compare/v2.4.0...HEAD
[2.4.0]: https://github.com/ZhaoJun233/bot-agent/compare/v2.0.1...v2.4.0
[2.0.1]: https://github.com/ZhaoJun233/bot-agent/compare/v2.0.0...v2.0.1
