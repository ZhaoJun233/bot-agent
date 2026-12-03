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

## [1.5.0] - 2026-11-25

### Added

- **Phases 1–5 核心能力演进**：完成对话画像（Conversation Profile）、飞书文档读取/群聊摘要/语音转文字（STT）、可撤销分层记忆与知识库授权、统一任务运行时（`AgentTaskRuntime`）/RBAC/审批隔离/MCP 工具治理，以及定时调度器、个人待办（Personal Todo）与个人工作区能力收敛。
- **双语工程技术文档集中化**：将架构、核心业务规则（`core-business-rules`）、数据库设计（`database-design`）、运维手册（`runbook`）、工程规范与 ADR（`engineering-standards-and-adr`）集中沉淀至 `docs/` 并补齐英文镜像；集中待确认项清单（`docs/open-questions.md`）12/12 闭环。

### Changed

- **Web 管理控制台领域化重构**：按「工作台 / 接入与扩展 / 运行与观测」重塑 3 组 8 项一级导航，独立拆分为 **模型供应商**、**消息平台**、**插件中心** 与五分区 **系统配置**（含 `system.*` 核心系统包只读总览表），不再将所有后端包平铺至单一能力卡片墙；统一模型配置术语为「模型供应商」。
- **模块化设计系统与沙箱主题同步**：将前端样式拆分为 6 层（`tokens` / `reset` / `layout` / `components` / `responsive` / `base`），新增 `UiSwitch`（44×24px WCAG 2.2 达标）、`UiTabs`、`UiBanner`、`UiConfirmDialog`、`UiEmptyState` 与右侧抽屉详情；运行时插件沙箱 iframe（表情包、Token 配额等）自动同步宿主深浅主题，并支持从插件卡片一键「打开界面」。
- **平台驱动「接入与策略」包级前端解耦**：将 QQ 私域、QQ 官方开放平台、飞书与本地调试 4 个驱动的标量字段、秘密槽位（飞书专属槽位 3/4/5）、字段标签/提示、凭据说明与策略输入文案全部下沉至各自 `packages/platform-*/frontend/presentation.ts`；「消息平台」页移除页头聚合按钮，每张驱动卡片的「接入与策略」直达该驱动专属配置抽屉，并按 `platformId` 切片展示与保存 `platformPolicies` 条目（系统配置页的 `system.platform-*` 跳转同步直达对应驱动抽屉）。
- **模型供应商 API 地址与密钥集成**：将模型 `API 根地址`（`modelBaseUrl`）、`默认模型`（`model`）与 `API Key`（`Slot 0` 与独立凭据）全部收归对应模型供应商卡片与 `ProviderEditorDialog` 内联管理；`primary` 直接管理主模型地址、默认模型与 Slot 0 密钥并锁定优先级/启用态/删除，非主供应商默认采用独立 API Key 并自动派生 `credentialKey`（支持在折叠高级区自定义或复用已有键）；页头「路由与采样参数」（`scope="models"`）精简为纯路由与采样设置，移除重复的主模型 URL/密钥及旧注册表。
- **13 项对话功能插件迁出宿主至官方市场**：将 13 个 `preset.feature.*` 功能插件（`digest`、`documents`、`knowledge`、`music`、`personal-todo`、`poke`、`profiles`、`scheduler`、`stickers`、`token-quota`、`vibes`、`voice`、`websearch`，首版 `1.1.0`）迁出主仓库并移交官方市场仓库 `ZhaoJun233/bot-agent-plugins` 独立发布；宿主内建发行包精简为 **9 个 `system.*` 核心与平台包**（`19` 个 `contracts/*` 工程，`bundle_releases=9`），新实例默认 0 预装功能插件且启动零自动下载，需在 `/web/`「插件中心」按需安装；新增 `OfficialPresetPolicy` 保持对既有 `1.0.0` `host-distribution://` 状态封套、历史配置与 `tenant_quotas` 账本的平滑兼容与升级/卸载，并将历史配额迁移 SQL（`preset.token-quota.14-15.{up,down}.sql`）迁入 `src/BotAgent.Storage/Schema/`，静态前端呈现注册与配额共享类型迁入 `contracts/ui/{presentations,quotas}/`。
- **全站操作与观测打磨**：顶栏常驻全局管理员模式切换；系统配置提供多行文本域与字符计数；系统概览组件表支持按领域直达下钻；轨迹页新增节点级耗时明细抽屉；运行日志终端新增自动换行切换与同步状态提示。
- **运维脚本与前端工具链更新**：将 `start.sh` 中已退役的旧响应节奏变量迁移至 `ReplyPacing` 环境变量；更新前端测试工具链至 `@playwright/test 1.65.1`、`@vue/test-utils 2.6.0` 与 `vitest 5.1.1`（#173）。

### Fixed

- 修复 `SettingsStore.PrepareRegisteredProviders` 在同一配置事务中校验新登记或更新的模型供应商时未先观测本次 `proposedMutations` 新写入的独立 `ModelCredentialKey` 导致单步新建/换键必报 `credential_required` 的问题，并对齐 `Ollama` 无密钥启用的校验规则；同步修复前端配置提交错误摘要未透传结构化 `result.errors`（如 `endpoint_authorization_required` / `credential_required`）的问题。
- 修复平台访问策略编辑器在禁用规则（`actionKind` 1→0）时的校验死锁问题、嵌入配置页重复元信息渲染、「消息平台」未决提交恢复横幅 target 匹配遗漏及空 `instanceId` 卡片尾部悬空斜杠展示。
- 修复右侧抽屉入场动画瞬时越过视口右边界、Firefox 品牌标识次像素高度偏差与 `restart.spec.ts` 等待宿主完全就绪竞态，以及 `ConversationProfileEditor` 与 `WorkspacePage` 在后台轮询重载期间覆盖用户草稿的竞态（`WebKit`）。
- 修复禁止执行工具时未记录 `tool_not_fixed` 审计日志的问题；修正非 `@bot` 群聊文件消息静默吞没（区分被动 `group_upload` 与普通消息）以及 `UnifiedMemoryTurn` 受控记忆持久化的顺序边界。

