# Bot Agent 文档中心（`/docs`）

简体中文 | [English](index.en.md)

本目录统一收敛 Bot Agent 的业务规则、数据库设计、运维手册、架构边界、ADR 决策记录、接口地图与术语表。仓库根目录保留主文档（[README](../README.md) / [CONTRIBUTING](../CONTRIBUTING.md) / [SECURITY](../SECURITY.md) / [CHANGELOG](../CHANGELOG.md)）及各子模块引导说明。

---

## 1. 核心必读文档

| 文档 | 中文版 | 英文镜像 | 核心内容 |
| :--- | :--- | :--- | :--- |
| **核心业务规则与领域说明** | [core-business-rules.md](domain/core-business-rules.md) | [core-business-rules.en.md](domain/core-business-rules.en.md) | 5 通道入站信任边界、三层配置与会话 Profile 裁决、回复节奏、记忆敏感度矩阵、Agent 任务状态机与调度/待办/身份绑定 |
| **数据库设计文档** | [database-design.md](storage/database-design.md) | [database-design.en.md](storage/database-design.en.md) | SQLite WAL 运行参数、Schema v1–v19 演进、ER 关系图、40 张物理表、v16–v19 Agent 内核/工具审批/子代理与 Wake 端点表、隔离 JSON 账本与文件布局 |
| **运维排障与应急手册** | [runbook.md](operations/runbook.md) | [runbook.en.md](operations/runbook.en.md) | 监控指标与隐私安全查日志规范、12 类常见故障排查对照表、双份回滚预案决策流 |
| **工程规范与 ADR 索引** | [engineering-standards-and-adr.md](decisions/engineering-standards-and-adr.md) | [engineering-standards-and-adr.en.md](decisions/engineering-standards-and-adr.en.md) | 代码仓目录结构、`ArchitectureProbe` 护栏、Git 协作/发版流、技术选型依据与 **ADR 0001–0017** 索引 |
| **接口地图** | [api-surface.md](api-surface.md) | — | ZBA v1 契约路由（125 条目）及宿主保留的 8 条非 ZBA 端点（探针/指标/Webhook/执行节点；旧 `/api/*` 控制面已退役） |
| **核心术语表** | [glossary.md](glossary.md) | — | 全仓领域术语、安全不变量、ZBA、SPI 2.0 与 `BotAgent.TestKit` 约定 |

---

## 2. 专题规范、架构边界与运维手册

### 2.1 架构决策记录（ADR 0001–0017）

- **基础与任务**：[ADR-0001 组合根与领域模块拆分](decisions/0001-composition-root-assembly-split.md) · [ADR-0002 Agent Task Runtime](decisions/0002-agent-task-runtime.md) · [ADR-0003 任务持久化边界](decisions/0003-agent-task-persistence.md) · [ADR-0012 持久 Agent Session 内核与输入队列](decisions/0012-persistent-agent-session-kernel-and-input-queue.md) · [ADR-0013 ExecutionTarget、环境快照与工具级审批](decisions/0013-execution-target-env-snapshot-native-tools-and-tool-approval.md) · [ADR-0014 1 层持久异步子代理与 WorkConsole 统一会话](decisions/0014-single-layer-subagents-authorized-search-and-workconsole-transcript.md) · [ADR-0015 定时任务解耦与受控 Wake 端点](decisions/0015-scheduler-decoupling-and-controlled-wake-endpoints.md) · [ADR-0016 远端 NativeAOT Execution Node](decisions/0016-remote-nativeaot-execution-node.md) · [ADR-0017 旧名清理与归零重发 v0.1.0](decisions/0017-legacy-naming-retirement.md)
- **记忆与身份**：[ADR-0004 统一记忆分层授权](decisions/0004-unified-memory-authorization.md) · [ADR-0005 敏感度与工具流出面矩阵](decisions/0005-memory-tool-coexistence-taint-tiers.md) · [ADR-0006 可选跨端本人身份绑定](decisions/0006-optional-cross-platform-identity-linking.md)
- **演进与解耦（Stage 2–6C）**：[ADR-0007 写工具审批闭环与策略](decisions/0007-write-tool-approval-and-plugin-capability-policy.md) · [ADR-0008 SQLite 增量持久化与逆序停机](decisions/0008-incremental-persistence-io-isolation-and-turn-context.md) · [ADR-0009 平台主干反转与 MessageSegment](decisions/0009-platform-trunk-inversion-and-message-segments.md) · [ADR-0010 精简 Kestrel 入站驱动](decisions/0010-unified-inbound-transport-driver.md) · [ADR-0011 插件 SPI 2.0、旧控制面退役与 TestKit](decisions/0011-plugin-spi-v2-legacy-retirement-and-testkit.md)

