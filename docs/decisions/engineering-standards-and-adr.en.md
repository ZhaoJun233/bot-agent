# Engineering Standards & Architecture Decision Records (ADR Index)

English | [简体中文](engineering-standards-and-adr.md)

This document summarizes Bot Agent's repository layout, coding standards & automated architectural ratchets, Git collaboration & release workflow, key technology trade-offs, and all Architecture Decision Records (ADRs). See also [Documentation Hub](../index.en.md).

---

## 1. Repository Layout (Matching `BotAgent.slnx`)

```text
.
├── BotAgent.slnx                   # .NET 10 solution (Core/Engine/Platforms/Model/Storage/Mcp/Panel/Headless + 7 contracts + 9 system pkgs + TestKit + tests)
├── Directory.Build.props           # Single build baseline & host version source (Nullable/LangVersion/NuGetAudit/Version)
├── Dockerfile.app                  # Artifact-only runtime image for 1 GB hosts (extracts app.tar.gz)
├── docker-compose.yml              # Container orchestration template (botagent + napcat)
├── start.sh / stop.sh / status.sh  # Native Linux control scripts
├── contracts/                      # 7 SPI 2.0 contract assemblies + shared UI presentation/quota assets
├── packages/                       # 9 host-bundled system & platform driver packages (13 feature presets moved to official marketplace)
├── src/
│   ├── BotAgent.Core/              # Domain models, pure state machines, policy/profile resolution (no I/O or network)
│   ├── BotAgent.Engine/            # Chat orchestration, reply pacing, approval use cases, AgentTaskRuntime
│   ├── BotAgent.Platforms/         # OneBot v11, QQ Official, Feishu (WS/Webhook/Crypto) & Local channel (Core-only deps)
│   ├── BotAgent.Model/             # OpenAI / Anthropic / Gemini compatible clients, prompt builders, stream parsers
│   ├── BotAgent.Storage/           # SQLite AppDatabase, WAL migrations, BM25 knowledge store & meta JSON ledgers
│   ├── BotAgent.Mcp/               # Streamable HTTP MCP client & connection/invocation lifecycle
│   ├── BotAgent.Panel/             # ZBA v1 contracts, OpenAPI generator & HTTP adapter boundary (Core-only deps)
│   ├── BotAgent.Headless/          # Headless host, partial CompositionRoot phases, Kestrel & PanelRoutes
│   ├── BotAgent.TestKit/           # Offline plugin test harness shipped in plugin-sdk (TestKitHarness / FakeClock)
│   └── web/                        # Standalone Vue 3 + TypeScript + Vite console & sandbox iframe bridge (/web/)
├── tools/
│   ├── BotAgent.PluginBundle/      # Bundled plugin release packager
│   ├── BotAgent.OfficialIdentityMigration/  # QQ Official legacy identity compatibility tool
│   ├── BotAgent.ExecutionNode/     # Phase E remote .NET 10 NativeAOT Execution Node worker
│   ├── mask-cjk.py                 # CJK log-masking helper for privacy-safe triage
│   └── gencert.sh                  # Self-signed TLS cert generator for local reverse proxies
├── tests/
│   ├── BotAgent.ArchitectureProbe/ # Sub-second dependency, ratchet, version, CI & doc-link gatekeeper
│   ├── BotAgent.IntegrationHarness/# Process-level synthetic scenario runner (99 unique scenario tags / 101 registrations across S1–S178)
│   └── *Probe/                     # 41 focused white-box probes & evals (including ArchitectureProbe, ExecutionNodeProbe, PipelineEval & Python ServerFilesProbe)
└── docs/
    ├── index.md / index.en.md      # Unified documentation hub
    ├── glossary.md                 # Domain glossary & security invariants
    ├── domain/                     # Core business rules (with .en.md mirror)
    ├── storage/                    # Database design & persistence (with .en.md mirror)
    ├── architecture/               # Module boundaries, resolvers, web design system & plugin SDK
    ├── decisions/                  # ADR 0001–0017 & this index (with .en.md mirror)
    └── operations/                 # Deployment, CI gates, migrations, recovery & runbook (with .en.md mirror)
```

---

