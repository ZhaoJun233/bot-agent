# ADR-0009：平台主干反转、`PlatformEvent` 树、出站拦截链与结构化 `MessageSegment`

- 状态：Stage 5（`v2.0.0-alpha`）架构演进设计基线；遵循 [ADR-0001](0001-composition-root-assembly-split.md)、[ADR-0008](0008-incremental-persistence-io-isolation-and-turn-context.md)、[Baseline.cs](../../tests/BotAgent.ArchitectureProbe/Baseline.cs) 与 [SECURITY.md](../../SECURITY.md) 全部隐私与架构红线。
- 关联：`IPlatformAdapter`、`IPlatformMessenger`、`IPlatformRegistry`、`IPlatformEventBus`、`IPlatformDriverContribution`、`IPlatformDriverBinding`、`PlatformEvent`、`MessageSegment`、`BotAgentHost`、`ChannelRouter`、`ReplyPipeline`、`ReplyDelivery`、`CompositionRoot.Channels`、`WebUiServer`、`PanelRoutes`。

---

## 1. 背景与问题

在 Stage 1–4 严格锁定 19 个 `SharedContracts` ABI SHA-256 完成生产稳定性与结构收敛后，核心消息主干仍保留以下 v1.x 历史耦合：

1. **`IQqChatSource` 泄漏至全引擎与宿主主链**：`BotAgentHost`、`ReplyPipeline`、`ReplyInboundGates`、`ReplyDelivery`、`ChannelRouter` 及十余个用例仍依赖 QQ 私域整形 `(isGroup, long targetId)` 与 `IQqChatSource`，`BotAgentHost.RefreshSelfIdAsync` 与 `BotScheduler` 甚至对 `_source` 做 `as OneBotGateway` 强转；`/readyz` 也仅检查私域 `_gateway.IsConnected`，未覆盖飞书/QQ 官方等已启用平台驱动。
2. **被动通知与撤回事件伪造 `QqChatMessage`**：群文件上传通过 `QqChatMessage.IsPassiveNotice = true` 混入聊天入站模型；撤回事件 `OnMessageRecalled` 在 `ReplyPipeline` 构造假 `new QqChatMessage(0, ...)` 反查会话。
3. **平台包空壳与装配硬编码**：4 个 `packages/platform-*` 包仅携带 `PlatformDriverDescriptor` 元数据与 `AllowsTarget`，真实网关构造分支与 `OneBotGateway`/`OfficialBotGateway`/`FeishuBotGateway`/`LocalChannelSource` 具体字段散落在 `CompositionRoot.Channels`、`AppGraph`、`WebUiServer` 与各辅助阶段。
4. **出站风控、DLP、记账与观测分散重复**：`ProtocolRiskBackoff`、`ReplyAuditRules.Judge`、`OwnMessageLedger` 与 `TurnTraceStore` 散落在 `PlainSender`、`ReplyDelivery`、`OneBotActions` 等多处调用点，缺少统一拦截管道。
5. **文本内嵌标记与历史整数别名债（Stage 5B 落地）**：引用标注 `[回复 …]` 与旁白 `〔旁白：…〕` 在入站即拼入 `ChatMessage.Text` 污染原文；飞书/QQ 官方通过 `source_key` 整数别名区段与映射文件维持兼容，需通过平滑增量演进过渡到原生 `ConversationId` 与结构化 `MessageSegment`。

---

## 2. 决策摘要与不变量

### 2.1 Stage 5A：平台主干反转、`PlatformEvent` 树、多实例驱动与出站装饰器链

1. **强类型不可变 `PlatformEvent` 层次**（位于 `src/BotAgent.Core/Domain/Messaging/`，遵守 `Domain <= 300` 行）：
   - `PlatformEvent`（抽象基类，含 `PlatformContext Origin`、`DateTimeOffset Timestamp`、`PlatformEventKind Kind`、`CancellationToken SourceLifetime`）及其封闭不可变子类：
     - `MessageReceivedEvent(Origin, Timestamp, InboundMessage Message, bool IsReliableIdentity)`
     - `NoticeEvent`：`PokeNoticeEvent`、`MessageRecalledNoticeEvent`、`FileUploadedNoticeEvent`、`MemberChangedNoticeEvent`
     - `InteractionEvent`（交互按钮/卡片回调）
     - `ConnectionStateEvent`（连接通断与错误码）
   - `IPlatformAdapter` 增加 `event Action<PlatformEvent>? EventReceived;`；新增 `IPlatformEventBus` 汇集多平台事件并提供 `IPlatformRegistry` 与 `ResolveMessenger(ConversationId)`。
   - **严禁再以假 `QqChatMessage` 表达被动通知或撤回**：删除 `QqChatMessage.IsPassiveNotice`；群文件上传发出 `FileUploadedNoticeEvent`，撤回发出 `MessageRecalledNoticeEvent`，`ReplyPipeline.HandlePlatformEvent` 直接按原生 `ConversationId` 路由处理。
