# 核心领域术语表（Glossary）

本词汇表定义 Bot Agent 全仓在架构决策（ADR 0001–0016）、控制面协议与插件 SPI 中使用的规范术语与安全不变量。

---

## 1. 平台入站与会话治理

| 规范术语 | 定义 | 边界与易混淆概念 |
| :--- | :--- | :--- |
| **`SourceKey` / 会话键** | 标识平台、实例与目标会话的复合键（如 `group:10001`、`official:...`、`local:1`、`workspace:owner`） | 展示层可脱敏，存储与关联键必须保持原样；绝不跨平台混读消息正文 |
| **`PlatformEvent` 与 `MessageSegment`** | Stage 5 统一平台主干确立的不可变入站事件树与结构化消息段（文本/图片/语音/引用等，`segments_json`） | 取代早期的伪造文本拼接与隐式 `IChatChannelSource` 扩展依赖（[ADR-0009](decisions/0009-platform-trunk-inversion-and-message-segments.md)） |
| **`OwnMessage` / `own_messages_scoped`** | 按 `(conversation_key, native_message_id)` 隔离存储的机器人自发消息台账 | 用于精确引用与防自触发；历史裸数字 `own_messages` 行不可反推作用域 |
| **`ConversationProfile`** | 单会话可覆盖的对话与工具分层设置；只许收紧全局与平台策略 | 解析顺序为 `全局开关 ∩ 平台策略 ∩ 会话 Profile`，永不跨界放宽权限 |
| **`workspace:owner`** | 本人 Web 工作台专属保留会话键（仅落盘 `meta['workspace:owner:messages:v1']`） | 严禁读写任何外部群聊/私聊，且排除出普通平台会话枚举 |
| **`CanonicalPersonId`（可选身份关联）** | 经两端可信私聊 120s 内存 HMAC 挑战绑定后的本人跨平台统一标识（[ADR-0006](decisions/0006-optional-cross-platform-identity-linking.md)） | 默认关闭；绝不按昵称/ID 猜测合并，且不共享群聊天、RBAC 或管理员权 |

---

## 2. 回复节奏与统一记忆（ADR-0004 / ADR-0005）

| 规范术语 | 定义 | 边界与易混淆概念 |
| :--- | :--- | :--- |
| **回复节奏调度（Reply Pacing）** | 统一治理群聊插话概率、完成冷却、续话静默等待与 `SuitabilityThreshold` 的单一调度器 | 已废弃早期欲望值与多态参与状态机；静默判定在提交发送前短路 |
| **敏感度 × 工具流出面矩阵** | 按 `MemorySensitivityTier`（`None`/`SameScopeProfile`/`StylePreference`/`PersonalFact`/`LegacyProfile`）× `ToolEgressClass`（0–4）执行二维 Fail-Closed 裁决 | 同源本会话画像按 L1 只读放行，L2 严禁外网检索流出，L3 全拒（[ADR-0005](decisions/0005-memory-tool-coexistence-taint-tiers.md)） |
| **事实主体（Subject）** | 事实描述的本人，首版事实来自其明确表达，共享须由其确认 | 管理员、模型、转述者不能代本人扩大披露 |
| **来源范围（Source scope）** | 最初提出“记住”请求的会话；本地使用仍须本人私聊明确确认 | 私聊确认不转移来源；与机器人账号/来源范围不是同一层概念 |
| **目标会话（Target conversation）** | 本人准确指定的共享目的地 | 群名、成员快照、未来新群不能代替会话身份 |
| **候选事实（Candidate fact）** | 从本人明确请求中提炼、等待本人确认的内容 | 不是已获授权的共享事实 |
| **事实版本（Fact version）** | 一次确定的事实内容，修改后形成新版本（同步退役旧版本与授权） | 旧版本共享授权不自动覆盖新内容 |
| **共享授权（Sharing grant）** | 本人确认一个事实版本可在指定目标会话使用 | 不等于工具执行权、发送权或管理员权限 |
| **停用（Disable）** | 停止统一记忆的采集、提炼与受控读取注入，保留已有记忆 | 不是撤销共享或删除事实，也不暗中改变旧画像开关 |
| **撤销共享（Revoke sharing）** | 阻止指定目标继续读取和使用，涵盖缓存及待发送回复 | 来源事实可保留；不保证收回已发送内容 |
| **遗忘（Forget）** | 删除指定事实及派生检索数据，同步阻止旧画像同事实注入（[ADR-0004](decisions/0004-unified-memory-authorization.md)） | 保留最小抑制标记防止旧材料再提取；不删除原始聊天记录 |

> 用语纪律：不要把“统一记忆”写成“所有上下文打通”，不要把“模型提炼候选”写成“模型替本人授权”，不要用“清空/关闭记忆”笼统代指停用、撤销与遗忘。

---

## 3. 控制面、任务运行时与安全边界

