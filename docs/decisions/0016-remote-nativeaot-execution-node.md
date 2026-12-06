# ADR-0016：POC 门控的远端 `.NET 10 NativeAOT` Execution Node（v2.4）

- **状态与关联组件**：已落地并设默认关闭 POC 门控（Phase E `v2.4`）；承接 [ADR-0013](0013-execution-target-env-snapshot-native-tools-and-tool-approval.md) 的 `IExecutionTarget` 扩展缝与 [ADR-0015](0015-scheduler-decoupling-and-controlled-wake-endpoints.md)，严守 [Baseline.cs](../../tests/BotAgent.ArchitectureProbe/Baseline.cs)（保持 `SqlLiteralTotal <= 212`、`FileIoTotal <= 55`、`ClockReads == 3`、`HttpClientNews <= 3`）与 `bot-host` `~913 MiB` RAM 预算。
- **关联**：[ExecutionNodeProtocol.cs](../../src/BotAgent.Core/Domain/Agent/ExecutionNodeProtocol.cs)、[IExecutionTarget.cs](../../src/BotAgent.Core/Domain/Ports/IExecutionTarget.cs)、[IAgentSessionRepository.cs](../../src/BotAgent.Core/Domain/Ports/IAgentSessionRepository.cs)、[AgentSessionRepository.cs](../../src/BotAgent.Storage/AgentSessionRepository.cs)、[ProcessHandleAffinityMap.cs](../../src/BotAgent.Engine/Agent/ProcessHandleAffinityMap.cs)、[SwitchTargetTool.cs](../../src/BotAgent.Engine/Agent/SwitchTargetTool.cs)、[BuiltinExecutionTools.cs](../../src/BotAgent.Engine/Agent/BuiltinExecutionTools.cs)、[AgentExecutionLoop.cs](../../src/BotAgent.Engine/Agent/AgentExecutionLoop.cs)、[ExecutionTargetRegistry.cs](../../src/BotAgent.Headless/Adapters/Execution/ExecutionTargetRegistry.cs)、[ExecutionNodeTokenStore.cs](../../src/BotAgent.Headless/Adapters/Execution/ExecutionNodeTokenStore.cs)、[RemoteNodeExecutionTarget.cs](../../src/BotAgent.Headless/Adapters/Execution/RemoteNodeExecutionTarget.cs)、[ExecutionNodeHub.cs](../../src/BotAgent.Headless/Adapters/Execution/ExecutionNodeHub.cs)、[tools/BotAgent.ExecutionNode](../../tools/BotAgent.ExecutionNode/BotAgent.ExecutionNode.csproj)。

---

## 1. 背景与问题

在 Phase B–D 建立持久会话、不可漂移 `ExecutionBinding`、`IExecutionTarget` 抽象与受控 Wake 闭环后，若需把重编译/多机操作外置到独立工作机而不膨胀宿主 `~913 MiB` 内存主机，需解决四项问题：

1. **宿主工具链与运行时零侵入（Q10）**：远端节点不得引入双语栈维护成本或污染宿主机内存；默认关闭时宿主增量分配必须近零（`<= 5 MiB` RSS），在线单节点增量保持极低（`<= 15 MiB` RSS）。
2. **多目标与句柄防漂移**：既有 `ComposeSessionTools` / `BuiltinExecutionTools` 曾将工具闭合至单一 `localTarget`，且 `AgentExecutionLoop` 未在步间刷新 `switch_target` 后的目标绑定与目标节点 OS 指纹；同时已启动的异步 `exec_command` 进程句柄切目标后绝不可漂移。
3. **一次性双向认证与短命命令凭据**：配对口令必须短时失效、单次使用且绑定 Server Pin 双向防中间人；单次命令回调用 Bearer Token 必须仅驻留内存、严禁落盘/入日志/进快照，并在进程退出、断连或停用时即时吊销。
4. **控制面熔断与零静默放行**：全局开关 `BOTAGENT_EXECUTION_NODES_ENABLED` 默认关闭（Fail-Closed `403`）；管理员 ZBA 令牌与节点配对/命令回调令牌物理隔离。

---

## 2. 决策摘要与不变量

1. **同技术栈 `.NET 10 NativeAOT` 单文件 Worker（`tools/BotAgent.ExecutionNode/`）**：
   - 使用 `[JsonSerializable]` 源生成上下文 `NodeJsonContext` 做到零反射；默认构建启用 `IsAotCompatible`/`EnableAotAnalyzer`/`EnableTrimAnalyzer`/`EnableSingleFileAnalyzer`，CI `linux-x64` 发布阶段显式传递 `-p:PublishAot=true` 验证单文件原生 ELF 产物与 `--self-check`（遵循 `NuGetAudit` 高危告警不降级红线）。
   - `ExecutionNodeWorker` 主动发起出站 WebSocket 连接至 `/ws/execution-nodes`（由 `PlatformWebhookRegistry` 避开 `/zba/` 纯 JSON 拦截），握手双向核验 `ServerPinSha256`（`FixedTimeEquals`）与一次性过期配对口令，Worker 本地强制将全部文件/编辑/Shell/Discovery 路径限制在 `WorkRoot`（含符号链接防逃逸）。