### 2.2 架构边界与功能专题（`docs/architecture/` & 专题说明）

- **前端、控制面与工具**：[Web 管理控制台设计系统](architecture/web-design-system.md) · [配置 UI 归属矩阵](configuration-ui-ownership.md) · [HTTP 契约注册表](architecture/http-contract-registration.md) · [运行日志视图](architecture/runtime-log-viewer.md) · [Agent Task Runtime 实现](architecture/agent-task-runtime.md) · [审批与执行隔离](architecture/approval-and-isolation.md) · [工具注册表与可见性](architecture/tool-registry.md)
- **策略、模型与平台边界**：[会话 Profile 解析](architecture/conversation-profile-resolution.md) · [平台策略解析](architecture/platform-policy-resolution.md) · [OneBot 网关边界](architecture/onebot-gateway-boundaries.md) · [模型配置应用路径](architecture/model-configuration-apply-path.md) · [Prompt Cache 稳定前缀](architecture/prompt-cache.md) · [时间感知基准](architecture/temporal-awareness.md) · [旧面板设置边界（已退役参考）](architecture/panel-settings-boundaries.md)
- **插件 SPI 2.0 与生命周期**：[插件控制生命周期](architecture/plugin-control-lifecycle.md) · [插件热重载](architecture/plugin-hot-reload.md) · [宿主内置分发](architecture/host-plugin-distribution.md) · [包数据隔离存储](architecture/package-data-store.md) · [插件 SDK 契约](architecture/plugin-sdk-contracts.md) · [配置写入边界](architecture/plugin-configuration-writer.md) · [资源授权边界](architecture/plugin-resource-authorization.md) · [数值约束规则](architecture/plugin-setting-numbers.md) · [治理与超时边界](architecture/plugin-governance-deadline.md) · [配额契约](architecture/quota-contracts.md) · [搜索契约（已退役参考）](architecture/research-contracts.md)
- **功能规范**：[新版回复节奏规范](reply-pacing.md) · [统一记忆授权模型](unified-memory.md) · [Token 配额插件设计](token-quota-plugin.md) · [Python Worker 协议](python-worker-protocol.md) · [Python Agent 切片](python-agent-slice.md)

### 2.3 运维部署、迁移与恢复演练（`docs/operations/`）

- [Linux Docker 首次安装与配置](operations/linux-docker-first-run.md) · [Agent Runtime 部署与验证](operations/agent-runtime-deployment.md) · [发版与 CD 操作检查单](operations/release-checklist.md)
- [回滚预案与实测演练](operations/rollback-playbook.md) · [日志保留、每日热备与恢复演练](operations/data-retention-and-backup.md)
- [任务恢复指南](operations/task-recovery-guide.md) · [操作安全记录查询](operations/operation-receipt-recovery.md) · [Token 用量离线逆迁移](operations/token-usage-recovery.md) · [客户端任务观测导出](operations/client-task-observation.md)

### 2.4 仓库入口与模块引导

- 主 README：[简体中文](../README.md) · [English](../README.en.md)
- 贡献与安全：[CONTRIBUTING.md](../CONTRIBUTING.md) · [SECURITY.md](../SECURITY.md) · [CHANGELOG.md](../CHANGELOG.md)
- 子工程引导：[Web 前端](../src/web/README.md) · [Headless 宿主](../src/BotAgent.Headless/README.md) · [UI 契约](../contracts/ui/README.md) · [合成场景示例](../examples/scenarios/README.md)
