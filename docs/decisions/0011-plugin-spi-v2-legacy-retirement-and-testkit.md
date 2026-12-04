# ADR-0011：分层插件 SPI 2.0、旧控制面分步退役、配置瘦身与 `BotAgent.TestKit`

- 状态：Stage 6（`v2.0.0` 正式版）架构演进设计基线；遵循 [ADR-0007](0007-write-tool-approval-and-plugin-capability-policy.md)、[ADR-0008](0008-incremental-persistence-io-isolation-and-turn-context.md)、[ADR-0009](0009-platform-trunk-inversion-and-message-segments.md)、[ADR-0010](0010-unified-inbound-transport-driver.md)、[Baseline.cs](../../tests/BotAgent.ArchitectureProbe/Baseline.cs) 与 [SECURITY.md](../../SECURITY.md) 全部隐私与架构红线。
- 关联：`BotAgent.Plugin.Contracts`、`contracts/*`、`ZbaRoutes`、`PanelRoutes`、`PanelLegacy*`、`AppSettings`、`ConfigurationStore`、`SettingsStore`、`BotAgent.IntegrationHarness`、`BotAgent.TestKit`、`ZhaoJun233/bot-agent-plugins`。

---

## 1. 背景与问题

在 Stage 1–5 完成生产漏洞修复、SQLite 增量持久化、OneBot 有界异步化、平台主干反转（`PlatformEvent` / `MessageSegment`）与精简 Kestrel 统一入站驱动后，向 `v2.0.0` 正式版收口前仍存在四项历史结构债：

1. **契约工程碎片化与 `ToolCategory` 冻结债**：当前 [Baseline.cs](../../tests/BotAgent.ArchitectureProbe/Baseline.cs) 登记了 19 个 `contracts/*.csproj`（多数仅为一两枚内置/市场功能插件承载单一静态接口与枚举，新增正交能力需跨双仓改多个专项契约）；Stage 2 为锁住 19 个 `SharedContracts` ABI SHA-256 而推迟的 `ToolCategory.KnowledgeWrite` 等 `2.0` 契约升级待统一落地。
2. **双面板入口并存与 `IntegrationHarness` 历史依赖**：`src/web` 前端已 0 引用旧 `/api/*`（100% 走 ZBA `/zba/v1/*`），但 `tests/BotAgent.IntegrationHarness` 仍有 40+ 个场景文件调用 `/api/settings`、`/api/traces`、`/api/approvals*`、`/api/agent/sessions`、`/api/platforms`、`/api/conversations/*`、`/api/profiles/*` 及运维端点，导致 [PanelRoutes.cs](../../src/BotAgent.Headless/Adapters/Panel/PanelRoutes.cs) 与 `PanelLegacy*.cs`（6 文件 644 行）无法安全下线。
3. **`ConfigurationStore` / `SettingsStore` / `AppSettings` 膨胀与棘轮贴线**：全仓最大源文件 [ConfigurationStore.cs](../../src/BotAgent.Storage/ConfigurationStore.cs) 仍达 `1591` 行（贴着 `MaxFileLines <= 1591` 棘轮），[SettingsStore.cs](../../src/BotAgent.Headless/Adapters/Persistence/SettingsStore.cs) 达 `1207` 行，`AppSettings.Part1–5.cs` 合计 `907` 行将核心开关与大量插件/平台设置耦合于同一单体类型；且全仓尚有 9 个 `src/` 文件超过 `1000` 行，改动前须先做边界审查。
4. **缺少统一内存态插件测试工具链**：插件作者与官方插件市场仓缺少轻量内存态测试脚手架，简单规则测试不得不拉起完整 `Headless` 进程或手写重复 stub。

---

## 2. 全仓超大文件（`> 1000` 行）边界审查与 `ConfigurationStore` / `SettingsStore` 拆解清单

按仓库大文件治理规则（超过 `1000` 行的源文件改动前必先审查职责边界；严禁仅为凑行数做机械 `partial` 切分或弱化棘轮），Stage 6A 基线统计全仓 `> 1000` 行的 `src/` 文件共 9 份：

