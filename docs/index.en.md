# Bot Agent Documentation Hub (`/docs`)

English | [简体中文](index.md)

This directory centralizes Bot Agent's domain business rules, database design, operations runbook, architecture boundaries, Architecture Decision Records (ADRs), API surface, and glossary. Top-level repository files ([README](../README.en.md) / [CONTRIBUTING](../CONTRIBUTING.en.md) / [SECURITY](../SECURITY.en.md) / [CHANGELOG](../CHANGELOG.md)) and submodule quick guides remain alongside their code.

---

## 1. Core Guides

| Document | English | Chinese | Scope |
| :--- | :--- | :--- | :--- |
| **Core Business Rules & Domain Guide** | [core-business-rules.en.md](domain/core-business-rules.en.md) | [core-business-rules.md](domain/core-business-rules.md) | 5-channel inbound trust boundaries, 3-layer config & `ConversationProfile`, reply pacing, memory taint matrix, Agent task state machine, scheduler/todo/identity linking |
| **Database Design** | [database-design.en.md](storage/database-design.en.md) | [database-design.md](storage/database-design.md) | SQLite WAL runtime config, Schema v1–v19 evolution, ER diagram, 40 physical tables, v16–v19 Agent kernel/tool approvals/subagents/Wake endpoints, `meta` JSON ledgers, and on-disk layout |
| **Operations & Incident Runbook** | [runbook.en.md](operations/runbook.en.md) | [runbook.md](operations/runbook.md) | Core observability metrics, privacy-safe `mask-cjk.py` log rules, 12-scenario troubleshooting table, and rollback decision flowchart |
| **Engineering Standards & ADR Index** | [engineering-standards-and-adr.en.md](decisions/engineering-standards-and-adr.en.md) | [engineering-standards-and-adr.md](decisions/engineering-standards-and-adr.md) | Directory topology, `ArchitectureProbe` ratchets, Git/CI release workflow, trade-offs, and **ADR 0001–0017** index |
| **API Surface Map** | — | [api-surface.md](api-surface.md) | Complete ZBA v1 surface (125 route entries) + 8 non-ZBA host endpoints (probes/metrics/webhooks/execution nodes; legacy `/api/*` control plane retired) |
| **Glossary** | — | [glossary.md](glossary.md) | Domain terminology, security invariants, ZBA, SPI 2.0, and `BotAgent.TestKit` |

---

## 2. Specialized Specs, Architecture & Operations Docs

### 2.1 Architecture Decision Records (ADR 0001–0017)

- **Foundation & Tasks**: [ADR-0001 Composition Root Split](decisions/0001-composition-root-assembly-split.md) · [ADR-0002 Agent Task Runtime](decisions/0002-agent-task-runtime.md) · [ADR-0003 Agent Task Persistence](decisions/0003-agent-task-persistence.md) · [ADR-0012 Persistent Agent Session Kernel & Input Queue](decisions/0012-persistent-agent-session-kernel-and-input-queue.md) · [ADR-0013 ExecutionTarget, Env Snapshot & Tool Approval](decisions/0013-execution-target-env-snapshot-native-tools-and-tool-approval.md) · [ADR-0014 Single-Layer Subagents & Unified WorkConsole](decisions/0014-single-layer-subagents-authorized-search-and-workconsole-transcript.md) · [ADR-0015 Scheduler Decoupling & Controlled Wake Endpoints](decisions/0015-scheduler-decoupling-and-controlled-wake-endpoints.md) · [ADR-0016 Remote NativeAOT Execution Node](decisions/0016-remote-nativeaot-execution-node.md) · [ADR-0017 Legacy Naming Retirement & v0.1.0 Reset](decisions/0017-legacy-naming-retirement.md)
- **Memory & Identity**: [ADR-0004 Unified Memory Authorization](decisions/0004-unified-memory-authorization.md) · [ADR-0005 Memory Taint & Tool Egress Matrix](decisions/0005-memory-tool-coexistence-taint-tiers.md) · [ADR-0006 Optional Identity Linking](decisions/0006-optional-cross-platform-identity-linking.md)
- **Evolution & Decoupling (Stages 2–6C)**: [ADR-0007 Write-Tool Approval & Capability Policy](decisions/0007-write-tool-approval-and-plugin-capability-policy.md) · [ADR-0008 SQLite Incremental Persistence & Reverse Shutdown](decisions/0008-incremental-persistence-io-isolation-and-turn-context.md) · [ADR-0009 Platform Trunk Inversion & `MessageSegment`](decisions/0009-platform-trunk-inversion-and-message-segments.md) · [ADR-0010 Minimal Kestrel Inbound Driver](decisions/0010-unified-inbound-transport-driver.md) · [ADR-0011 Plugin SPI 2.0, Legacy Retirement & TestKit](decisions/0011-plugin-spi-v2-legacy-retirement-and-testkit.md)