2. **多目标动态解析、句柄亲和与不漂移审批**：
   - `ExecutionTargetRegistry` 升级线程安全锁并支持 `Unregister`（拒绝注销 `local.container`）；`RemoteNodeExecutionTarget` 每次重连单调递增 `TargetEpoch`，使断连前冻结的 `ExecutionBinding` 在恢复审批时触发 `execution_binding_drifted` 拒绝执行。
   - `BuiltinExecutionTools` 按 `ExecutionBinding.TargetId` 动态解析目标；`ProcessHandleAffinityMap` 锁定 `exec_command` 产生的句柄至原 `(TargetId, TargetEpoch)`，保证调用 `switch_target` 后既有 `write_stdin` 仍准确路由原目标。
   - `SwitchTargetTool` 标记 `Exclusive = true`，严格仅暴露给 `workspace:owner` 根会话（严禁子代理调用）；`AgentSessionRepository` 通过单一 `COALESCE` SQL 共享 `UpdateTitle` 与 `UpdateTarget`，保持 `SqlLiteralTotal <= 212` 零增长；`AgentExecutionLoop` 步间刷新目标并由 `EnvironmentSnapshotBuilder` 经 `IExecutionTargetMetadata` 记录远端 OS 指纹。
3. **32 字节命令级内存临时 Bearer Token 与 Fail-Closed 熔断**：
   - 默认 `BOTAGENT_EXECUTION_NODES_ENABLED` 未置 `1`/`true` 时，`CompositionRoot` 不分配 `ExecutionNodeHub`（`null`）；ZBA 查询仅显 `enabled = false`，所有配对与 WS 连接一律 `403 execution_nodes_disabled`。
   - `ExecutionNodeTokenStore` 仅在内存保存配对口令与 32 字节命令 Bearer Token 的 SHA-256 哈希，显式拒绝混用 `BOTAGENT_ZBA_TOKEN` / `BOTAGENT_ZBA_READ_TOKEN`（`403 zba_token_forbidden_on_node`）。
   - 命令完成（同步返回/`process.exited`/`write_stdin` 退出/`TerminateProcessAsync`）、单节点 API 关停（`PATCH /zba/v1/execution-nodes/{nodeId}`）、WS 断连或一键熔断（`/kill`、`/kill-all`）均毫秒级作废对应授权并强杀 Worker 在途进程树。

---

## 3. 不可破坏的语义与守护探针

- **独立白盒与内存 POC 探针**：[BotAgent.ExecutionNodeProbe](../../tests/BotAgent.ExecutionNodeProbe/Program.cs) 守护默认关闭 `403`、一次性配对防重放/过期/ZBA 令牌隔离/Server Pin 双向校验、远端受控 `read`/`write`/`edit_file`/`../` 越界拒绝/`bash`/`exec_command`+`write_stdin`/`discover_workspace`、命令级 32 字节临时令牌全程生命周期（运行中 `200`、退出/断连/停用/熔断后即时 `401`、零泄露）、`switch_target` 句柄亲和及 POC 内存预算断言（禁用增量 `<= 5 MiB`，在线单节点增量 `<= 15 MiB`）。
- **引擎与控制面探针**：[PhaseEExecutionNodeTests.cs](../../tests/BotAgent.EngineProbe/PhaseEExecutionNodeTests.cs) 守护 `SwitchTargetTool` 权限隔离与 `AgentExecutionLoop` 跨目标切换刷新远端快照；[PhaseEExecutionNodeChecks.cs](../../tests/BotAgent.ZbaProbe/PhaseEExecutionNodeChecks.cs) 守护 OpenAPI 与 5 条 `/zba/v1/execution-nodes*` 路由语义。
- **端到端与架构门禁**：[PhaseEExecutionNodeScenario.cs](../../tests/BotAgent.IntegrationHarness/PhaseEExecutionNodeScenario.cs)（`s178`）验证进程级链路；[BotAgent.ArchitectureProbe](../../tests/BotAgent.ArchitectureProbe/Program.cs) 与 CI `linux-x64` NativeAOT 发布门禁守护依赖拓扑、棘轮阈值与单文件 ELF 运行。

---

## 4. 明确不做的事项

- 绝不默认开启远端执行节点，绝不将配对口令、Server Pin 或命令级临时 Bearer Token 写入 SQLite、日志文件、`EnvironmentSnapshot`、`AgentRolloutEntry` 或 `ModelAttempt`。
- 绝不在宿主 `src/` 引入百 MB 运行时、直接文件 IO 例外或新增 SQLite DDL；绝不向子代理开放 `switch_target`。