## 2. Coding Standards & Automated Architectural Ratchets

Repository invariants are enforced on every build/CI run via [`Directory.Build.props`](../../Directory.Build.props) and [`BotAgent.ArchitectureProbe`](../../tests/BotAgent.ArchitectureProbe/Program.cs):

### 2.1 Build & Dependency Baseline (`Directory.Build.props`)

- **Language & Nullability**: `<LangVersion>latest</LangVersion>`, `<Nullable>enable</Nullable>`, `<ImplicitUsings>enable</ImplicitUsings>`, `<Deterministic>true</Deterministic>`.
- **Zero High/Critical NuGet Advisories**: `<NuGetAudit>true</NuGetAudit>`, `<NuGetAuditMode>all</NuGetAuditMode>`, `<NuGetAuditLevel>high</NuGetAuditLevel>`, treating `NU1903` and `NU1904` as build errors.
- **Clean Baseline**: No `Import`, `Compile`, `ProjectReference`, or `Condition` in `Directory.Build.props`. Host version comes solely from its single `<Version>`; only projects explicitly registered in `build/release-projects.json` carry independent versions.

### 2.2 Architecture & Quality Ratchets (`ArchitectureProbe`)

| Gate | Rule Enforced | Reference |
| :--- | :--- | :--- |
| **Directed Acyclic Dependencies** | Strict one-way references (`BotAgent.Panel` and `BotAgent.Platforms` depend only on `Core`); legacy adapters must not re-duplicate SQL/file I/O | [ADR-0001](0001-composition-root-assembly-split.md) |
| **Method-Length Ratchet** | Individual methods under `src/` cannot exceed the baseline ceiling (`<= 193` lines; `MaxFileLines <= 1355`); complex branches must be decomposed cleanly | `BotAgent.ArchitectureProbe` |
| **Large-File Governance** | Files > 1000 lines prohibit cosmetic mechanical splitting; changes require architectural boundary review | [`Baseline.cs`](../../tests/BotAgent.ArchitectureProbe/Baseline.cs) |
| **Doc & Route Parity** | ① Zero broken relative links across tracked/new `.md` files; ② 3 required CN/EN root pairs (`README`, `CONTRIBUTING`, `SECURITY`); ③ 100% of `PanelRoutes.cs` + ZBA routes covered in [API Surface Map](../api-surface.md) | [API Surface Map](../api-surface.md) |
| **Reproducible Container Digests** | External base images in Dockerfiles/Compose must pin `@sha256:` digests | [`Dockerfile.app`](../../Dockerfile.app) |
| **Frontend & Sandbox Hygiene** | Vue 3.5 + TypeScript 6 + Vite 8: `npm run typecheck && npm run test:unit` required; memory-only Bearer tokens; sandbox iframes support `origin === "null"` and clean up listeners | [`src/web/README.md`](../../src/web/README.md) |
| **Privacy & Desensitization** | Synthetic-only test fixtures; public sync passes blacklist audit, category regex audit & post-push remote re-clone scan | [`CONTRIBUTING.en.md`](../../CONTRIBUTING.en.md) |

### 2.3 Ratchet Roadmap & External Plugin Governance

1. **Ratchet Evolution & Large-File Splitting Roadmap**: `Baseline.cs` enforces strictly downward-only ratchets and has been tightened to `MaxFileLines = 1355` (`OpenAiClient.cs`; with `ConfigurationStore.cs` reduced to 851 and `SettingsStore.cs` to 750) and `LongestMethodAnywhere = 193` (`ReplyDelivery.cs:SendAsync`), with a `v2.x` milestone target of `LongestMethodAnywhere <= 180`. Oversized files (`ConfigurationStore.cs`, `SettingsStore.cs`, `OpenAiClient.cs`, etc.) follow responsibility-first decomposition with `IntegrationHarness` parity evidence and no cosmetic `partial class` splits.
2. **Community Package Signing & Review Governance**: Bundled packages verify host-pinned SHA-256 digests (`HostPluginBundle`); community/external imports require manifest + SHA-256 digest checks, explicit `TrustAcknowledged` opt-in, and least-privilege capability/egress review before catalog promotion (maintainers hold distribution keys offline and rotate annually). Compromised or malicious packages are revoked via `governance.json` (`status: "revoked"` by `(id, version, sha256)` or `sha256`), stickily retained and enforced Fail-Closed by `PluginGovernanceService` (`409 plugin_governance_revoked`).

