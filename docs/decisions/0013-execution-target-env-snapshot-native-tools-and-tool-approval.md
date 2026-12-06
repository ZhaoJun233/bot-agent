# ADR-0013：`IExecutionTarget` 抽象、确定性环境快照、原生 Tool Calling 与工具级审批挂起

- 状态：Phase B（`v2.1`）已落地；承接 [ADR-0012](0012-persistent-agent-session-kernel-and-input-queue.md)，并遵循 [ADR-0003](0003-agent-task-persistence.md)、[Baseline.cs](../../tests/BotAgent.ArchitectureProbe/Baseline.cs) 与 [SECURITY.md](../../SECURITY.md) 全部红线。
- 关联：`contracts/agent/AgentContracts.cs`、`BotAgent.Core/Domain/Agent/*`、`BotAgent.Core/Domain/Ports/*`、`BotAgent.Model/AgentModelClient.cs`、`BotAgent.Storage/*`、`host.agent.16-17.up.sql`、`BotAgent.Headless/Adapters/Execution/*`、`BotAgent.Engine/Agent/*`。

---

## 1. 背景与问题

在 Phase A（`v16`）落地持久 Agent Session 内核与输入队列后，执行层与审批层仍存在四项边界局限：

1. **直接文件 IO 仍滞留 `ServerAgentRunner.cs` 例外**：`read`/`write` 直接使用 `FileStream`/`File.WriteAllTextAsync`，缺少 `edit_file` 与有界异步长进程（`exec_command` / `write_stdin`）及执行目标不漂移绑定（`ExecutionBinding`）。
2. **硬编码容器环境提示**：每次拼接静态环境说明，缺少基于确定性指纹的 `EnvironmentSnapshot` 去重及按需分层信任的 `SKILL.md` / `AGENTS.md` 发现边界（Q6）。
3. **仅靠手写单行 JSON 工具环**：`ServerAgentRunner` 未按 Model Profile 接入多协议原生 Function Calling 及可观测回退诊断（Q4）。
4. **粗粒度任务级前置审批**：缺少工具级高危拦截后的 Rollout 挂起、HMAC 票据 + 租约双核复检及精确恢复能力（Q5）。

---

## 2. 决策摘要与不变量

### 2.1 SPI 2.0 增量契约与领域/端口拆分

1. **`contracts/agent/AgentContracts.cs`**：保持既有 `IAgentRuntimeContribution` 与 `IMcpToolsContribution` 原签名 100% 不变（契约工程总数维持 `7`），增量追加 `IExecutionTargetDescriptor`、`ISkillProviderContribution` 与 `IAgentSessionPolicyContribution`。
2. **领域与端口（`BotAgent.Core`）**：新增 `ExecutionBinding`（pin `TargetId` + `TargetEpoch` 禁止执行期间漂移）、`EnvironmentSnapshot`（SHA-256 确定性指纹）、`ToolSuspensionState`、`IAgentModelClient`、`IExecutionTarget` / `IExecutionTargetRegistry`、`IToolSuspensionRepository` / `IEnvSnapshotRepository` 与 `ToolGate.IsTicketSignatureValid`（所有 `Domain/` 文件 ≤ 300 行、零时钟、零 IO）。

### 2.2 `IExecutionTarget` 与 `ServerAgentRunner.cs` 彻底退场 `FileIoAllowedFiles`

1. **`LocalContainerExecutionTarget`（`Adapters/Execution/`）**：统一承接 `read`、`write`、精确局部替换 `edit_file`（未命中/歧义 Fail-Closed、`<= 1 MiB`）及 `BoundedAsyncProcessManager`（`exec_command` / `write_stdin`，单进程 `<= 2 MiB`、全局 `<= 16 MiB` 环形输出缓冲、进程退出与宿主打烊自动回收）。
2. **`ServerAgentRunner.cs` 彻底零直接文件 IO**：读写工具改为委托注入的 `IExecutionTarget`，从 [Baseline.cs](../../tests/BotAgent.ArchitectureProbe/Baseline.cs) 移除 `ServerAgentRunner.cs` 的 `FileIoAllowedFiles` 例外，`FileIoTotal` 由 `56` 收紧至 `55`。

### 2.3 Q6 `SKILL.md` / `AGENTS.md` 信任边界与确定性 `EnvironmentSnapshot`

