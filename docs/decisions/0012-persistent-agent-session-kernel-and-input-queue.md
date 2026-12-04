# ADR-0012：持久 Agent Session 内核、输入队列与 SQLite Schema v16 增量演化

- 状态：Phase A（`v2.1-alpha`）已落地；遵循 [ADR-0003](0003-agent-task-persistence.md)、[ADR-0008](0008-incremental-persistence-io-isolation-and-turn-context.md)、[Baseline.cs](../../tests/BotAgent.ArchitectureProbe/Baseline.cs) 与 [SECURITY.md](../../SECURITY.md) 全部隐私与架构红线。
- 关联：`BotAgent.Core/Domain/Agent/*`、`BotAgent.Core/Domain/Ports/IAgentSessionRepository.cs`、`BotAgent.Engine/Agent/*`、`BotAgent.Storage/*`、`host.agent.15-16.up.sql`、`CompositionRoot.Tools.cs`。

---

## 1. 背景与问题

在 `v2.0.x` 基线上，Agent 子系统仍存在三项结构性债：

1. **已退役 `pi`/`Device` 字段残留与超大服务类**：`AgentSession` 保留了无调用方的 `Device`/`PiSessionId`/`PiOwned` 字段；`AgentCommandService` 膨胀为 4 个 `partial` 文件共 1969 行，`ServerAgentRunner` 达 984 行，职责混杂且难以增量演进。
2. **整文件 JSON 序列化与截断丢历史**：`AgentSessionStore` 每次对话/执行全量序列化重写 `agent-sessions.json`，超过 40 轮或 40,000 字符即从头部硬删；没有 `Rollout` 与 `ModelAttempt` 分离、没有运行中输入队列（`Steer`/`FollowUp`/`Context`）、没有无损摘要 `Compact` 与独立副本 `Fork`。
3. **缺少共享引擎协调与跨作用域列级硬隔离**：缺少单会话单活跃 Run 互斥及 `workspace:owner` 与 `chat_agent` 的强类型作用域守卫。

---

## 2. 决策摘要与不变量

### 2.1 结构瘦身与纯重构（Step A.1）

1. 清理 `AgentSession` / `SessionRun` / `IAgentSessionStore` / `AgentTask` / `PanelDto` 中的已退役 `pi`/`Device` 死代码；保留 `AgentSession.Backend`、`host` 归档只读加载与 `host_backend_removed` 拒绝语义，确保向后兼容与既有关联测试全绿。
2. 消除 `AgentCommandService` 的 3 个 `partial` 分片文件，拆分为 `AgentCommandAccessPolicy`、`AgentSessionCommandHandler`、`AgentRuntimeApprovalHandler`、`AgentChatTaskCoordinator` 与统一门面 `AgentCommandService`；将 `ServerAgentRunner` 拆出 `ServerAgentProtocol` 与 `ServerAgentToolDispatcher`（直接文件 IO 原语经委托留在 `ServerAgentRunner.cs`，等待 Phase B `IExecutionTarget` 统一迁出 `Adapters/Execution/`）。

### 2.2 Schema v16 与持久会话内核（Step A.2）

1. **增量表迁移（[host.agent.15-16.up.sql](../../src/BotAgent.Storage/Schema/host.agent.15-16.up.sql)）**：新增 4 张持久表：`agent_sessions`（含部分唯一索引 `ux_agent_sessions_current_chat`）、`agent_rollout_entries`（追加写逻辑历史与 `compaction_epoch` 分代）、`agent_input_queue`（含幂等索引 `ux_agent_input_idempotency`）、`agent_model_attempts`（与 Rollout 严格分表）。`PRAGMA user_version` 推进至 `16`，保持 `agent_tasks` 的 14 列形状台账一字节不动。
2. **一次性只读兼容导入（`LegacyAgentSessionImporter`）**：首次升级至 `v16` 时单事务扫描 `<dataDir>/agent-sessions.json`，仅导入 `Backend == "server"` 会话与历史/流水至 SQLite，跳过已退役 `host` 记录，写入 `meta['agent_sessions_json_imported_v16']` 并将原文件重命名为 `agent-sessions.json.migrated` 留档（绝不直接删除）。
3. **引擎协调器与驱动原语（`AgentSessionCoordinator`）**：实现单 Session 单活跃 Run CAS 互斥（全局活跃并发硬顶 `6`）、`ScopeKind` 硬隔离（`AgentScopeGuard` 严禁 `workspace:owner` 跨权读写/检索 `chat_agent`）、5 类输入原语（`Prompt` / `Steer` / `FollowUp` / `Continue` / `InjectContext`）、保留全部原始 Rollout 的 `Compact` 与独立副本 `Fork`。
4. **Q8 分级留存配额**：`RolloutTruncationPolicy` 按 UTF-8 边界无损截断单条工具输出至 `32 KiB`（保留完整 `ContentBytes` 与 `Truncated=1`）；`agent_model_attempts` 保留 `14` 天 / 单会话 `500` 条；`chat_agent` Rollout 按 `30` 天 / `2000` 条自动裁剪（始终保留最新 `compaction_summary`）；`workspace:owner` 不自动删正文，仅在合计 `>= 256 MiB` 时触发软上限告警；正常请求期绝不自动 `VACUUM`。
5. **重启安全收敛（继承 ADR-0003）**：宿主装配后、开放 HTTP/IM 入口前执行 `ReconcileRestartStates`，将所有悬挂 `active_run_id` 收敛为 `NULL`，绝不自动重放未完成运行。

---

## 3. 不可破坏的语义与守护探针

- **依赖拓扑与棘轮**：所有新领域类型落入 `BotAgent.Core/Domain/Agent/`（每文件 ≤ 300 行、零时钟、零 IO）；新 SQL 全数登记在 [Baseline.cs](../../tests/BotAgent.ArchitectureProbe/Baseline.cs) 的 `SchemaSqlOwners` 与 `AgentSessionSqlPaths`（`FileIoTotal` 维持 `56` 不升）。
- **引擎探针**：[PhaseAAgentSessionTests.cs](../../tests/BotAgent.EngineProbe/PhaseAAgentSessionTests.cs) 守护作用域隔离、状态机、32 KiB UTF-8 安全截断、5 类输入原语、Compact/Fork 与重启零重放。
- **存储探针与集成场景**：[PhaseAAgentStorageTests.cs](../../tests/BotAgent.ReviewRemediationProbe/PhaseAAgentStorageTests.cs) 与 [IntegrationHarness S167–S169](../../tests/BotAgent.IntegrationHarness/PhaseAAgentSessionScenario.cs) 守护真实 SQLite `v15 -> v16` 迁移、一次性 JSON 导入归档、约束拒绝、`ON DELETE CASCADE` 及进程重启状态对账。

---

## 4. 明确不做的事项

- Phase A 不引入 Phase B 的 `IExecutionTarget`、环境快照或工具级审批挂起表（留待 `v17` / `ADR-0013`）。
- Phase A 不引入 1 层异步子代理表 `agent_subagents` 与 `WakeEndpoint`（留待 Phase C / D）。
- 绝不在离线或正常请求路径自动降级 Schema `v16`；`--recover-token-usage --to-schema 14` 保持仅服务 `v15` 并对 `v16+` 执行 Fail-Closed 拒绝。