### Upgrade notes

- **裸宿主与官方插件市场安装**：本版本宿主仅内置 `9` 个 `system.*` 核心与平台包及 `19` 个 `contracts/*` 工程（`bundle_releases=9`）；全新部署默认预装 `0` 个功能插件且启动阶段不会自动联网下载。需要 13 项功能插件时，请在 `/web/` 管理控制台「插件中心」从 `ZhaoJun233/bot-agent-plugins`（`1.1.0`）按需安装或升级；既有实例携带的 `1.0.0` `host-distribution://` 状态封套可直接升级至 `1.1.0` 或干净卸载。
- **数据库与双份回滚快照**：物理 SQLite `user_version` 为 `15`（`preset.token-quota` `14–15` 迁移脚本保留于 `BotAgent.Storage/Schema/`）。从 `v1.4.0` 升级前请按 [回滚预案](docs/operations/rollback-playbook.md) 同时保留 `qqchat-agent:prev`、`data/botagent.db`（`VACUUM INTO`）与 `data/plugins/` 备份；`v1.4.0 ↔ v1.5.0` 间回退必须成对恢复两份数据快照。
- **旧配置迁移提示**：`data/settings.json` 继续仅用于一次性旧配置导入（由 `LegacyJsonImporter` 导入后归档至 `legacy-json/`），计划于 `v2.0` 正式移除旧 JSON 导入通道。

## [1.4.0] - 2026-11-10

### Added

- 统一记忆首版：本人确认有限偏好、逐目标共享授权、版本修改、撤销和遗忘；功能默认关闭，治理身份单独配置（#153）。
- 可选回复节奏：群聊与私聊的连续发言等待、群聊参与概率与冷却、全局容量约束；保存设置后启用（#151）。
- 扩展目录支持统一展示及受控的托管/Python 包安装、启用、停用、更新、回退和卸载；Python 包使用标准库依赖模式（#152）。
- Web 任务页可导出有容量上限的本次客户端任务统计，并标明受理、重放、未知结果和测量缺口。

### Changed

- 系统设置与插件设置统一到对应能力入口，补齐运行反馈、独立前端部署说明和任务恢复操作指南。
- 整合主分支依赖：ModelContextProtocol.Core 2.4.0、Vue 3.5.45、Vite 8.3.6、Vitest 5.1.0、Playwright 1.65.0；CI 使用 setup-dotnet 6.1.0。
- 前端开发环境要求 Node.js ^22.22.2、^24.15.0 或 >=26.0.0。TypeScript 更新至 6.0.3，配合 vue-tsc 3.3.14；类型检查和构建保留编译器兼容性检查及 TypeScript <7 约束（#142、#160）。
- 纳入 .NET 依赖补丁及 GitHub Actions 更新；常规依赖更新统一向 dev 提交（#159、#161、#162）。

### Fixed

- 配置提交遇到不完整或矛盾响应时保留草稿与原操作键；可在刷新后手动查询既有回执，避免误判保存状态。
- 任务回执文件无法读取或已初始化记录丢失时，停止新的任务受理并显示可判断的恢复状态。
- 任务取消和结果读取分别维护进行状态，一方完成不会提前开放另一方的重复请求。
- 决定请求期间切页、切换模式或写入状态后保留结果未知；锁定或登录失效后，同身份重连也保留限制，等待原请求结束、重新读取队列后才允许新的决定（#162）。
- 扩展操作及声明式设置遇到含糊 HTTP 响应时保留原操作键，先查询原回执，再判断后续操作（#162）。
- 扩展依赖校验覆盖运行时、精确版本与待处理状态，避免接受不符合运行条件的包组合（#162）。
- Docker 健康检查与宿主端口配置保持一致；源码镜像构建引入根版本属性，避免程序集版本回落（#162）。
- 已结束的扩展操作允许正常离开页面；统一记忆遗忘与回复节奏共享容量的处理保持一致。

### Upgrade notes

- 后端继续使用 .NET 10；Linux x64 + Docker 采用预构建产物及独立 Web 资源。升级前请按[回滚预案](docs/operations/rollback-playbook.md)留存可恢复的应用、数据库与前端版本。
- 从公开 v1.3.0 升级时，物理数据库结构由 13 迁移至 14。旧宿主不能直接打开新版结构；回退必须恢复匹配的数据库快照，不能只替换二进制。
- 统一记忆和回复节奏的启用仍由各自设置决定。固定示例包验证不代表完整市场确认；Python 进程生命周期管理不提供文件或网络隔离。
- 实际使用观察暂缓。客户端统计、任务完成状态与合成回归不代表实际用途、费用或维护时间结论。

[Unreleased]: https://github.com/ZhaoJun233/bot-agent/compare/v1.5.0...HEAD
[1.5.0]: https://github.com/ZhaoJun233/bot-agent/compare/v1.4.0...v1.5.0
[1.4.0]: https://github.com/ZhaoJun233/bot-agent/compare/v1.3.0...v1.4.0