1. **`SkillDiscoveryAdapter`**：Fail-Closed 核对 `<cwd>` 属于管理员白名单根（防前缀穿透与符号链接逃逸/环路），强制单文件 `<= 1 MiB`、深度 `<= 32`、条目 `<= 8192`、总字节 `<= 16 MiB`；`SKILL.md` 仅抽取元信息（绝不内嵌正文）；`<cwd>/AGENTS.md` 经 `MessageMarkers.EscapeExternalControlTags` 转义并声明不可覆盖系统安全与审批边界。
2. **`EnvironmentSnapshotBuilder`**：对比 `agent_env_snapshots` 最新指纹，仅在激活、目标/`cwd` 变更或 Compaction Epoch 推进时写入 `agent_env_snapshots` 与 `agent_rollout_entries`。

### 2.4 Q4 原生 Tool Calling、Q5 工具级审批挂起与 SQLite Schema v17

1. **`AgentModelClient` + `AgentExecutionLoop`**：保留群聊 `AgentTurnLoop` 不变；新 `AgentExecutionLoop` 结合 `ToolArgumentPreparer` 预检、只读并发 vs `Exclusive` 串行调度，并由 `AgentModelClient` 支持原生 Function Calling 及上行拒收时的可观测 `JsonFallback` 自动重放（故障理由写入 `agent_model_attempts.fallback_reason`）。
2. **Schema v17（[host.agent.16-17.up.sql](../../src/BotAgent.Storage/Schema/host.agent.16-17.up.sql)）**：新增 `agent_tool_suspensions` 与 `agent_env_snapshots` 两张表；`PRAGMA user_version` 推进至 `17`。数据库**绝不落盘 HMAC 密钥或签名票据**，仅在内存 `ApprovalStore` + `ToolApprovalCoordinator` 中签发和核验。
3. **Q5 双核审批、重启零重做与兼容过渡开关**：命中高危工具且 `ApprovalGranularity == ToolLevel` 时冻结参数摘要与 `ExecutionBinding` 进入 `WaitingApproval`（等待期**零执行**），经 `ApprovalFlow` / ZBA `/zba/v1/approvals/{id}/decide`（增补可选 `granularity`/`sessionId`/`suspensionId` 字段）与 HMAC `ApprovalTicket` + `PlatformSourceLease` 复核后沿原绑定恢复；同时保留 `ApprovalGranularity = TaskPreGate` 兼容开关过渡。启动对账在同一写事务内将 `waiting` 统一收敛为 `lost_on_restart` 并设置 `decided_unix`，拒绝重启后恢复。

---

## 3. 不可破坏的语义与守护探针

- **依赖拓扑与棘轮**：`BotAgent.Model` 保持仅依赖 `Core`（`OpenAiClient.cs` 维持 1355 行不动）；`FileIoTotal` 收紧至 `55`；`SqlLiteralTotal` 如实登记为 `189`（仅限 `BotAgent.Storage/`）。
- **安全与引擎探针**：[PhaseBSafetyTests.cs](../../tests/BotAgent.SafetyProbe/PhaseBSafetyTests.cs) 与 [PhaseBExecutionLoopTests.cs](../../tests/BotAgent.EngineProbe/PhaseBExecutionLoopTests.cs) 守护等待期零执行、伪/过期/失租约/重启 `lost_on_restart` 拒绝、Q6 白名单/转义与 `ExecutionBinding` 非漂移守卫。
- **存储与集成场景**：[PhaseBStorageExecutionTests.cs](../../tests/BotAgent.ReviewRemediationProbe/PhaseBStorageExecutionTests.cs) 与 [IntegrationHarness S170–S172](../../tests/BotAgent.IntegrationHarness/PhaseBExecutionApprovalScenario.cs) 守护真实宿主的 `v17` 升级与级联约束、`LocalContainerExecutionTarget`、可观测回退及 ZBA 审批与重启收敛。

---

## 4. 明确不做的事项

- Phase B 不引入 1 层异步子代理表 `agent_subagents` 与跨 Session 检索接口（留待 Phase C / `ADR-0014`）。
- Phase B 不引入外部 `WakeEndpoint` 与调度投递目标解耦（留待 Phase D），亦不开放远端 `RemoteNodeExecutionTarget`（留待 POC 门控的 Phase E）。
- **绝不取消或弱化既有 `ApprovalFlow`、`ApprovalTicketSigner` 与 `PlatformSourceLease` 安全边界**。
