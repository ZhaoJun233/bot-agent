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

### Added

- **持久 Agent Session 内核与输入队列（[ADR-0012](docs/decisions/0012-persistent-agent-session-kernel-and-input-queue.md)）**：新增 SQLite Schema v16 四张会话内核表（`agent_sessions`、`agent_rollout_entries`、`agent_input_queue`、`agent_model_attempts`）、`agent-sessions.json` 一次性只读导入、`AgentSessionCoordinator` 5 类队列原语及非破坏性 Compact/Fork 与分级留存。
- **执行目标抽象、环境快照与工具级审批（[ADR-0013](docs/decisions/0013-execution-target-env-snapshot-native-tools-and-tool-approval.md)）**：引入 `IExecutionTarget` / `LocalContainerExecutionTarget`（`edit_file` / 有界异步 `write_stdin`）、确定性 `EnvironmentSnapshot` 与允许目录 `SKILL.md`/`AGENTS.md` 发现、`AgentModelClient` 原生 Tool Calling 与可观测 JSON 回退，以及 Schema v17 工具级挂起/恢复审批与重启对账（`lost_on_restart`）。
- **1 层持久异步子代理与 WorkConsole Transcript UI（[ADR-0014](docs/decisions/0014-single-layer-subagents-authorized-search-and-workconsole-transcript.md)）**：新增 Schema v18 `agent_subagents` 与禁嵌套触发器、Owner-only 根授权与默认只读子代理协调、`search_sessions`/`spawn_agent`/`agent_control` 工具、`19` 条 `/zba/v1/agent/sessions*` 控制面路由，以及前端 `WorkConsoleTranscript`、`AgentInputQueuePanel` 与 `AgentSubagentDrawer`（含 Playwright E2E）。
- **定时任务解耦与受控 Wake 端点（[ADR-0015](docs/decisions/0015-scheduler-decoupling-and-controlled-wake-endpoints.md)）**：为 `ScheduledJobRecord` 增加可选来源/执行/投递三元解耦（严格守卫 QQ 官方被动投递），新增 Schema v19 `agent_wake_endpoints` 与 `agent_wake_batches`（默认关闭、独立 Bearer/HMAC-SHA256 秘钥并拒绝 ZBA 令牌、防洪合并窗口与归档级联停用）。
- **POC 门控的远端 `.NET 10 NativeAOT` Execution Node（[ADR-0016](docs/decisions/0016-remote-nativeaot-execution-node.md)）**：新增默认关闭的零反射单文件 `BotAgent.ExecutionNode`、出站 WS + Server Pin + 一次性配对口令、32 字节命令级临时 Bearer Token 即时吊销、`switch_target` 句柄亲和与 `/zba/v1/execution-nodes*` 控制面，使 ZBA v1 契约扩展至 **125** 条路由与 **8** 条非 ZBA 宿主端点。

### Changed

- **清理 Retired `pi`/`Device` 死代码并拆分热路径**：下线已退役 `pi` 字段并拆分 `AgentCommandService` 与 `ServerAgentRunner`，将 `ServerAgentRunner.cs` 移出 `FileIoAllowedFiles`（`FileIoTotal` 收紧 `56 -> 55`）；`WorkspaceService` 接入统一会话历史同步；合成测试套件扩展至 **99** 个独立场景标签（**101** 项注册，`S1–S178`）。

### Fixed

- **Phase A–E 对抗复审 Round 1 整改闭环**：修复 `/zba/v1/approvals` 工具级审批去重与 `DecideApprovalAsync` 直连恢复、补全 `NodeLocalExecutor` 逐段父目录/叶/循环符号链接防逃逸、`WakeEventDispatcher` 窗口/尾帧自动刷出与防洪驱逐落库、`StopRunAsync`/`TryReserveRunSlot`/取消幂等键防并发竞态、`DispatchToolBatchAsync` 防孤儿 `tool_call` 与同步进程超时强杀回收、`AgentScopeGuard` 隔离子代理同域访问与禁止分叉、`WorkConsoleTranscript.vue` 异步代次/会话/`client`/写权限后置守卫，并将无界回执缓存收敛为有界 `BoundedReceiptCache`（512 FIFO）。