| 文件 | 当前行数 | Stage 6 处置策略 |
| :--- | :---: | :--- |
| `src/BotAgent.Storage/ConfigurationStore.cs` | `1591 -> 851` | **Stage 6B-2 已重构成型（`<= 1000` 行）**：抽离纯内存协作者 [ConfigurationIntentNormalizer.cs](../../src/BotAgent.Storage/ConfigurationIntentNormalizer.cs)（`842` 行，零 SQL 字面量），单连接事务与 `ConfigurationSqlPaths == 2` 不变 |
| `src/BotAgent.Model/OpenAiClient.cs` | `1355` | 保持（Stage 4 已抽离 `ModelChoiceContentExtractor.cs`），非 Stage 6 修改目标则不机械切分 |
| `src/BotAgent.Headless/Adapters/Persistence/SettingsStore.cs` | `1207 -> 750` | **Stage 6B-2 已重构成型（`<= 1000` 行）**：抽离 [SettingsScalarPatchApplier.cs](../../src/BotAgent.Headless/Adapters/Persistence/SettingsScalarPatchApplier.cs)（`195` 行）与 [RegisteredProviderConfigurationPlanner.cs](../../src/BotAgent.Headless/Adapters/Persistence/RegisteredProviderConfigurationPlanner.cs)（`388` 行），消除原机械 `CredentialFacts` 分片 |
| `src/BotAgent.Storage/AppDatabase.cs` | `1152` | 保持（Stage 3/5B 已在 [ADR-0008](0008-incremental-persistence-io-isolation-and-turn-context.md) / [ADR-0009](0009-platform-trunk-inversion-and-message-segments.md) 登记 7 组职责），严禁机械切分 |
| `src/BotAgent.Headless/Services/Agent/AgentCommandService.cs` | `1140` | 仅按需边界审查，非 Stage 6 目标不动 |
| `src/BotAgent.Platforms/Official/OfficialBotGateway.cs` | `1068` | 仅按需边界审查，非 Stage 6 目标不动 |
| `src/BotAgent.Engine/Permissions/ApprovalUseCase.cs` | `1024` | 仅按需边界审查，非 Stage 6 目标不动 |
| `src/BotAgent.Engine/Reply/ReplyPipeline.cs` | `1019` | Stage 2.1 / 5A 已完成主链收敛，保持不机械切分 |
| `src/BotAgent.Headless/Adapters/Panel/WebUiServer.cs` | `1005` | Stage 6B 退役旧 `/api/*` 后自然收缩并复核边界 |

其中 **`ConfigurationStore.cs`（`1591` 行）** 承担 5 组职责：① 配置代际激活、签名校验与防回滚楼层；② 配置快照读写投影（Overview/Editable/PluginSettings）；③ CAS 保存事务与 idempotency_key 幂等重放；④ 受管能力操作账本（`QueryManagedAsync` / `Execute` / `RecordApply`）；⑤ 启动兼容迁移与旧状态投影。Stage 6B 将②④从核心事务引擎抽离为独立内聚存储协作者（保持单连接事务边界与 SQL 归属白名单不变，维持 `SqlLiteralTotal <= 139`），把 `ConfigurationStore.cs` 与 `SettingsStore.cs` 均压降至 `<= 1000` 行，并将全仓 `MaxFileLines` 棘轮实测收紧至 **`1355`**（`OpenAiClient.cs`）。

---

## 3. 决策摘要与分批路线（6A → 6B → 6C）

Stage 6 按严格递增门禁分三批次实施，每批独立验证并在公开 `dev` 跑满全套 CI：

### 3.1 Batch 6A：Harness ZBA 迁徙前置（本批：`src/*` 与 `contracts/*` 零改动）
- 新增可复用回环测试助手 `tests/BotAgent.IntegrationHarness/ZbaHarnessClient.cs`（显式 `BOTAGENT_ZBA_TOKEN`、仅限 `127.0.0.1:<port>`、不污染 `StartBot` 默认环境，保护 `s54`/`s154`/`s155`/`s166` 未配置令牌 `503` Fail-Closed 用例）。
- 将 `IntegrationHarness` 全部通用设置读写（`/api/settings`）、决策轨迹（`/api/traces`）、审批读写与裁决（`/api/approvals*`）、服务器会话查询/确保（`/api/agent/sessions`）与驱动目录查询（`/api/platforms`）等价迁移至 `/zba/v1/*`；将 `S12`/`S15`/`S25`/`S27`/`S42` 只读聊天记录与成员档案持久化断言迁至 `DbProbe` 合成库只读探针（配合 WAL 防抖轮询等待），严禁通过 ZBA HTTP 暴露私域群聊原文或外部成员档案。
- 明确保留至 Batch 6B 一并清退的对象：
  1. 目前尚无 `/zba/v1/*` 对应路由的运维/自测/演练场子集（`backup` / `health-report` / `deploy` / `participation` / `tools` / `dashboard` / `local` / `qqlogin` / `auth` / `search/test` / `music` / `voice` / `stickers` / `agent/status` / `conversations` 写操作 / live `mood`）。
  2. 显式验证旧契约冻结/兼容语义的场景（`S62 LegacyVersionScenario`、`ResearchHttpCompatibilityChecks`、`S46 PanelToolsScenario`、`S17 LoginQr` 与各场景内旧秘密字段拒收回归点）。
  3. `PlatformWebhookRegistry` 声明式平台回调（如 `POST /api/webhooks/feishu`，属外部平台入站 Webhook 而非控制面 `/api/*`）。