| 规范术语 | 定义 | 边界与易混淆概念 |
| :--- | :--- | :--- |
| **ZBA v1（`/zba/v1/*`）** | 唯一的宿主控制面 HTTP 契约（125 条路由，运行时真源为 `GET /zba/v1/openapi.json`） | 旧 `/api/*` 控制面已于 Stage 6B 彻底退役（仅保留 `/api/webhooks/feishu` 外部回调与 Phase E 执行节点端点） |
| **CAS + `IdempotencyKey`** | 写操作使用的乐观锁期望版本与幂等操作键组合 | 网络超时或返回模糊状态时进入未知态并锁定草稿，必须用原键对账（`/operations/find` 等），禁止换键盲重发 |
| **Fail-Closed（默认失败关闭）** | 未知状态、缺失令牌、权限不足或签名失败时默认拒绝执行 | 例如未配 ZBA 令牌时管理端点返回 `503`、未知 `FeatureKey` / 冲突归属拒绝加载 |
| **`AgentTaskRuntime`** | 统一管理后台与面板 Agent 任务的 9 状态机与 `agent_tasks` 台账（[ADR-0002](decisions/0002-agent-task-runtime.md)、[ADR-0003](decisions/0003-agent-task-persistence.md)） | 台账仅存形状与计数，绝不存提示词与回答正文；重启后在途任务收口为 `Unknown`，**严禁自动重放** |

---

## 4. 插件 SPI 2.0 与测试工具包（ADR-0011）

| 规范术语 | 定义 | 边界与易混淆概念 |
| :--- | :--- | :--- |
| **`system.*` 内置包（9 个）** | 随 `BotAgent.Headless` 内置分发的 4 个平台驱动与 5 个核心系统能力包 | 绑定宿主编译期 SHA-256 摘要；外部包不得使用 `system.*` 前缀或 `host-distribution://` 来源 |
| **`preset.feature.*` 官方市场插件（13 个）** | 迁出宿主并在 `ZhaoJun233/bot-agent-plugins` 独立发行的对话功能插件（SPI `2.0.0`） | 全新实例默认 0 预装且启动零自动下载；按需安装并受 `OfficialPresetPolicy` 收口 |
| **SPI `2.0.0`（7 契约工程）** | Stage 6C 收敛后的 7 个 `contracts/*` 契约程序集（`Plugin`、`Quota`、`Media`、`Profiles`、`Agent`、`Conversation`、`Platforms`） | 插件支持 `ITurnContextContributor`、`ITurnDeliveryContributor`、命令桥与事件分发，同时兼容历史 `1.x` 插件加载桥接 |
| **`BotAgent.TestKit`** | 随宿主 Release `plugin-sdk.tar.gz` 分发的离线插件测试工具包（`TestKitHarness`、`FakeClock`、`FakePlatformEventBus` 等） | 供官方与社区插件在脱离宿主与 SQLite 环境下执行确定性单测 |

---

## 5. 持久 Agent Session 内核、子代理与远端执行节点（ADR-0012–0016）

| 规范术语 | 定义 | 边界与易混淆概念 |
| :--- | :--- | :--- |
| **`AgentSession` / `Rollout` / `InputQueue`** | 按作用域硬隔离的 SQLite v16 持久 Agent 会话内核、逻辑轨迹条目与 5 类输入驱动队列（`prompt`/`steer`/`followup`/`context` 等） | 非破坏性 Compact/Fork；模型尝试指标与 Rollout 严格分表（[ADR-0012](decisions/0012-persistent-agent-session-kernel-and-input-queue.md)） |
| **`IExecutionTarget` / `EnvironmentSnapshot` / `ToolSuspension`** | 统一本地与远端执行的抽象目标端口、按变更追加的确定性环境快照，以及 SQLite v17 工具级挂起/恢复审批绑定 | 零落盘 HMAC 密钥；重启将 `waiting` 挂起收口为 `lost_on_restart`（[ADR-0013](decisions/0013-execution-target-env-snapshot-native-tools-and-tool-approval.md)） |
| **1 层异步子代理（`agent_subagents`）** | 仅允许由 `workspace:owner` 根会话派生的严格 1 层持久异步子代理，默认只读并暴露于 WorkConsole Transcript UI | 数据库触发器禁止嵌套套娃；永久剥离 IM `send_message`，且禁止子代理再次分叉（[ADR-0014](decisions/0014-single-layer-subagents-authorized-search-and-workconsole-transcript.md)） |
| **`WakeEndpoint`（`agent_wake_endpoints`）** | 外部事件受控唤醒端点，搭配定时任务来源/执行/投递三元解耦（Schema v19） | 默认关闭，独立高熵 Bearer/HMAC 鉴权并严禁混用 ZBA 令牌；禁止绑定子代理（[ADR-0015](decisions/0015-scheduler-decoupling-and-controlled-wake-endpoints.md)） |
| **`ExecutionNode`（`.NET 10 NativeAOT`）** | 独立单文件零反射 NativeAOT 远端工作进程，经出站 WS + Server Pin + 一次性配对口令接入宿主 | 默认关闭；每命令 32 字节临时内存 Bearer Token 即时吊销，并强制 `WorkRoot` 符号链接防逃逸 containment（[ADR-0016](decisions/0016-remote-nativeaot-execution-node.md)） |
