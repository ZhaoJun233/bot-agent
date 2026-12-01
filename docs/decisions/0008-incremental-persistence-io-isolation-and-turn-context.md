# ADR-0008：SQLite 增量持久化、IO 隔离抗压、显式轮次上下文与逆序停机

- 状态：Stage 3（`v1.7.0` 纯结构重构）实施基线；遵循 [ADR-0001](0001-composition-root-assembly-split.md)、[ADR-0007](0007-write-tool-approval-and-plugin-capability-policy.md)、[Baseline.cs](../../tests/BotAgent.ArchitectureProbe/Baseline.cs) 与仓库 [SECURITY.md](../../SECURITY.md) 全部隐私红线。
- 关联：`AppDatabase`、`ConversationStore`、`ConversationRegistry`、`BotConversation`、`IConversationRepository`、`OneBotInboundEvents`、`ReverseWsTransport`、`TurnTraceStore`、`TraceArchiveStore`、`WebUiServer.Sse`、`TurnExecutionContext`、`IHostedComponent`、`CompositionRoot`。

---

## 1. 背景与问题

在 Stage 2 完成功能修复与 13 枚插件归位后，宿主在约 `913 MiB` 低内存主机上长跑仍存在五类结构性 IO 与生命周期瓶颈：
1. **会话全量重刷与同步阻塞**：`ConversationRegistry.WriteSnapshot()` 每次防抖都对全部会话 × 全部活动消息做深拷贝与 UPSERT（`O(全会话 × 全消息)`），且 `ConversationStore.RequestSave()` 通过 `.GetAwaiter().GetResult()` 同步阻塞线程池线程；`AppDatabase` 缺少 `journal_size_limit` 与热备/停机 WAL checkpoint，高写负载下 `-wal` 文件可能持续膨胀。
2. **OneBot 入站锁内派发与心跳反压**：`ReverseWsTransport` 在持有 `_connectionLock` 期间回调 `OnText`，且入站业务（包含持有 `AppDatabase.WriteGate` 的写入）直接运行在接收循环上，可能阻塞 `echo` 动作回执与 WS 心跳。
3. **观测归档与 SSE 慢消费者抗压不足**：`TurnTraceStore.Complete` 在持有 `_gate` 锁内同步写 SQLite 归档，且 `TraceArchiveStore.Snapshot()` 未做上限截断；`WebUiServer.Sse` 缺少在线连接上限、每连接有界队列与写超时保护。
4. **轮次上下文分散**：多处 turn 级状态依赖分散的 `AsyncLocal` 手工 `Capture/Enter`，链路透传与排障成本高。
5. **停机顺序手写且缺少收口刷盘**：`AppGraph.DisposeCoreAsync()` 使用 15 条零散 `try/catch`，未在停机前显式排空防抖中的会话增量、异步轨迹队列与 SQLite WAL。

---

## 2. `AppDatabase.cs`（1,135 行）职责边界审查清单

按仓库大文件治理标准（`> 1000` 行须先列职责清单再动代码，严禁为凑行数做机械 `partial` 切分），[AppDatabase.cs](../../src/BotAgent.Storage/AppDatabase.cs) 当前承担 7 组内聚职责：
1. **路径解析与进程/文件权限安全**：`FilePath`、`ResolveDatabasePath`（N1 `botagent.db` → `qqchat.db` 兼容）、`ResolvePhysicalPath` / `ResolveWindowsPhysicalPath`（Win32 P/Invoke）、`_processOwnership` 与 `RestrictFilePermissions`。
2. **初始化、连接池与离线恢复**：`IsReady`、`Initialize`、`Open` / `OpenIsolated`（独立 `Cache=Private` 包连接池）、`RecoverTokenUsageToSchema14`。
3. **串行写事务与查询原语**：`Write` / `WriteIsolated` / `WriteCore` / `WriteAsync`、`WriteGate` + `WriteDepth` + `RejectNestedWrite`、`Exec` / `ExecCount` / `Query` / `Scalar` / `Str`。
4. **全表 DDL（19 张表与索引）**：`CreateSchema`、辅助建表（将仅由 `CreateSchema` 调用的 `prompt_templates` / `episodes` / `jargons` 合并为 `CreateAuxiliaryTables`，保留被迁移复用的 `CreateModelProviderTable`）、`CreateTraceArchive`、`EnsureConfigurationModule`。
5. **前向 Schema 迁移（`user_version` 1 → 15）**：`Migrate`、`ApplyMigrations`、`WidenConfigurationFieldModes`、`HasLegacyColumn` / `HasLegacyTable`、`TokenUsageMigration.Apply`。
6. **Meta KV 与飞书 Webhook 去重**：`GetMeta*` / `SetMeta*`、`TryRegisterFeishuWebhook*`。
7. **在线热备与 WAL 维护**：`VacuumIntoBackup` / `VacuumIntoBackupCore`（`VACUUM INTO` + 保留最近 3 份）与新增 `CheckpointWal(bool truncate)`。

Stage 3 仅在 `AppDatabase.cs` 内部做最小定向演进（补齐 WAL 上限、`busy_timeout`、热备后 `PASSIVE` checkpoint、停机 `TRUNCATE` checkpoint 与辅助 DDL 合并控住 `SqlLiteralTotal <= 140`），不做机械切分与 Schema 版本升级。

---

## 3. 决策摘要与不变量