### 2.2 Architecture Boundaries & Specifications

- **Console, Control Plane & Tools**: [Web Design System](architecture/web-design-system.md) · [Configuration UI Ownership](configuration-ui-ownership.md) · [HTTP Contract Registration](architecture/http-contract-registration.md) · [Runtime Log Viewer](architecture/runtime-log-viewer.md) · [Agent Task Runtime](architecture/agent-task-runtime.md) · [Approval & Isolation](architecture/approval-and-isolation.md) · [Tool Registry](architecture/tool-registry.md)
- **Policy, Model & Platform Seams**: [Conversation Profile Resolution](architecture/conversation-profile-resolution.md) · [Platform Policy Resolution](architecture/platform-policy-resolution.md) · [OneBot Gateway Boundaries](architecture/onebot-gateway-boundaries.md) · [Model Configuration Apply Path](architecture/model-configuration-apply-path.md) · [Prompt Cache](architecture/prompt-cache.md) · [Temporal Awareness](architecture/temporal-awareness.md) · [Legacy Panel Settings Boundaries (Retired Reference)](architecture/panel-settings-boundaries.md)
- **Plugin SPI 2.0 & Lifecycle**: [Plugin Control Lifecycle](architecture/plugin-control-lifecycle.md) · [Plugin Hot Reload](architecture/plugin-hot-reload.md) · [Host Plugin Distribution](architecture/host-plugin-distribution.md) · [Package Data Store](architecture/package-data-store.md) · [Plugin SDK Contracts](architecture/plugin-sdk-contracts.md) · [Plugin Configuration Writer](architecture/plugin-configuration-writer.md) · [Plugin Resource Authorization](architecture/plugin-resource-authorization.md) · [Plugin Setting Numbers](architecture/plugin-setting-numbers.md) · [Plugin Governance & Deadlines](architecture/plugin-governance-deadline.md) · [Quota Contracts](architecture/quota-contracts.md) · [Research Contracts (Retired Reference)](architecture/research-contracts.md)
- **Feature Specs**: [Reply Pacing](reply-pacing.md) · [Unified Memory](unified-memory.md) · [Token Quota Plugin](token-quota-plugin.md) · [Python Worker Protocol](python-worker-protocol.md) · [Python Agent Slice](python-agent-slice.md)

### 2.3 Operations, Migrations & Recovery (`docs/operations/`)

- [Linux Docker First Run](operations/linux-docker-first-run.md) · [Agent Runtime Deployment](operations/agent-runtime-deployment.md) · [Release & CD Checklist](operations/release-checklist.md)
- [Rollback Playbook](operations/rollback-playbook.md) · [Data Retention & Backup](operations/data-retention-and-backup.md)
- [Task Recovery Guide](operations/task-recovery-guide.md) · [Operation Receipt Recovery](operations/operation-receipt-recovery.md) · [Token Usage Recovery](operations/token-usage-recovery.md) · [Client Task Observation](operations/client-task-observation.md)

### 2.4 Repository & Submodule Entry Guides

- Main README: [English](../README.en.md) · [简体中文](../README.md)
- Governance & Security: [CONTRIBUTING.en.md](../CONTRIBUTING.en.md) · [SECURITY.en.md](../SECURITY.en.md) · [CHANGELOG.md](../CHANGELOG.md)
- Subprojects: [Web Console](../src/web/README.md) · [Headless Host](../src/BotAgent.Headless/README.en.md) · [UI Contracts](../contracts/ui/README.md) · [Example Scenarios](../examples/scenarios/README.en.md)