### 3.2 Batch 6B：旧 `/api/*` 控制面退役、`AppSettings` 分片与 `ConfigurationStore`/`SettingsStore <= 1000`（Q9）
1. **补齐安全控制面缺口并清退残留调用**：在 [ZbaRoutes.cs](../../src/BotAgent.Panel/ZbaRoutes.cs) 与托管能力动作中补齐最小必要、默认脱敏的控制面入口（仅限系统运维与受控自测形状，不暴露私域群聊原文与成员档案），同步 `src/BotAgent.Panel/ZbaOpenApi.cs` 与 [docs/api-surface.md](../api-surface.md)；完成剩余 `IntegrationHarness` 场景、`src/web/tests/e2e/reply-pacing.spec.ts` 与 `ConfigurationContractTests.cs` 迁移，使全仓测试与前端对已退役旧 `/api/*` 调用降至 **0 处**。
2. **正式退役旧面与保留基线**：
   - 删除 `PanelLegacy*.cs`（6 个文件）及 `PanelRoutes.cs` / `WebUiServer.*.cs` 中已冻结的旧 `/api/*` 路由。
   - **明确保留**：`/healthz`、`/readyz`、`/status`、`/metrics`、`/favicon.ico`、全部 `/zba/v1/*`，以及 `PlatformWebhookRegistry` 声明式平台 Webhook 端点。
   - 同步更新 `docs/api-surface.md` 与 `BotAgent.ArchitectureProbe` 中旧路由字面量锚点（`/api/tools`、`/api/approvals/decide`、`/api/local/message`、`/api/traces`、`ResearchHttp` 旧路径检查），确保 `ArchitectureProbe` 校验真实现代 ZBA 锚点而不靠注释伪造。
3. **`AppSettings` 瘦身与配置/存储重构**：
   - 将原 `AppSettings.Part1–5.cs` 拆分为核心强类型切片（[AppSettingsSlices.cs](../../src/BotAgent.Core/Contracts/AppSettingsSlices.cs)、`AppSettings.Model.cs`、`AppSettings.Behavior.cs`、`AppSettings.AgentOps.cs`）与插件/平台绑定兼容层（`AppSettings.PluginBindings.cs`、[PluginSettingCatalog.cs](../../src/BotAgent.Core/Contracts/PluginSettingCatalog.cs)、[PluginSettingSlices.cs](../../src/BotAgent.Core/Contracts/PluginSettingSlices.cs)），[LegacyPluginConfigurationFields.cs](../../src/BotAgent.Core/Domain/Configuration/LegacyPluginConfigurationFields.cs) 扩展至全 7 个配置分区并严格维持 `Domain/` `<= 300` 行上限；同步保留 `BOTAGENT_*` / `QQCHAT_*` 环境变量 N1 兼容与旧 `qqchat.db` 一次性启动导入（Q9 运维底线）。
   - 重构 `ConfigurationStore.cs`（`1591 -> 851` 行）与 `SettingsStore.cs`（`1207 -> 750` 行）至 **`<= 1000` 行**，跑 `ArchitectureProbe --print` 并把 `Baseline.MaxFileLines` 棘轮从 `1591` 收紧至实测全仓最大值 **`1355`**（即 `OpenAiClient.cs`，遵循 §2 不对未改动的 6 个既有 `> 1000` 行编排/协议/DDL 单体文件做机械切分），维持 `SqlLiteralTotal <= 139`、`FileIoTotal <= 56` 与 `LongestMethodAnywhere <= 193`。

### 3.3 Batch 6C：分层 SPI 2.0、`BotAgent.TestKit` 与市场 `2.0.0` 发版波次（Q8, Q10, Q11）
1. **分层通用能力 SPI 2.0（Q8：19 → ~6–7 `contracts/*.csproj`）**：
   - 升级 `BotAgent.Plugin.Contracts` 至 `2.0.0`，确立 **7 个正交通用 SPI** 为一等公民：
     1. `IToolContribution`（纳入 `ToolCategory.KnowledgeWrite` 等 `2.0` 分类枚举补齐，接回 `ADR-0007` 推迟项）
     2. `ICommandContribution`
     3. `IEventHandlerContribution`（基于插件权限声明强制裁剪私域正文字段）
     4. `ITurnContextContributor`
     5. `IConversationLifecycleContribution`
     6. `IPlatformDriverContribution`（统一多实例与元数据声明）
     7. `IPackageDataStore` + `IPluginConfiguration`
   - 将绝大多数官方功能插件（`websearch` / `documents` / `digest` / `knowledge` / `scheduler` / `personal-todo` / `poke` / `vibes` / `music` / `healthreporting` / `modelservices`）与全部社区插件收敛到通用 SPI 与轻量共享契约模型。
   - **仅对深度耦合核心安全与投递不变量的极少数域保留精简专项契约**：
     - `BotAgent.Profiles.Contracts`（记忆敏感度与污点证明）
     - `BotAgent.Voice.Contracts` 与 `BotAgent.Stickers.Contracts`（富媒体去重投递不变量，评估合并或并列精简）
     - `BotAgent.Quota.Contracts`（配额账本与 ZBA 管理路由）
     - 宿主内建域精简保留：`BotAgent.Platforms.Contracts`、`BotAgent.Agent.Contracts`、`BotAgent.Conversation.Contracts`
     使 `contracts/*.csproj` 总数由 `19` 压降至 **6–7 个**，同步更新 `BotAgent.slnx`、`src/BotAgent.Headless/Dockerfile`、`build/release-projects.json` 与 `ArchitectureProbe` 注册表。