## [2.0.1] - 2026-12-04

### Fixed

- 修复 `PluginSharedContractRegistry.IsKnownHostContractIdentity` 在 `host-distribution://` 原地升级校验路径上的宿主契约版本判定，允许匹配同 `Name`/`Owner` 且 `contractVersion <= hostVersion` 的历史宿主契约（如 `v1.5.0` 留存的 `v1` 版 `BotAgent.Platforms.Contracts`），确保 `system.platform-qq-private`、`system.platform-feishu` 与 `system.platform-qq-official` 在 `v1.5.0 → v2.0.x` 跨主版本原地升级时自动迁移至 SPI `2.0` 而不再滞留 `plugin_metadata_unreadable`；常规导入、Strict 校验与运行期绑定仍严格 Fail-Closed。
- 修复 `OfficialPresetPolicy`（`IsApprovedOfficialOrLegacyManifest` / `AreSharedContractsAuthorized`）对 `1.x`（`1.0.0` / `1.1.x`）官方市场 `preset.feature.*` 插件历史自持 `v1` 契约清单的兼容识别，打通 `v1.5.0 → v2.0.x` 原地升级中 ZBA 从 `1.1.x` 升级至 `2.0.0` 的 `preserved_settings` 预检，同时保持运行时 `Bind` 严格锁定 SPI `2.0` 官方契约版本。
- 在 `BotAgent.PluginPackageProbe` 与 `BotAgent.PluginMarketProbe` 补齐 `v1.5.0 → v2.0.x` 跨主版本原地升级正向与 Fail-Closed 负向回归探针。

## [2.0.0] - 2026-12-04

### Added

- **全链路 CD 工程（`.github/workflows/cd.yml`）**：新增可复用确定性发布构建器 `build/package-release.py` 与远端双回滚原子部署引擎 `tools/deploy-remote.py`，支持 `v*` Tag 检验 `CI` 门禁后构建 **7 件套** GitHub Release（`linux-x64`、`web`、`plugin-sdk` 三个 `.tar.gz` + `Dockerfile.app.txt`、`BUILD-INFO.json`、`INSTALL.md`、`SHA256SUMS.txt`）与推送 `ghcr.io/zhaojun233/bot-agent` 镜像，经 `production` Environment 审批部署或按时间戳回退；补齐 [docs/operations/release-checklist.md](docs/operations/release-checklist.md) 与 `tests/BotAgent.ServerFilesProbe/test_cd_pipeline.py`。
- **插件 SPI `2.0.0` 与 `BotAgent.TestKit`（ADR-0011 Stage 6C）**：将 `contracts/*` 收敛为 **7 个 SPI `2.0.0` 契约工程**（`Plugin`、`Quota`、`Media`、`Profiles`、`Agent`、`Conversation`、`Platforms`）并保留 `1.x` 旧包加载桥接；新增原生轮次上下文/发送贡献者（`ITurnContextContributor`、`ITurnDeliveryContributor`）、插件命令转发桥、生命周期/定时事件、防污染注入转义与异常隔离；新增 `src/BotAgent.TestKit` 随 `plugin-sdk.tar.gz` 分发供插件离线确定性测试。
- **统一入站驱动与精简 Kestrel（ADR-0010 Stage 5C）**：引入 `IInboundHttpServer`、`IPlatformWebhookRegistry` 与零 MVC/Razor 精简 `KestrelInboundHttpServer` 替代宿主 HTTP 主监听，`Dockerfile.app` 切换至 `aspnet:10.0` 固定 digest 基座。
- **平台主干反转与结构化 `MessageSegment`（ADR-0009 Stage 5A/5B）**：宿主/引擎反转依赖至 `IPlatformAdapter`、`IPlatformMessenger`（4 层出站拦截链：`RiskBackoff → AuditAndMask DLP → OwnMessageLedger → TraceMetrics`）、`IPlatformEventBus` 与不可变 `PlatformEvent` 树；`messages` 表幂等新增 `segments_json TEXT` 支持结构化消息段持久化；`/readyz` 聚合全部已启用平台驱动状态。
- **SQLite 增量持久化与逆序停机（ADR-0008 Stage 3–4）**：新增 `IConversationBatchRepository` 增量写入与 WAL/Trace/SSE 背压限流、不可变 `TurnExecutionContext` 及 `IHostedComponent` 6 阶段逆序优雅停机。
- **写工具审批闭环与能力策略（ADR-0007 Stage 2）**：将 `knowledge` 写工具接入 `realApprovableIds`，冻结建单参数并防伪造确认；放行插件自定义非保留 `FeatureKey`。

