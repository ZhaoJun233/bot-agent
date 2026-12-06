# Bot Agent

English | [简体中文](README.md)

[![.NET](https://img.shields.io/badge/.NET-10.0-blue.svg)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/Platform-Linux%20(Ubuntu%20%7C%20Debian%20%7C%20CentOS%20%7C%20Arch)%20%7C%20Docker-green.svg)](#quick-start)
[![Protocol](https://img.shields.io/badge/Protocol-OneBot%20v11%20%7C%20QQ%20Official%20%7C%20Feishu-purple.svg)](#system-architecture)
[![License](https://img.shields.io/badge/License-MIT-orange.svg)](LICENSE)

Bot Agent is a headless, modular, pluggable multi-chat-platform Agent daemon built for Linux (.NET 10 + minimal Kestrel). It supports QQ Private ([NapCat](https://github.com/NapNeko/NapCatQQ) / OneBot v11), QQ Official Open Platform, Feishu / Lark apps (WebSocket & declarative Webhook), a local playground channel, and an isolated Personal Workspace (`workspace:owner`). Paired with OpenAI / Anthropic / Gemini compatible LLMs and MCP tools, it delivers autonomous speaking judgment, governed memory, lifelike replies, and a standalone Vue 3 Web Console (`/web/`).

---

> [!CAUTION]
> ### Account Safety and Risk Control Warning
>
> 1. **Avoid Mobile or Volatile Egress**: Do NOT run protocol clients on Android phones, Termux, or switching cellular networks—high-frequency API calls frequently trigger platform bans or account freezes.
> 2. **Use Stable Hosting**: Deploy on cloud VPS instances, dedicated Linux mini-PCs with stable broadband IPs, or trusted data center networks.
> 3. **Isolate Production Accounts**: Never bind primary personal or work accounts as bot endpoints; use dedicated test accounts or prefer the [QQ Official Open Platform](#qq-official-open-platform-optional) channel.

---

## System Architecture

```text
  Chat Platforms                    BotAgent.Headless (.NET 10 / Kestrel)
┌────────────────────┐  OneBot WS  ┌───────────────────────────────────────────────┐
│ NapCat / OneBot    │◀───────────▶│ • Platform Trunk (IPlatformEvent / 4-Layer)   │
├────────────────────┤  Open API   │ • 3-Layer Config & ConversationProfile        │
│ QQ Official API    │◀───────────▶│ • Reply Pacing & Tiered Memory Matrix         │
├────────────────────┤ WS/Webhook  │ • Agent Task Runtime / RBAC / Tool Approvals  │
│ Feishu / Lark      │◀───────────▶│ • 9 Bundled system.* Pkgs + 7 SPI 2.0 Contracts│
└────────────────────┘             └───────────────────────┬───────────────────────┘
                                                           │ ZBA v1 (/zba/v1/*)
  Models, Tools & Console                                  ▼
┌────────────────────┐             ┌───────────────────────────────────────────────┐
│ LLMs & MCP Servers │◀───────────▶│ Standalone Vue 3 Console (/web/, 9 Nav Views) │
│ 13 Market Plugins  │             │ + BotAgent.TestKit Plugin Verification Suite  │
└────────────────────┘             └───────────────────────────────────────────────┘
```

---

## Key Capabilities

- **Judgment & Reply Pacing**: [`Reply Pacing`](docs/reply-pacing.md) coordinates group interjection probability, post-reply cooldowns, continuation quiet windows, and `SuitabilityThreshold`, paired with narration tagging, expiring vision URL re-signing, reply quoting, sentence splitting, and cloud TTS.
- **Governed Memory & Taint Matrix**: [ADR-0004](docs/decisions/0004-unified-memory-authorization.md) and [ADR-0005](docs/decisions/0005-memory-tool-coexistence-taint-tiers.md) enforce per-fact, per-version, destination-bound authorization and a fail-closed `MemorySensitivityTier` × `ToolEgressClass` matrix, alongside isolated per-scope BM25 knowledge bases.
- **Plugin SPI 2.0 & Marketplace Split**: The host bundles only **9 `system.*` core & platform packages** (4 drivers + 5 system capabilities) backed by **7 SPI `2.0.0` contract projects** and **`BotAgent.TestKit`**. All **13 `preset.feature.*` plugins** (`scheduler`, `personal-todo`, `knowledge`, `websearch`, `voice`, `stickers`, `token-quota`, etc.) live in the official marketplace [`ZhaoJun233/bot-agent-plugins`](https://github.com/ZhaoJun233/bot-agent-plugins); fresh hosts ship with 0 pre-installed feature plugins and zero automatic startup downloads while preserving hot install/upgrade and legacy compatibility.
- **Standalone Web Console & Security**: The Vue 3 SPA at `/web/` (`src/web`, 3 groups / 9 views: Overview, Personal Workspace, Model Providers, Message Platforms, Plugin Center, System Config, Agent Tasks, Traces & Cache, Runtime Logs) talks exclusively over ZBA v1 (`/zba/v1/*`; legacy `/api/*` control routes are retired), keeps Bearer tokens memory-only, and renders plugin UIs in `origin === "null"` sandboxed iframes.
- **Persistent Agent Kernel & Controlled Execution ([ADR-0012](docs/decisions/0012-persistent-agent-session-kernel-and-input-queue.md)–[0016](docs/decisions/0016-remote-nativeaot-execution-node.md))**: SQLite `v16–v19` persistent Agent Session kernel & multi-kind input queue, `IExecutionTarget` with deterministic `EnvironmentSnapshot` and tool-level suspend/resume approvals, single-layer persistent async subagents with unified WorkConsole Transcript UI, scheduler origin/execution/delivery decoupling with default-disabled controlled Wake endpoints, and opt-in `.NET 10 NativeAOT` remote Execution Node support.

---

## Quick Start

### Prerequisites

| Component | Local Dev / Build Machine | Production Runtime | Purpose |
| :--- | :--- | :--- | :--- |
| **.NET** | .NET 10.0 SDK | Bundled in Docker image / .NET 10 Runtime | Build & run `BotAgent.slnx` and `BotAgent.Headless` |
| **Node.js** | `22.22.2+` / `24.15.0+` / `26+` | Not required | Build & test `src/web` static frontend assets |
| **Python** | Python 3.12+ | Local tooling only | Packaging, privacy audits, and `mask-cjk.py` |
| **Container / Client** | Docker (optional) | Docker Compose + Caddy/Nginx + [NapCat](https://github.com/NapNeko/NapCatQQ) | Container orchestration, `/web/` proxy & QQ Private |

### Three Ways to Run

1. **Local Decoupled Development**:
   ```bash
   dotnet build BotAgent.slnx -c Release
   cp .env.example .env
   dotnet run --project src/BotAgent.Headless/BotAgent.Headless.csproj -c Release   # Listens on 127.0.0.1:18245
   cd src/web && npm ci && npm run dev                                            # Vite proxies /zba to backend
   ```
   For static production assets, run `npm run build` inside `src/web` (`src/web/dist`); see [`src/web/README.md`](src/web/README.md).

2. **Native Linux Scripts**:
   ```bash
   cp .env.example .env && ./start.sh   # Also provides ./start.sh -f, ./status.sh, ./stop.sh
   ```
   Verify readiness at `http://127.0.0.1:18245/healthz` (default container port is `8080`).

3. **Docker Compose & 1 GB Low-Memory Artifact Image**:
   - Standard Compose: `cp .env.example .env && docker compose up -d` (never overwrite a customized live `docker-compose.yml` with the repo template).
   - **Recommended for 1 GB Hosts**: Publish `linux-x64` (`app.tar.gz`) locally and build the runtime image on the server via [`Dockerfile.app`](Dockerfile.app) (`aspnet:10.0`) so `dotnet publish` never exhausts swap. See [Linux Docker First-Run Guide](docs/operations/linux-docker-first-run.md) and [Rollback Playbook](docs/operations/rollback-playbook.md).

---

## Configuration Reference

Configuration uses a **three-layer ownership model** (see [`.env.example`](.env.example) and [`src/BotAgent.Headless/README.en.md`](src/BotAgent.Headless/README.en.md) for the full 200+ key reference):

1. **Compose Layer (`.env`)**: Only substitutes `${VAR}` inside `docker-compose.yml`; add variables to `environment:` to pass them into the container.
2. **Host Environment (`BOTAGENT_*` canonical, `QQCHAT_*` / `OPENAI_*` fallback)**: Supports `{NAME}_FILE` for Docker secrets; secrets, ports, and endpoints always win at startup.
3. **Database Source of Truth (`data/botagent.db`, fallback `qqchat.db`)**: Behavioral settings are seeded from environment variables on first boot only; once saved via the console, SQLite owns them.

### Core Startup & Auth Environment Variables

| Canonical Key (Preferred) | Legacy Alias | Default / Notes |
| :--- | :--- | :--- |
| `BOTAGENT_DATA_DIR` | `QQCHAT_DATA_DIR` | `./runtime` or `/data`; single-bound runtime data root |
| `BOTAGENT_API_KEY` | `QQCHAT_API_KEY`, `OPENAI_API_KEY` | Required; primary LLM API key (supports `_FILE`, never saved to `settings`) |
| `BOTAGENT_BASE_URL` | `QQCHAT_BASE_URL`, `OPENAI_BASE_URL` | `https://api.openai.com/v1`; OpenAI-compatible API endpoint |
| `BOTAGENT_MODEL` | `QQCHAT_MODEL`, `OPENAI_MODEL` | `gpt-4o-mini`; primary model name |
| `BOTAGENT_QQ_ONEBOT_PROTOCOL` | `QQCHAT_ONEBOT_PROTOCOL` | `ForwardWebSocket` / `ReverseWebSocket` |
| `BOTAGENT_QQ_ONEBOT_URL` | `QQCHAT_ONEBOT_URL` | `ws://127.0.0.1:3001`; OneBot WebSocket endpoint |
| `BOTAGENT_QQ_ONEBOT_TOKEN` | `QQCHAT_ONEBOT_TOKEN` | OneBot access token (supports `_FILE`) |
| `BOTAGENT_HEALTH_PORT` / `BOTAGENT_HEALTH_BIND` | `QQCHAT_HEALTH_PORT`, `HEALTH_PORT` / `QQCHAT_HEALTH_BIND` | `18245` native (`8080` container) / `127.0.0.1` (forced loopback without auth) |
| `BOTAGENT_ZBA_TOKEN` / `BOTAGENT_ZBA_READ_TOKEN` | `QQCHAT_ZBA_TOKEN` / `QQCHAT_ZBA_READ_TOKEN` | ZBA Admin & Read Bearer tokens (management endpoints fail closed `503` when unset) |
| `BOTAGENT_ZBA_ALLOW_LOOPBACK` / `BOTAGENT_ZBA_URL` | `QQCHAT_ZBA_ALLOW_LOOPBACK` / — | Set `1` for local dev tokenless loopback ZBA; CLI target base URL |
| `BOTAGENT_FEISHU` / `BOTAGENT_FEISHU_APP_ID` / `BOTAGENT_FEISHU_APP_SECRET` | `QQCHAT_FEISHU` | Feishu channel toggle, AppId, and AppSecret (supports `_FILE`) |
| `TZ` | — | Host local or `Asia/Shanghai` |

> [!NOTE]
> All legacy `/api/*` management endpoints are retired. `BOTAGENT_PANEL_TOKEN` now protects only `GET /status`, and `QQCHAT_PANEL_PASSWORD` only governs whether non-loopback binding and `/status` access are permitted.

### QQ Official Open Platform (Optional)

Strictly isolated from private QQ (`official:` conversation key prefix and separate ledger): `BOTAGENT_OFFICIAL` (`QQCHAT_OFFICIAL`, `1` to enable), `QQCHAT_OFFICIAL_APP_ID`, and `BOTAGENT_OFFICIAL_APP_SECRET` (`QQCHAT_OFFICIAL_APP_SECRET`, environment-only).

---

## Reverse Proxy and TLS

`BotAgent.Headless` serves **plain HTTP over minimal Kestrel** and never terminates TLS. Use Caddy or Nginx for HTTPS termination and `/web/` static assets, ensuring missing `/web/assets/*` files return `404` rather than cached `200` HTML. Generate local dev self-signed certs with `./tools/gencert.sh [domain] [ip]`.

---

## Documentation Hub

| Document | Scope |
| :--- | :--- |
| [Documentation Hub (`/docs`)](docs/index.en.md) | Central index for domain, storage, architecture, ADRs, operations, and glossary |
| [Core Business Rules](docs/domain/core-business-rules.en.md) | 5-channel trust boundaries, 3-layer config & Profile resolution, pacing, taint matrix & task state machine |
| [Database Design](docs/storage/database-design.en.md) | SQLite WAL config, Schema v1–v19, ER diagram, 40 physical tables (`v16–v19` Agent/Wake tables) & isolated `meta` JSON ledgers |
| [API Surface Map](docs/api-surface.md) | Complete ZBA v1 contract (125 route entries) + 8 non-ZBA host endpoints |
| [Engineering Standards & ADR Index](docs/decisions/engineering-standards-and-adr.en.md) | Repo layout, `ArchitectureProbe` ratchets, CI/release workflow, trade-offs & **ADR 0001–0016** |
| [Operations Runbook](docs/operations/runbook.en.md) | Observability metrics, masked log triage (`mask-cjk.py`), troubleshooting table & rollback workflow |
| [Glossary](docs/glossary.md) | Canonical terms, security invariants, ZBA, SPI 2.0, and `BotAgent.TestKit` |
| [Contributing](CONTRIBUTING.en.md) · [Security](SECURITY.en.md) · [Changelog](CHANGELOG.md) | PR rules, full probe/harness matrix, threat model, and release history |

---

## Testing and Quality Assurance

Clear residual env vars before running synthetic tests; for common startup failures see the [Operations Runbook](docs/operations/runbook.en.md), and for the full probe/CI matrix see [`CONTRIBUTING.en.md`](CONTRIBUTING.en.md) and [`.github/workflows/ci.yml`](.github/workflows/ci.yml):

```bash
# 1. Rebuild Headless before running IntegrationHarness after src/ changes
dotnet build src/BotAgent.Headless/BotAgent.Headless.csproj -c Release -t:Rebuild

# 2. Build solution and run core architecture & safety probes (41 probes/evals total)
dotnet build BotAgent.slnx -c Release
dotnet tests/BotAgent.ArchitectureProbe/bin/Release/net10.0/BotAgent.ArchitectureProbe.dll
dotnet tests/BotAgent.SafetyProbe/bin/Release/net10.0/BotAgent.SafetyProbe.dll
dotnet tests/BotAgent.ZbaProbe/bin/Release/net10.0/BotAgent.ZbaProbe.dll

# 3. Run the synthetic integration suite (99 unique registered scenarios / 101 registrations across s1–s178)
dotnet tests/BotAgent.IntegrationHarness/bin/Release/net10.0/BotAgent.IntegrationHarness.dll

# 4. Run frontend typecheck, unit tests, and Playwright E2E
cd src/web && npm run typecheck && npm run test:unit && npm run test:e2e -- --project=chromium
```

---

## License

Licensed under the [MIT License](LICENSE). Third-party protocol clients (such as NapCat) remain governed by their own licenses and platform terms.