2. **多平台与同平台多实例驱动工厂（锁定 Q6）**：
   - `contracts/platforms/PlatformDriverContracts.cs` 保持 `BotAgent.Platforms.Contracts` v1.0.0 兼容性并通过默认接口成员升级 `IPlatformDriverContribution`（`SupportsMultiInstance`、`ResolveInstances`、`CreateDriver`）与 `PlatformDriverInstanceSpec` / `IPlatformDriverHandle`。
   - `BotAgent.Core/Domain/Ports/PlatformDriverPorts.cs` 定义平台能力端口：`IPlatformSelfIdentityProvider`、`IPlatformDiagnosticsProvider`、`IPlatformDriverConfigurationState`、`IPlatformWebhookHandler`、`ILocalPlatformIngress`、`IPlatformMediaResolver`、`IPlatformProfileSubjectResolver`、`IPlatformDriverBinding`、`IPlatformDriverConfigSource`、`IPlatformRuntimeFactory`。
   - 4 个 `packages/platform-*`（`system.platform-qq-private`、`system.platform-qq-official`、`system.platform-feishu`、`system.platform-local`）升级为真实驱动插件；`CompositionRoot.Channels` 通过 `PlatformDriverHostBuilder` 统一收集并装配驱动实例，彻底移除 `AppGraph` / `CompositionRoot.Assembly` / `WebUiServer` 的具体网关字段与 4 平台硬编码构造分支，停机统一由 `PlatformDriverOperations.StopAllAsync` 排空。
   - `BotAgentHost`、`BotScheduler` 与 `PanelRoutes` (`/readyz`) 全部脱离 `as OneBotGateway`：身份探测走 `IPlatformSelfIdentityProvider`，`/readyz` 聚合全部 `Enabled == true` 的平台驱动快照并保留向后兼容字段 `"ready"` / `"onebot"` 与详细 `"platforms"` 状态。
3. **统一 `IPlatformMessenger` 出站拦截装饰器链**：
   - 固定包裹顺序：`RiskBackoffMessengerDecorator → AuditAndMaskMessengerDecorator → OwnMessageLedgerMessengerDecorator → TraceMetricsMessengerDecorator → inner`。
   - 严格不变量：风控激活时 Fail-Closed 返回 `risk_backoff`（不触达 inner/记账）；DLP 拦截写脱敏审计并返回 `dlp_blocked`（不写 `OwnMessageLedger`）；仅下游 `Ok == true` 且非空 `NativeMessageId` 才写入 `OwnMessageLedger`；观测异常隔离不吞主结果。

### 2.2 Stage 5B 契约预览：结构化 `MessageSegment` 与平滑增量落库（锁定 Q7）

- 引用/旁白投影下推至 `PromptBuilder` / `TurnContext` 渲染层，不再污染 `ChatMessage.Segments`；`messages` 表保留原 `text` 列并新增可空 `segments_json`（旧行自动回退），历史整数别名保留只读兼容与迁移 CLI。
- **实现边界实况说明（Stage 5A–6C 诚实口径）**：`BotAgentHost`、`FileUploadedNoticeEvent`/`MessageRecalledNoticeEvent`/`PokeNoticeEvent`、`PlatformDriverHostBuilder`（4 个真实驱动插件）、聚合 `/readyz`、`BotAgentHost.SendAsBotAsync` 及 SPI 2.0 `PluginCommandBridge`/`PluginEventDispatcher` 出站回包已全面运行于 `IPlatformMessenger` 与 4 层 `PlatformMessengerPipeline` 装饰器链之上；既有核心管线 `PlainSender`、`ReplyDelivery`、`ReplyInboundGates` 仍保留经 `IPlatformSourceRouter` 的 `IQqChatSource` 兼容封装与自身内联防线（未旁路安全闸门），其彻底迁出兼容接口收口排期至 `v2.1`。

---

## 3. 不可破坏的语义（及守护探针/场景）

- **单向无环工程依赖与域体积**：`BotAgent.Core` 全仓零 SQL / 文件 IO / 系统时钟；`Domain/**` 单文件 `<= 300` 行，单类型字段 `<= 10`、方法 `<= 25`；`BotAgentHost` 不突破 `<= 241` 行 / `<= 10` 字段 / `<= 10` 方法 / 最长方法 `<= 30` 行；全 src 最长方法 `<= 193` 行、`MaxFileLines <= 1591`、`ConcreteIoNews == 0`、`PanelAgentCalls == 0`（由 `BotAgent.ArchitectureProbe` 守卫）。
- **包合约兼容**：4 个 `packages/platform-*` 仅依赖 `BotAgent.Core`（或 `PluginSdkPath` 下的 `BotAgent.Core` + `Plugin.Contracts` + `Platforms.Contracts`），且不破坏 `PluginSharedContractRegistry` 与 `BotAgent.PluginPackageProbe`。
- **合成行为等价与 Fail-Closed**：既有 `IntegrationHarness`、`PipelineEval`、`SafetyProbe`、`OfficialChannelProbe`、`FeishuChannelProbe` 行为保持通过；新增 `Stage5APlatformTrunkTests` 覆盖 `PlatformEvent` 无假消息分派、多实例工厂 Fail-Closed、4 层出站装饰器顺序与短路、多平台聚合 `/readyz` 与去 `OneBotGateway` 身份探测。

---

## 4. 明确不做的事项

- 不引入全局服务定位器（保持显式 `CompositionRoot` 装配，拒绝 NoneBot2 `get_bot()`/`get_driver()` 反模式）。
- 不在本 Stage 5A 提交升级 SQLite schema 或引入 `messages.segments_json`（由 Stage 5B 承载），也不切换 Kestrel（由 Stage 5C 承载，见 [ADR-0010](0010-unified-inbound-transport-driver.md)）。
- 不拆碎拟人化群聊主链（自由对话仍由 `ReplyPacingCoordinator` + `AgentTurnLoop` 统一编排）。
- 不提前删除 `/api/*` 旧路由与 `PanelLegacy*.cs`（按 Q9 留待 Stage 6 完成 Harness 迁移后退役）。
