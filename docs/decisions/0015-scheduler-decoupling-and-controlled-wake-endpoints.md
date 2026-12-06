# ADR-0015：定时任务来源/执行/投递解耦与受控 Wake 唤醒端点（v19）

- 状态：已落地（Phase D `v2.3`）；承接 [ADR-0014](0014-single-layer-subagents-authorized-search-and-workconsole-transcript.md)，并遵循 [ADR-0003](0003-agent-task-persistence.md)、[Baseline.cs](../../tests/BotAgent.ArchitectureProbe/Baseline.cs) 与 [SECURITY.md](../../SECURITY.md) 全部红线。
- 关联：`SchedulerModelsContracts.cs`、`ScheduledJobModels.cs`、`ScheduledJobStore.cs`、`ScheduledJobRunner.cs`、`ScheduledDeliveryAdapter.cs`、`WakeEndpointModels.cs`、`IWakeEndpointRepository.cs`、`host.agent.18-19.up.sql`、`AgentWakeStore.cs`、`WakeEventDispatcher.cs`、`ZbaWakeContracts.cs`、`ZbaEndpoint.Wakes.cs`、`ZbaHostBackend.Wakes.cs`。

---

## 1. 背景与问题

在 Phase C 完成 WorkConsole 持久会话与 1 层异步子代理后，定时自动化与外部事件触发仍存在两项约束缺口：

1. **定时任务单轴耦合**：`ScheduledJobRecord` 原先只持有单一 `ScopeKey`，无法将“创建/统计来源会话”、“独立执行 Agent 会话”与“最终投递目标会话”分离，也不支持直接路由至 `AgentSessionCoordinator` 托管的根会话。
2. **缺少受控外部事件唤醒端点（Q9）**：外部自动化若复用管理员 ZBA Bearer 令牌或无防洪限制直推会话，会带来令牌横向越权、子代理误唤醒、归档会话复活及事件风暴风险。

---

## 2. 决策摘要与不变量

### 2.1 Scheduler 来源 / 执行 / 投递三元解耦

1. **向后兼容契约扩展**：在 `ScheduledJobRecord`、`ZbaScheduledJobView` 与 `ZbaSchedulerSaveRequest` 上保留全部既有构造参数不变，增量追加可选字段 `OriginScopeKey`、`ExecutionSessionId`、`DeliveryTargetKey`；任一未设置时回退主 `ScopeKey`。
2. **被动边界与执行隔离**：`ScheduledJobValidator.ValidateDecoupledTargets`、`ScheduledJobRunner` 与 `ScheduledDeliveryAdapter` 统一以 `EffectiveDeliveryTargetKey` 校验 QQ 官方被动触发红线（`passive_trigger_required`）与白名单/配额；保留 `900s` 过期防风暴与 `MissedFirePolicy`；若关联 `ExecutionSessionId` 已归档，自动跳过并停用任务（`execution_session_archived`）；任务通过 `AgentSessionCoordinator` 注入来源/投递元数据并在根会话执行。

### 2.2 Schema v19 受控 `WakeEndpoint` 与零明文凭据（Q9）

1. **Schema v19（[host.agent.18-19.up.sql](../../src/BotAgent.Storage/Schema/host.agent.18-19.up.sql)）**：新增 `agent_wake_endpoints`、`agent_wake_batches` 与数据库触发器 `trg_agent_wake_no_subagent`（绑定子代理时 `RAISE(ABORT, 'wake_subagent_forbidden')`）。
2. **零明文持久化与令牌隔离**：新端点创建时默认 `enabled = 0`；高熵 Secret（`wk_...`）通过 `SecretsStore` 独立托管并仅在创建/轮换响应返回一次，`agent_wake_endpoints` 仅保存 `secret_ref` 与 `secret_sha256`；`/zba/v1/wakes/{id}/trigger` 标记 `Public` 独立验签（Bearer SHA-256 或 HMAC-SHA256 防重放 `±300s`），**严禁接受 ZBA 管理/只读令牌**（显式拒收 `403 zba_token_forbidden_on_wake`）。
3. **防洪、幂等与归档级联停用**：`WakeEventDispatcher` 对每端点强制执行 `60s` 滑动限流（超限返 `429 wake_rate_limited` 并累计 `dropped_events_total`）、有界防洪合并缓冲（`1..256`）、`X-Wake-Event-Id` 跨重启幂等回放、控制标签转义以及命中高危工具继续走 `ToolApprovalCoordinator` 挂起审批；会话归档（`ArchiveAgentSessionAsync`）时级联停用全部关联 Wake 端点及以该会话为执行目标的定时任务，并在 `PruneRetention` 自动清理超 7 天或单端点超过 500 条的终态批次（Q8）。

---

## 3. 不可破坏的语义与守护探针

- **存储与约束探针**：[PhaseDWakeStorageTests.cs](../../tests/BotAgent.ReviewRemediationProbe/PhaseDWakeStorageTests.cs) 守护 `v19` 表结构、`trg_agent_wake_no_subagent`、零明文存储、`RotateSecret` 原子轮换、删除清理与 Q8 批次裁剪。
- **引擎与调度探针**：[PhaseDWakeAndSchedulerTests.cs](../../tests/BotAgent.EngineProbe/PhaseDWakeAndSchedulerTests.cs) 与 [SchedulerProbe](../../tests/BotAgent.SchedulerProbe/Program.cs) 守护默认关闭 `403`、Bearer/HMAC 鉴权、过期时间窗、子代理/归档拒收、限流 `429`、有界防洪合并、高危工具仍挂起审批及 Scheduler 三元解耦与 QQ 官方被动边界。
- **控制面与集成**：[PhaseDWakeChecks.cs](../../tests/BotAgent.ZbaProbe/PhaseDWakeChecks.cs) 与 [IntegrationHarness S176–S177](../../tests/BotAgent.IntegrationHarness/PhaseDWakeAndSchedulerScenario.cs) 覆盖 OpenAPI 契约、ZBA 令牌隔离、跨重启幂等重放、密钥轮换、会话归档 `409` 及端到端调度解耦。

---

## 4. 明确不做的事项

- Phase D 不接入远端 `.NET 10 NativeAOT` Execution Node（留待 POC 门控的 Phase E）。
- 绝不在事件、日志或列表接口中暴露明文 Wake Secret，绝不放开子代理直接唤醒或跳过工具级审批。
