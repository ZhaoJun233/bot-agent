# ADR-0007：写工具审批闭环、社区插件能力开关与 Stage 2 ABI 兼容策略

- 状态：Stage 2（Step 2.2）实施基线；遵循 [ADR-0005](0005-memory-tool-coexistence-taint-tiers.md)、[ADR-0006](0006-optional-cross-platform-identity-linking.md) 与仓库 [SECURITY.md](../../SECURITY.md) 全部隐私红线。
- 关联：`ChatCapabilities`、`ToolSwitches`、`ToolVisibility`、`PromptBuilder`、`ReplyPipeline.Generation`、`ApprovalUseCase`、`McpToolUseCase`、`PluginManager.Tools`。

---

## 1. 背景与问题

在 Stage 2 插件与能力收口前，聊天路径存在四类边界缺口：
1. `knowledge`（`kb.save` / `kb.forget`）未纳入 `ChatCapabilities.realApprovableIds`，`PromptBuilder.BuildActionContract` 缺少结构化 `args` 示例；若模型同时输出伪造确认 `reply`（或侧媒体）与写工具调用，可能绕过审批把“已完成”文本发进群聊，且低适合度阈值会误杀显式工具/审批意图；审批建单前也缺乏对插件/MCP 参数的预校验冻结。
2. 社区/外部插件声明自定义 `FeatureKey` 时被静态 `ToolSwitches` / `ToolVisibility` 误杀，且 `ScenarioPresets.Research` 仅保留 `ToolOrigin.Mcp` 只读工具而丢弃已启用的只读插件工具（如 `doc.read`、`chat.digest`、`kb.search`、`kb.list`），`SameScopeProfile` 下 `ApplyMemoryTaintCaps` 也未与 `music.share` 对齐保留 `enableMusic`。
3. 若直接在 Stage 2 扩充 `ToolCategory`（如新增 `KnowledgeWrite`）将破坏 `SharedContracts` / `BotAgent.PluginApi` ABI 稳定性与既定发布基线。

## 2. 决策摘要与不变量

1. **写工具审批闭环（Fail-Closed）**：
   - `ChatCapabilities.FromSwitches` 将 `ToolFeature.Knowledge` 与自定义非保留插件写工具并入 `realApprovableIds`，统一进入 `ApprovalRequiredTools` 与 `ApprovableTools`（仅在 `approvalsEnabled` 时生效）。
   - `PromptBuilder.BuildActionContract` 仅在 `toolEnabled == true` 时补充 `{"action":"tool","toolRequest":"工具名","args":{"参数":"值"}}` 契约；`toolEnabled == false` 时提示词保持逐字节不变，`IsToolIdentifier` 允许大写 `A..Z`。
   - `ReplyPipeline.Generation` 保留 `ShouldSuppressLowSuitability(string?, int)` 签名并新增重载，使显式工具/审批意图（`Call` / `Search` / `Read` / `Action is Tool or Ask`）不被低适合度阈值误杀；当意图命中写/审批工具或 `Action == ReplyAction.Tool` 时，强制清空 `reply` 与表情/语音/戳等侧媒体，仅在权限/审批门控全放行时路由至 `OpenApprovalForTool` / `OpenApprovalForRealToolAsync`，否则记录 `TurnNodeKind.Gate` `"denied"`（`approval_disabled` / `write_tool_denied`）并安全静默。
   - `ApprovalUseCase.OpenApprovalForRealToolAsync` 在写入 `PendingToolInvocationStore` 或公告审批单前，经 `TryFreezeAndValidateRealToolArgs` 对插件/内建工具执行 `ToolArguments.Validate`、对 MCP 工具经 `McpToolUseCase.TryGetToolInputSchemaJson` + `McpSchemaValidator.TryValidate` 校验参数；非法参数即刻拒绝开单并记录安全原因码。
2. **社区插件自定义 `FeatureKey` 与 `Research` 预设保留**：
   - `ToolSwitches` 与 `ToolVisibility` 对 `spec.Origin == ToolOrigin.Plugin` 且非空、非保留的自定义 `FeatureKey` 按已启用插件放行；空键、错大小写保留键、未登记内建键、禁用插件、`ConversationToolTier`（`ChatOnly` / `ReadOnlyTools`）以及 `MemoryUseScope`（`AllowsByMemoryTaint` / `AllowsByToolTier`）继续严格 Fail-Closed。
   - `ScenarioPresets.Research` 保留通过 `SwitchAllows` 的只读 `ToolOrigin.Plugin` 工具；`ApplyMemoryTaintCaps` 在 `MemorySensitivityTier.SameScopeProfile` 下保留 `enableMusic`（与 `ToolVisibility` 中 `music.share` 一致）。
3. **显式 Stage 2 ABI 兼容决策**：
   - **保持 `ToolCategory` 7 值枚举与全部 19 个 `SharedContracts` / `BotAgent.PluginApi` ABI SHA-256 零变动**。
   - `knowledge`、`scheduler`、`personal-todo` 写工具继续使用 `ReadOnly: false` 与现有 `ToolCategory`，由宿主 `ChatCapabilities`（`realApprovableIds` 含 `ToolFeature.Knowledge`）与 `ApprovalRequiredTools` 严格门控审批。
   - 将新增 `ToolCategory.KnowledgeWrite` 等契约破坏性演进明确推迟至 **Stage 6 `Plugin.Contracts 2.0`**。

## 3. 不可破坏的语义（及守护它的探针/场景）

- `ReplyPromptProbe` 全部 4 个 `pacedGolden` 哈希在 `EnableToolRequest == false` 时逐字节不变，且全特性提示词长度 `<= 4800` 字符。
- `BotAgent.SafetyProbe`、`BotAgent.EngineProbe`、`BotAgent.PluginMarketProbe`、`BotAgent.ReviewRemediationProbe` 与 `IntegrationHarness`（S8 / S9 / S43 / S163）中关于审批开关默认关、Guest/ChatOnly 降级、记忆污点隔离与真实工具冻结审批的不变量全部保持。
- `PluginManager.Tools` 在参数校验失败时保留经字符白名单与长度截断清洗后的 `verdict.Detail`，不泄露原始参数值或凭据。

## 4. 明确不做的事项

- 不在 Stage 2 修改 `contracts/*.csproj`、`ToolCategory` 枚举成员或任何 `SharedContracts` / `BotAgent.PluginApi` ABI 签名。
- 不允许未通过人工审批确认的非只读工具在聊天路径直接执行，也不允许模型通过 `reply`/侧媒体绕过审批门控发送伪造执行回执。