---

## 3. Git Collaboration & Release Workflow

Private development worktrees remain strictly isolated from public GitHub branches (`dev` → `main`). Raw un-sanitized branches are **never** pushed directly.

```mermaid
flowchart LR
    A["Branch off dev<br/>feat/* · fix/* · docs/*"] --> B["Implement & Verify Locally<br/>Probes / Harness / Web Unit & E2E"]
    B --> C["Commit Locally<br/>Conventional Commits"]
    C --> D["Run Desensitized Publisher<br/>push-desensitized.py --branch dev"]
    D --> E["Public dev Runs All 13 CI Jobs<br/>Verify / Web / E2E / IT / Win"]
    E --> F["PR: dev to main<br/>Review & Merge (no force-push main)"]
    F --> G["Tag Verified main Commit<br/>vX.Y.Z == Directory.Build.props"]
    G --> H["Tag CI Builds linux-x64 Artifact<br/>Release + Dual-Backup Deploy"]
```

- **Commit Convention**: Conventional Commits (`feat(scope): ...`, `fix(scope): ...`, `docs(scope): ...`), scoped cleanly to one concern.
- **Refactoring PR Discipline**: Must attach before/after outputs for the same `IntegrationHarness` scenarios and **never modify assertions inside a refactor PR**.
- **13 CI Execution Jobs (10 Required Summary Gates in `cd.yml`)**: `Build and synthetic probes`, `Official delivery recovery on Windows`, `Web build and browser tests`, Playwright matrix jobs (Chromium/Firefox/WebKit 3 shards + summary), and 3 `Synthetic integration test` shards must all pass (see [`.github/workflows/ci.yml`](../../.github/workflows/ci.yml) and [`CONTRIBUTING.en.md`](../../CONTRIBUTING.en.md)).

---

## 4. Key Technology Trade-Offs

| Area | Chosen Technology | Rationale & Trade-Offs |
| :--- | :--- | :--- |
| **Backend Runtime** | .NET 10 Headless Modular Monolith (`BotAgent.Headless`) | Compile-time safety and low-RSS execution suitable for `1 GB` servers without microservice mesh overhead, keeping clean module boundaries via `contracts/` + `src/` |
| **Persistence** | SQLite (WAL) + Schema-v19 Incremental Tables & `meta` JSON Ledgers | Zero external DB daemon; single-file `VACUUM INTO` hot backups simplify rollback; v16–v19 add persistent Agent Session kernel, env snapshot, tool-approval suspension, 1-layer subagent, and controlled wake endpoint tables while config extensions use CAS `meta` ledgers |
| **Console & Control Plane** | Standalone Vue 3 SPA (`/web/`) + ZBA v1 Bearer API | Decouples frontend releases from host binary; OpenAPI generated directly from `PanelRoutes` ensures single source of truth; unset admin token fails closed with `503` |
| **Plugin & Sandbox Model** | 7 Contracts (SPI 2.0) + 9 Bundled `system.*` Pkgs + 13 Marketplace Features + Sandboxed iframes | Host bundles only `system.*` core & platform drivers; `preset.feature.*` packages install on demand from `ZhaoJun233/bot-agent-plugins` under `OfficialPresetPolicy`; `origin === "null"` iframes isolate UIs & tokens |
| **Container Packaging** | Prebuilt `app.tar.gz` + [`Dockerfile.app`](../../Dockerfile.app) | Eliminates `dotnet publish` swap exhaustion on `1 GB` production hosts by keeping build workloads on dev/CI machines |

---

## 5. Architecture Decision Records (ADR Index)