1. **SQLite 增量持久化与 WAL 治理**：
   - **保持 `IConversationRepository` 接口原样不变**（保护依赖 `DispatchProxy` 的既有探针与内存替身），新增扩展端口 `IConversationBatchRepository`（`SaveBatchAsync` / `SaveBatch`）承载 `ConversationDirtyBatch(Upserts, ClearedMessageKeys, DeletedKeys)`。
   - `BotConversation` 在内部锁 `_gate` 下维护单调 `_dirtyVersion`、`_metadataDirtyVersion` 与 `Dictionary<long, long> _dirtySeqVersions`（完整支持 `MergeHistoryAtTop` 分配的负数 `Seq`、`Append`、`RewriteText`、`MarkRecalled`、`Name` 变更、`ClearMessages` 与 `FromRecord` 旧数据补号）。持久化采用 **Capture → Write → Commit(capturedVersion)** 语义：落库失败时脏标记自动保留重试，写盘期间并发新变更因版本号更高绝不被误清。
   - `ConversationRegistry` 使用 `SemaphoreSlim _saveIoLock` 取代同步 `lock (_saveIoGate)`，防抖循环 `SaveLoopAsync` 与停机 `FlushAsync` 均走纯异步 `await batch.SaveBatchAsync(...)`，彻底移除 `.GetAwaiter().GetResult()` 同步阻塞；手动管理操作（`Delete` / `Rename` / `ClearMessages`）走同步单事务 `batch.SaveBatch(...)` 即刻落盘。
   - `AppDatabase.Initialize` 增加 `PRAGMA journal_size_limit=16777216;`（16 MiB），`Open` 将 `busy_timeout` 收敛为 `5000`；`VacuumIntoBackupCore` 在热备后于同连接执行 `PRAGMA wal_checkpoint(PASSIVE);`；新增 `AppDatabase.CheckpointWal(bool truncate = false)` 供停机阶段执行 `TRUNCATE`。
2. **OneBot 入站异步解耦（锁定 Q5）**：
   - `ReverseWsTransport` 将 `OnText` 与 `OnStateChanged` 派发移出 `lock (_connectionLock)`。
   - `OneBotInboundEvents` 保持 `echo` 响应在接收循环直通完成 `_client.Complete(echo, root)`，所有 `post_type` 事件经单消费者有界 `Channel<string>`（容量 `512`、`BoundedChannelFullMode.DropOldest`）异步消费并暴露丢弃计数指标 `botagent_onebot_inbound_channel_dropped_total`。
3. **观测与 SSE 有界抗压**：
   - `TurnTraceStore` 在离开 `lock (_gate)` 后通过有界 `Channel<TurnTrace>(256, DropOldest)` 异步投递至 `ITraceArchive`，保持 `TraceArchiveStore.Append` 同步语义不变；`TraceArchiveStore.Snapshot()` 增加 `ORDER BY created_at DESC LIMIT 2000` 并在内存排序时长维持分位口径。
   - `WebUiServer` SSE 限制最大并发客户端 `32`，每连接配 `Channel<string>(64, DropWrite)`，队满驱逐慢连接，写入加 `5s` 超时（不直读系统时钟）。
4. **显式 `TurnExecutionContext` 与 `IHostedComponent` 六阶段逆序停机**：
   - 引入不可变 `TurnExecutionContext` 归拢 turn 级 `AsyncLocal` 上下文（保留基础设施重入守卫不变）。
   - 定义 `IHostedComponent`（`Name`、`ShutdownOrder`、`StopAsync`）与 `HostedShutdownCoordinator`，将 `AppGraph.DisposeCoreAsync()` 与 `DisposeIncompleteBusinessAsync` 收口为统一 6 阶段逆序停机：`100 Web/SSE → 200 入站通道/驱动 → 300 后台队列/定时任务 → 400 Agent/插件（非拥有 `PluginRuntime` 时调 `QuiesceAsync` 先停插件定时器）/传输 → 500 会话与轨迹刷盘（`Registry.FlushAsync` / `Traces.FlushAsync`）→ 600 SQLite `CheckpointWal(truncate: true)` + `SqliteConnection.ClearAllPools()`。单组件异常隔离并聚合为 `AggregateException("host_shutdown_incomplete", failures)`。

---

## 4. 不可破坏的语义（及守护它的探针/场景）

- **19 个 `SharedContracts` 与 `contracts/*` 零变动**：ABI SHA-256 保持与 Stage 2 完全一致。
- **架构棘轮零退步**：`SqlLiteralTotal <= 140`、`FileIoTotal <= 56`、`LongestMethodAnywhere <= 193`、`MaxFileLines <= 1591`、`DomainFileTargetLines <= 300`、`ConcreteIoNews == 0`、`PanelAgentCalls == 0`、`ClockReads == 3`（由 `BotAgent.ArchitectureProbe` 守卫）。
- **既有断言零修改**：Stage 3 重构提交不改任何现有 `tests/` 断言，保持 `PipelineEval`、`SafetyProbe`、`EngineProbe`、`ReplyDeliveryPacingProbe`（`ContentHistoryChecks`）、`ReviewRemediationProbe`（`StorageMigrationTests` / `ManagedHostCapabilityTests` / `DatabaseContractTests` / `ReviewTransportRegression` / `ReviewPanelRegression`）、`ChaosFaultProbe` 与 `IntegrationHarness` 全矩阵语义等价；新增行为覆盖以独立测试提交追加。

---

## 5. 明确不做的事项

- 不在 Stage 3 升级 SQLite `user_version`（仍为 v15）或对 `AppDatabase.cs` 做无降耦合价值的机械 `partial` 拆分。
- 不修改 `IConversationRepository` 现有签名，不破坏外部测试替身与 `DispatchProxy` 契约。
- 不在 Stage 3 引入平台主干反转、`MessageSegment` 或 `Plugin.Contracts 2.0`（留待 Stage 5 / Stage 6）。