2. **外部/社区插件 Fail-Closed 安全边界（Q10）**：
   - 外部插件继续严禁注册任意公开 HTTP 业务路由或执行任意 SQL DDL；仅允许通过 `IPackageDataStore`（隔离 KV/文档）与沙箱 UI iframe（`origin === "null"`，ZBA 受控 Action 转发）交互。
3. **`BotAgent.TestKit` 沉淀与分发（Q11）**：
   - 新增内存态测试工具包 `src/BotAgent.TestKit`（基于 `IPlatformAdapter`、`IPlatformMessenger`、`PlatformEvent`、`MessageSegment` 与 `ICommandContribution`），提供 Fake Platform / Fake LLM / Fake Clock / 事件回放与出站段断言 DSL。
   - 随宿主 Release 与 `PluginSdkPath` 同步输出 `BotAgent.TestKit.dll`（与 `BotAgent.Plugin.Contracts.dll` 同口径），先在主仓探针与 `ZhaoJun233/bot-agent-plugins` 插件单测中实装验证。
4. **市场 `2.0.0` 双仓协同**：
   - 在官方插件市场仓 `ZhaoJun233/bot-agent-plugins` 同步迁徙 13 个官方插件至 `Plugin.Contracts 2.0.0` 与 `BotAgent.TestKit`（不可变双车道产物与严格 SHA-256 验证），并同步更新主仓 `.github/workflows/ci.yml` 引用的官方插件测试夹具版本，确保双仓均保持全绿。

---

## 4. 不可破坏的语义（及守护探针/场景）

- **单向无环工程依赖与域体积**：`BotAgent.Core` 全仓零 SQL / 文件 IO / 系统时钟；`Domain/**` 单文件 `<= 300` 行、单类型字段 `<= 10`、方法 `<= 25`；`ConcreteIoNews == 0`、`PanelAgentCalls == 0`、`SettingsAssignments == 0`、`ClockReads == 3`、`HttpClientNews <= 3`。
- **棘轮只降不升**：Batch 6A 不改动源码及任何基线阈值；Batch 6B 将 `ConfigurationStore.cs`（`851`）与 `SettingsStore.cs`（`750`）均压降至 `<= 1000` 行并把 `MaxFileLines` 从 `1591` 收紧至实测全仓最大值 `1355`（`OpenAiClient.cs`，遵循 §2 不对未改动大文件做机械切分），严禁以机械切分或放宽扫描规则凑数。
- **ZBA Fail-Closed 与隐私红线**：未配 `BOTAGENT_ZBA_TOKEN`（或 `ReadToken`）时除 `/zba/v1/health` 与 `/zba/v1/plugins/{id}/ui/...` 票据资产外全返回 `503`；ZBA 与 `BotAgent.TestKit` 严格使用合成占位符（`10001`、`10002`、`群友A`、`example.com`），绝不泄露群聊正文、密钥或实盘标识。
- **运维底线（Q9）**：保留 `BOTAGENT_*` 规范名与 `QQCHAT_*` 环境变量 N1 兼容以及 `qqchat.db` 一次性启动迁移，确保既有 `.env` 与数据库零手工干预升级。

---

## 5. 明确不做的事项

- 不在 Batch 6A 修改 `src/*`、`contracts/*`、`packages/*` 或放宽任何探针阈值。
- 不为凑 `<= 1000` 行对 `AppDatabase.cs`、`ConfigurationStore.cs` 或 `SettingsStore.cs` 做无实质解耦价值的 `partial class` 机械切分。
- 不向外部/社区插件开放任意 HTTP 路由注册或原始 SQLite 建表权限（坚守 Q10）。
- 未经工作区所有者明确放行发版前，不主动创建 `dev → main` PR，不在未授权时操作 `bot-host` 生产环境。