| ID | Title | Core Decision & Protected Invariant | Reference |
| :-: | :--- | :--- | :--- |
| **0001** | Composition Root Assembly Split | Splits assembly wiring into partial domain files across 7 explicit bootstrap stages; forbids cyclic cross-module dependencies | [ADR-0001](0001-composition-root-assembly-split.md) |
| **0002** | Unified Agent Task Runtime | Centralizes all `//` & background tasks into an explicit 9-state machine; ZBA/Panel act as channel adapters only | [ADR-0002](0002-agent-task-runtime.md) |
| **0003** | Agent Task Persistence Boundaries | Persists only structural metrics and `boot_seq` in `agent_tasks`; restarts mark interrupted tasks `Unknown` instead of auto-replaying | [ADR-0003](0003-agent-task-persistence.md) |
| **0004** | Unified Memory Authorization | Replaces uncontrolled legacy profiles with revocable, destination-bound per-fact authorization verified at execution time | [ADR-0004](0004-unified-memory-authorization.md) |
| **0005** | Memory Sensitivity × Tool Egress Matrix | Coexists tiered memory and tools via fail-closed `MemorySensitivityTier` (`None`/`SameScopeProfile`/`StylePreference`/`PersonalFact`/`LegacyProfile`) × `ToolEgressClass` gating (same-scope profiles allow conservative read-only tools, L2 denies external read egress, L3 denies all) | [ADR-0005](0005-memory-tool-coexistence-taint-tiers.md) |
| **0006** | Optional Cross-Platform Identity Linking | Disabled by default; DM-only 120s HMAC mutual verification; strictly bans group KB, chat history, or RBAC privilege sharing | [ADR-0006](0006-optional-cross-platform-identity-linking.md) |
| **0007** | Write-Tool Approval Closed Loop & Plugin Capability Policy | Adds `Knowledge` write tools to `realApprovableIds`, suppresses fake confirmation replies, validates/freezes tool args pre-ticket, allows non-reserved custom plugin `FeatureKey`, retains read-only plugin tools in `Research`, and keeps the 7-value `ToolCategory` / 19-contract ABI SHA-256 unchanged until Stage 6 | [ADR-0007](0007-write-tool-approval-and-plugin-capability-policy.md) |
| **0008** | Incremental SQLite Persistence, IO Isolation, Turn Context & Reverse Shutdown | Inventories `AppDatabase.cs` (7 responsibility groups); adds `IConversationBatchRepository` incremental writes and WAL caps/checkpoints, OneBot `Channel(512, DropOldest)` with direct `echo` completion, bounded trace/SSE backpressure, immutable `TurnExecutionContext`, and 6-phase `IHostedComponent` reverse shutdown with zero ABI or assertion drift | [ADR-0008](0008-incremental-persistence-io-isolation-and-turn-context.md) |
| **0009** | Platform Trunk Inversion, `PlatformEvent` Hierarchy, Outbound Decorator Pipeline & `MessageSegment` | Inverts host/engine onto `IPlatformAdapter`/`IPlatformMessenger`/`IPlatformEventBus`, adds immutable `PlatformEvent` tree eliminating fake messages, upgrades multi-instance `IPlatformDriverContribution` across 4 platform driver packages, establishes 4-stage outbound messenger pipeline + aggregated `/readyz`, and locks Stage 5B `MessageSegment` + incremental SQLite schema evolution | [ADR-0009](0009-platform-trunk-inversion-and-message-segments.md) |
| **0010** | Unified Inbound Transport Driver & Minimal Kestrel Admission Verdict | Records Stage 4 Q3 Linux x86_64 POC verdict (`PASS_ADMIT_KESTREL`: `+8.26 MiB` RSS / `+47.5 ms` cold start) and specifies Stage 5C `IInboundHttpServer`/`IPlatformWebhookRegistry`, zero-MVC minimal `KestrelServer`, and `Dockerfile.app` `aspnet:10.0` digest transition constraints | [ADR-0010](0010-unified-inbound-transport-driver.md) |
| **0011** | Layered Plugin SPI 2.0, Staged Legacy Control-Plane Retirement, Config Shrink & `BotAgent.TestKit` | Documents boundary review for all 9 `> 1000`-line `src/` files and locks Stage 6 batches (6A Harness migration to `/zba/v1/*`, 6B legacy `/api/*` retirement + `ConfigurationStore`/`SettingsStore <= 1000` + `MaxFileLines 1591 -> 1355`, 6C 19→7 contracts `2.0.0` + SDK-distributed `BotAgent.TestKit`), preserving Q8–Q11 and Fail-Closed isolation | [ADR-0011](0011-plugin-spi-v2-legacy-retirement-and-testkit.md) |
| **0012** | Persistent Agent Session Kernel, Input Queue & SQLite Schema v16 | Retires `pi`/`Device` dead code, splits `AgentCommandService`/`ServerAgentRunner`, establishes 4 v16 SQLite tables, one-time `agent-sessions.json` import, `AgentSessionCoordinator` 5-primitive queue, non-destructive Compact/Fork, and Q8 tiered retention | [ADR-0012](0012-persistent-agent-session-kernel-and-input-queue.md) |
| **0013** | `IExecutionTarget`, Deterministic Env Snapshot, Native Tools & Tool Approval (v17) | Introduces `LocalContainerExecutionTarget` (`edit_file` / bounded async `write_stdin`) retiring `ServerAgentRunner.cs` from `FileIoAllowedFiles`, Q6 allowlisted `SKILL.md`/`AGENTS.md` + deterministic `EnvironmentSnapshot`, Q4 `AgentExecutionLoop`/`AgentModelClient` with observable JSON fallback, and Q5 v17 tool-level suspend/resume approval | [ADR-0013](0013-execution-target-env-snapshot-native-tools-and-tool-approval.md) |
| **0014** | Single-Layer Persistent Async Subagents, Authorized Search & Unified WorkConsole (v18) | Adds `agent_subagents` with `trg_agent_subagents_no_nesting`, Q7 owner-only root admission, read-only default + permanent IM `send_message` exclusion, allowlisted model check, and idempotent terminal wakeup; exposes 19 `workspace:owner`-isolated `/zba/v1/agent/sessions*` routes and unifies `WorkspaceService` history | [ADR-0014](0014-single-layer-subagents-authorized-search-and-workconsole-transcript.md) |
| **0015** | Scheduler Origin/Execution/Delivery Decoupling & Controlled Wake Endpoints (v19) | Extends `ScheduledJobRecord` with optional `OriginScopeKey`/`ExecutionSessionId`/`DeliveryTargetKey` preserving passive QQ Official guards; adds SQLite v19 `agent_wake_endpoints`/`agent_wake_batches` + `trg_agent_wake_no_subagent`, default-disabled high-entropy Bearer/HMAC triggers rejecting ZBA tokens, rate limiting/flood coalescing, and archive cascade | [ADR-0015](0015-scheduler-decoupling-and-controlled-wake-endpoints.md) |
| **0016** | POC-Gated Remote `.NET 10 NativeAOT` Execution Node (v2.4) | Disabled by default (`BOTAGENT_EXECUTION_NODES_ENABLED`); adds reflection-free single-file NativeAOT worker (outbound WS + Server Pin + one-time pairing secret + `WorkRoot` containment), 32-byte per-command memory-only Bearer tokens with immediate revocation on exit/disconnect/kill, `switch_target` with handle affinity, and POC RSS budgets (`<= 5 MiB` disabled, `<= 15 MiB` 1 online node) | [ADR-0016](0016-remote-nativeaot-execution-node.md) |
| **0017** | Legacy Naming Retirement, Startup Fail-Closed Guard & `v0.1.0` Reset | Completes 108 canonical `BOTAGENT_*` names, removes 149 retired aliases & 4 dead vars with startup Fail-Closed rejection; migrates the stored reference to `env:BOTAGENT_API_KEY` via Schema `v19 → v20`; switches logs/backups to `botagent.*`; resets dual-repo Releases/Tags/GHCR to `v0.1.0` while preserving SPI `2.0.0`, Tier B compat layers & the protected protocol container | [ADR-0017](0017-legacy-naming-retirement.md) |

### Adding a New ADR

1. Before merging cross-module dataflow, state-machine, storage-format, or security-model changes into `main`, add `docs/decisions/000N-<slug>.md`.
2. Include **Status & Components**, **Context**, **Decision & Invariants**, **Protected Semantics (and Probes/Scenarios)**, and **Explicit Non-Goals**, and update this index table.
