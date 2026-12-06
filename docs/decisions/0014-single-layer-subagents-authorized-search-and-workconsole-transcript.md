# ADR-0014：1 层持久异步子代理、受权历史检索与 WorkConsole 统一会话

- 状态：已落地（Phase C `v2.2` 后端持久化/1 层子代理/控制面及前端 Vue 3 WorkConsole Transcript / 队列控件 / Subagent 抽屉 / E2E 全部交付）；承接 [ADR-0013](0013-execution-target-env-snapshot-native-tools-and-tool-approval.md)，并遵循 [ADR-0003](0003-agent-task-persistence.md)、[Baseline.cs](../../tests/BotAgent.ArchitectureProbe/Baseline.cs) 与 [SECURITY.md](../../SECURITY.md) 全部红线。
- 关联：`BotAgent.Core/Domain/Agent/SubagentLink.cs`、`BotAgent.Core/Domain/Ports/ISubagentRepository.cs`、`BotAgent.Storage/Schema/host.agent.17-18.up.sql`、`BotAgent.Storage/AgentSubagentStore.cs`、`BotAgent.Engine/Agent/SubagentOrchestrator.cs`、`BotAgent.Engine/Agent/SubagentAndSearchTools.cs`、`WorkspaceService.cs`、`ZbaAgentContracts.cs`、`ZbaRoutes.cs`、`ZbaEndpoint.AgentSessions.cs`、`ZbaHostBackend.AgentSessions.cs`。

---

## 1. 背景与问题

在 Phase B（`v17`）完成 `IExecutionTarget` 与工具级审批挂起恢复后，多任务协作与个人工作台仍存在三项结构缺口：

1. **长任务缺少受控并发委派**：复杂排查在单个执行循环内串行耗时过长；但放任多层嵌套或继承 IM 外发权将引发递归膨胀与越权群发风险（Q7）。
2. **工作台双轨与缺少可控队列接口**：[WorkspaceService.cs](../../src/BotAgent.Headless/Services/Workspace/WorkspaceService.cs) 的 `chat` / `task` 仍停留在轻量双轨账本，尚未通过 ZBA 暴露持久 `AgentSession` 的 Rollout 分页、队列 `Steer`/`FollowUp`/编辑/重排、Compaction/Fork、受权检索与子代理管理接口。
3. **跨作用域隐私边界风险**：支持历史检索与子代理继承父上下文时，必须确保 `workspace:owner` 与群聊 `chat_agent` 作用域绝不打通。

---

## 2. 决策摘要与不变量

### 2.1 严格 1 层异步子代理与双层禁嵌套守卫（Q7）

1. **领域与端口**：`SubagentLink`（`SubagentState`: `Idle/Running/WaitingApproval/Completed/Failed/Stopped/Archived`）、`SubagentPolicy` 与 `ISubagentRepository`。
2. **Schema v18（[host.agent.17-18.up.sql](../../src/BotAgent.Storage/Schema/host.agent.17-18.up.sql)）**：新增 `agent_subagents` 表与数据库触发器 `trg_agent_subagents_no_nesting`（父会话若已存在于 `agent_subagents.child_session_id` 则 `RAISE(ABORT, 'subagent_nesting_forbidden')`）。
3. **准入与工具收敛**：
   - 仅 `IsOwner == true` 的根会话（`workspace:owner` 或 `BotOwner`）可调用 `spawn_agent` / `agent_control`；全局活跃上限 `<= 6`、单根上限 `<= 2`。
   - 子代理默认仅获只读工具子集（`read` / `search_sessions` 与父权限取交集）；显式授写工具时走父级 `ToolApprovalCoordinator` 工具级挂起/恢复审批；永久剔除 `send_message`、`spawn_agent`、`agent_control` 及一切 IM 外发工具。
   - 模型覆盖须存在于已启用的 `ModelProviderRegistry` 白名单内，否则 Fail-Closed 返回 `model_profile_not_allowed`。
   - 进度通过 `InjectContextAsync` 被动写入父队列不打断运行；仅 Run 自然结束/失败/停止时经 `FollowUpAsync` + 幂等键 `subterm:<childId>:<runId>` 唤醒父会话。
   - 启动单事务对账（`AgentSessionRepository.ReconcileRestartStates`）同步调用 `AgentSubagentStore.ReconcileOnConnection`：`waiting_approval -> stopped`、`running -> failed`，绝不自动重做（[ADR-0003](0003-agent-task-persistence.md)）。

### 2.2 受权 Rollout 检索、分页与 WorkConsole 统一化

1. **作用域硬隔离**：`GET/POST /zba/v1/agent/sessions*`、`SearchAgentSessionsAsync` 与内置 `search_sessions` 工具强制限制 `workspace:owner`；访问或检索 `chat_agent` 立即拒绝（HTTP `403 scope_not_allowed` / `rollout_search_scope_forbidden`），分页/检索 `limit > 200` 返回 `400 invalid_limit`。
2. **`WorkspaceService` 统一接入**：保留既有 `/zba/v1/workspace/*` 向后兼容合同的同时，按需一次性迁移既有 `IWorkspaceConversationStore` 历史并双写至 `workspace:owner` 持久 `AgentSession`。
3. **无正文 ZBA 事件**：`AgentSessionCoordinator` 与 `SubagentOrchestrator` 发布 `agent.session.updated`、`agent.run.started`、`agent.run.finished`、`agent.queue.changed`、`agent.subagent.updated`，严格只带 ID/状态/理由码形状（零消息正文与秘密）。

---

## 3. 不可破坏的语义与守护探针

- **安全与权限探针**：[PhaseCSafetyTests.cs](../../tests/BotAgent.SafetyProbe/PhaseCSafetyTests.cs) 守护禁用二次派生、禁止跨越 `workspace:owner` 检索/读取 `chat_agent`、永久剥离 IM `send_message` 与子代理写/派生权、非白名单 Model Profile Fail-Closed 与并发配额封顶。
- **引擎与存储探针**：[PhaseCSubagentTests.cs](../../tests/BotAgent.EngineProbe/PhaseCSubagentTests.cs) 与 [PhaseCSubagentStorageTests.cs](../../tests/BotAgent.ReviewRemediationProbe/PhaseCSubagentStorageTests.cs) 守护进度被动注入、终态幂等唤醒、工具审批挂起联动与 `v18` 触发器及重启对账。
- **控制面与集成**：[PhaseCAgentSessionChecks.cs](../../tests/BotAgent.ZbaProbe/PhaseCAgentSessionChecks.cs) 与 [IntegrationHarness S173–S175](../../tests/BotAgent.IntegrationHarness/PhaseCSubagentConsoleScenario.cs) 覆盖全部 19 条 `/zba/v1/agent/sessions*` 路由 OpenAPI 一致性、幂等、排队/Steer/Compact/Fork/Subagent 端到端生命周期与 `WorkspaceService` 历史统一。

---

## 4. 明确不做的事项

- Phase C 不引入外部事件唤醒端点 `WakeEndpoint` 与定时任务来源/投递目标解耦（留待 Phase D）。
- 绝不向浏览器持久化存储 ZBA Bearer 令牌，绝不在 SSE/日志中泄漏对话正文与私钥。