### Changed

- **IntegrationHarness 全量迁往 ZBA v1（Stage 6A）**：集成套件与测试夹具全部迁移至 `/zba/v1/*`，并扩展至 88 个已注册合成场景（`S1–S166`）。
- **核心存储瘦身与棘轮收紧（Stage 6B）**：完成 `ConfigurationStore`（`<= 1000`）与 `SettingsStore`（`<= 1000`）职责拆分；`Baseline.cs` `MaxFileLines` 自 `1591` 收紧至 **`1355`**（`OpenAiClient.cs`）。
- **个人工作台与控制面完善**：前端控制台收口为 3 组 9 项导航（新增独立 `workspace:owner` 个人工作台视图）、托管 MCP 服务器管理与增量日志流（`/zba/v1/logs/feed`），Vite 开发代理全面切向 `/zba`。

### Removed

- **彻底退役旧 `/api/*` 控制面（Stage 6B）**：删除全部 `PanelLegacy*.cs` 兼容路由与 `/api/*` 管理端点（仅保留声明式外部平台 Webhook `/api/webhooks/feishu`）；未匹配控制面路径统一返回 `404`。
- **移除 `BotAgent.Research.Contracts` 独立契约包**：相关能力收归通用 SPI 2.0 工具/诊断机制（诊断接口迁至 `/zba/v1/diagnostics/search`）。

### Upgrade notes

- **SPI 2.0 与官方插件市场**：本版本内置 `7` 个契约工程（SPI `2.0.0`）与 `9` 个 `system.*` 核心/平台包，配合官方插件市场 `ZhaoJun233/bot-agent-plugins` 提供的 `13` 枚 `preset.feature.*` `2.0.0` 插件（`MinimumHostVersion = 2.0.0`），同时保留 `1.x` 旧包加载桥接以支持平滑升级。
- **传输层与控制面变更**：入站 HTTP 主监听切换至精简 Kestrel（`Dockerfile.app` 基础镜像切至固定 digest 的 `aspnet:10.0`），旧 `/api/*` 管理端点全面退役（统一迁移至 `/zba/v1/*`，仅保留声明式 Webhook `/api/webhooks/feishu`）。
- **数据库与双份回滚快照**：物理 SQLite `PRAGMA user_version` 维持 `15`（`messages.segments_json TEXT` 幂等增量向后兼容）。升级前须按 [回滚预案](docs/operations/rollback-playbook.md) 成对保留旧容器镜像、Web 静态资源、`VACUUM INTO` 数据库快照与 `data/plugins/` 快照。

[Unreleased]: https://github.com/ZhaoJun233/bot-agent/compare/v2.0.1...HEAD
[2.0.1]: https://github.com/ZhaoJun233/bot-agent/compare/v2.0.0...v2.0.1
[2.0.0]: https://github.com/ZhaoJun233/bot-agent/compare/v1.5.0...v2.0.0
