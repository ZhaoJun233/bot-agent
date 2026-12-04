# Bot Agent Headless

[简体中文](README.md) | English

**Headless, modular, multi-platform chat agent runtime**: `BotAgent.Headless` is the persistent backend daemon of Bot Agent (.NET 10 + minimal Kestrel). It supports QQ Private (NapCat / OneBot v11), QQ Official Open Platform, Feishu / Lark apps (WebSocket & Webhook), a local testing channel, and an isolated Personal Workspace (`workspace:owner`). The host **ships no embedded HTML pages**; management UI lives in the standalone [Vue 3 Web Console](../web/README.md) talking strictly over ZBA v1 (`/zba/v1/*`).

```text
Chat Platforms (QQ / Feishu / Local / Workspace)  ◀── Platform Trunk ──▶  BotAgent.Headless (.NET 10 / Kestrel)  ──▶  LLM APIs & MCP
                                                                                    ▲
                                                                                    │ ZBA v1 (/zba/v1/*)
                                                                       Standalone /web/ Console (Vue 3 Static)
```

- **Lightweight & Low-Memory Friendly**: Built on `mcr.microsoft.com/dotnet/aspnet:10.0` (prebuilt artifact bundle ~105 MiB; use root [`Dockerfile.app`](../../Dockerfile.app) on 1 GB RAM servers), runs non-root, and executes a clean 6-phase reverse shutdown on `SIGTERM`.
- **Decoupled Plugin Architecture (SPI 2.0)**: The host bundles only **9 `system.*` core & platform driver packages**. All **13 `preset.feature.*` feature plugins** reside in the official marketplace `ZhaoJun233/bot-agent-plugins` and install/upgrade on demand from the `/web/` Plugin Center.
- **Persistent & Isolated Storage**: Runtime state resides in `/data/botagent.db` (SQLite WAL, `user_version = 15`, fallback `qqchat.db`) with secrets stored separately in the `secrets` table under POSIX `600` file permissions. Health and metrics probes are exposed on `/healthz`, `/readyz`, `/status`, and `/metrics`.

---

## Quick Start (Docker Compose)

1. **Prepare `.env`**: Copy `.env.example` to `.env` and configure `MODEL_API_KEY` and `WHITELIST`.
2. **Launch**: Run `docker compose up -d` (for **1 GB RAM hosts**, publish `app.tar.gz` on a build machine and deploy with [`Dockerfile.app`](../../Dockerfile.app) instead—see [Linux Docker First-Run Guide](../../docs/operations/linux-docker-first-run.md)).
3. **First-time QQ Login**:
   - Recommended: sign in to the standalone `/web/` console as admin and use the platform QR card;
   - Alternatively, open NapCat WebUI (`http://<host-ip>:6099`) → **Network Configuration → Add WebSocket Client (Forward WS)** with URL `ws://qqchat:3001` and the same `ONEBOT_TOKEN` as `.env`.
4. **Verify**:
   ```bash
   curl -fsS http://127.0.0.1:8080/healthz   # 200: process alive
   curl -fsS http://127.0.0.1:8080/readyz    # 200: all enabled platform drivers connected (else 503)
   ```

> **Note**: Serve `src/web/dist` via Caddy/Nginx under `/web/` and reverse-proxy `/zba/*` to Headless. All legacy `/api/*` control routes were retired in Stage 6B (only `POST /api/webhooks/feishu` remains if Feishu webhooks are enabled).

---

## Configuration & Environment Variables

Resolution order follows **`BOTAGENT_*` > `QQCHAT_*` > `OPENAI_*`**, with `{NAME}_FILE` support for Docker secrets. Behavioral settings use environment variables as first-boot seeds only; once saved via the Web Console, SQLite becomes authoritative (see [Configuration UI Ownership](../../docs/configuration-ui-ownership.md) and root [`.env.example`](../../.env.example)).

### Core Model, Channel & Control-Plane Variables

| Variable (`BOTAGENT_*` Preferred) | Legacy Alias | Default | Notes |
| :--- | :--- | :--- | :--- |
| `BOTAGENT_DATA_DIR` | `QQCHAT_DATA_DIR` | `/data` / `./runtime` | Single-bound runtime data root |
| `BOTAGENT_API_KEY` | `QQCHAT_API_KEY`, `OPENAI_API_KEY` | Required (`_FILE` supported) | Primary LLM API key (never written to `settings.json`) |
| `BOTAGENT_BASE_URL` | `QQCHAT_BASE_URL`, `OPENAI_BASE_URL` | `https://api.openai.com/v1` | OpenAI-compatible API endpoint (hot-switchable per provider) |
| `BOTAGENT_MODEL` | `QQCHAT_MODEL`, `OPENAI_MODEL` | `gpt-4o-mini` | Default primary model identifier |
| `BOTAGENT_QQ_ONEBOT_PROTOCOL` | `QQCHAT_ONEBOT_PROTOCOL` | `ForwardWebSocket` | `ForwardWebSocket` / `ReverseWebSocket` / `Http` |
| `BOTAGENT_QQ_ONEBOT_URL` | `QQCHAT_ONEBOT_URL` | `ws://127.0.0.1:3001` | OneBot WebSocket endpoint (`ws://napcat:3001` in Compose) |
| `BOTAGENT_QQ_ONEBOT_TOKEN` | `QQCHAT_ONEBOT_TOKEN` | Empty (`_FILE` supported) | OneBot authentication token |
| `BOTAGENT_QQ_UIN` | `QQCHAT_UIN` | Empty | Bot QQ account (auto-detected after connect if empty) |
| `QQCHAT_WHITELIST` | — | Empty | **Whitelist**: empty ignores all chats; comma-separated IDs or `*` |
| `BOTAGENT_HEALTH_PORT` | `QQCHAT_HEALTH_PORT`, `HEALTH_PORT` | `18245` native / `8080` container | Kestrel HTTP listen port (`0` = disabled) |
| `BOTAGENT_HEALTH_BIND` | `QQCHAT_HEALTH_BIND` | `127.0.0.1` | Bind address (forced loopback when `QQCHAT_PANEL_PASSWORD` is unset) |
| `BOTAGENT_ZBA_TOKEN` | `QQCHAT_ZBA_TOKEN` | Empty | ZBA Admin Bearer token (required for writes; management routes fail closed `503` if unset) |
| `BOTAGENT_ZBA_READ_TOKEN` | `QQCHAT_ZBA_READ_TOKEN` | Empty | ZBA Read-Only Bearer token |
| `BOTAGENT_ZBA_ALLOW_LOOPBACK` | `QQCHAT_ZBA_ALLOW_LOOPBACK` | `0` | Set `1` for local dev tokenless loopback ZBA only |
| `BOTAGENT_PANEL_TOKEN` | `QQCHAT_PANEL_TOKEN` | Empty | Currently protects `GET /status` only |
| `BOTAGENT_VERBOSE` / `BOTAGENT_LOG_FILE` | `QQCHAT_VERBOSE` / `QQCHAT_LOG_FILE` | `1` / `1` | Verbose logging and log-file rotation (gzip every `10 MiB` or daily, 7-day retention) |
| `TZ` | — | `Asia/Shanghai` | Container/runtime timezone (used in message timestamps and `[现在的时间]` prompt context) |

> **Note**: Detailed knobs for vision URL caching/re-signing, `ReplyPacing`, stickers, pokes, cloud TTS voices, web search, and `//` server agent loops are configured via `/web/` or seeded from root `.env.example`; the 13 feature plugins manage their declarative settings via `ZBA /zba/v1/plugins/{id}/settings`.

### Local Testing Channel & Platform Policies

- Every platform (QQ Private, QQ Official, Feishu, Local Channel) exposes dedicated "Platform Enabled" and "Chat Enabled" switches plus isolated rosters in the `/web/` Message Platforms view.
- **Local Channel (`local:<id>`)**: Enable it in `/web/`, add virtual IDs to its allowlist, then inject synthetic messages via `POST /zba/v1/ops/local/message`. Replies enter the in-memory outbox (`GET /zba/v1/ops/local`) after traversing the full pacing, quota, and memory-taint pipeline. An empty allowlist returns `403 local_channel_disabled`.

---

## Data Directory & Key Invariants

| Path | Contents & Invariants |
| :--- | :--- |
| `data/botagent.db` (fallback `qqchat.db`) | SQLite WAL database (`user_version = 15`, mode `600`) storing settings, conversations, messages (including Stage 5B `segments_json`), profiles, `agent_tasks`, `own_messages_scoped`, `token_usage`, and `secrets` |
| `data/plugins/` | Installed marketplace & community plugins, SHA-256 package cache, bounded operation receipts (`operations.json`), and hot-reload history |
| `data/feishu-ids-v2.json` | Persisted Feishu native ID alias map (back up together with `botagent.db`) |
| `data/legacy-json/` | Archived legacy JSON files preserved read-only after first-boot import |
| `logs/qqchat.log` | Runtime log file (auto-rotates via gzip at `10 MiB` or daily, keeping 7 days) |

- **Backups**: Use `POST /zba/v1/ops/backup` (`VACUUM INTO`) or the daily scheduler (retains 3 copies). Cross-version upgrades/rollbacks require backing up **both** `data/botagent.db` and `data/plugins/`; see the [Rollback Playbook](../../docs/operations/rollback-playbook.md).
- **Write-Tool Human Approval (ADR-0007)**: When enabled, non-read-only tool calls issue single-use group/chat confirmation tickets with frozen arguments verified server-side before execution.

---

## Running Natively with .NET

```bash
# 1. Build and inspect CLI options
dotnet build src/BotAgent.Headless/BotAgent.Headless.csproj -c Release
dotnet run --project src/BotAgent.Headless -- --help

# 2. Native run (Reverse WS example)
BOTAGENT_API_KEY=sk-test-replace \
BOTAGENT_QQ_ONEBOT_PROTOCOL=ReverseWebSocket \
BOTAGENT_QQ_ONEBOT_URL=http://0.0.0.0:3001 \
BOTAGENT_QQ_ONEBOT_TOKEN=replace-with-token \
dotnet run --project src/BotAgent.Headless -c Release
```

---

## Health Probes, Read-Only CLI & Privacy-Safe Triage

- **Host Probes & Metrics**: `GET /healthz` (liveness), `GET /readyz` (all enabled drivers ready), `GET /metrics` (Prometheus metrics), and `GET /status` (credential-guarded summary). All 95 management routes live under `/zba/v1/*` with live OpenAPI at `GET /zba/v1/openapi.json` (see [API Surface Map](../../docs/api-surface.md)).
- **Read-Only ZBA CLI**: Prints safe JSON projections without starting the host or opening SQLite:
  ```bash
  BOTAGENT_ZBA_URL=http://127.0.0.1:18245/zba/v1 BOTAGENT_ZBA_READ_TOKEN=... \
    dotnet src/BotAgent.Headless/bin/Release/net10.0/BotAgent.Headless.dll --status
  # Also supported: --capabilities, --tasks, --events --after 0, --zba-meta
  ```
- **Privacy Redline for Logs**: Never print raw `docker logs` or `qqchat.log` tails on live deployments! Filter error keywords and mask CJK text via [`tools/mask-cjk.py`](../../tools/mask-cjk.py):
  ```bash
  grep -aE 'ERROR|Exception|Unhandled|Traceback' runtime/logs/qqchat.log | tail -30 | python3 tools/mask-cjk.py
  ```

---

## Synthetic Tests

All tests use isolated synthetic fixtures (mock LLM + mock protocol clients):

```bash
# Always rebuild Headless first; building the harness alone leaves old Headless binaries
dotnet build src/BotAgent.Headless/BotAgent.Headless.csproj -c Release -t:Rebuild
dotnet build tests/BotAgent.IntegrationHarness/BotAgent.IntegrationHarness.csproj -c Release

# Run all 88 registered scenarios (s1–s166), or filter with BOTAGENT_IT_ONLY (e.g. s1,s36,s54)
dotnet tests/BotAgent.IntegrationHarness/bin/Release/net10.0/BotAgent.IntegrationHarness.dll
```

The repository also includes **40 white-box probes and eval projects** (`ArchitectureProbe`, `SafetyProbe`, `EngineProbe`, `ZbaProbe`, etc.); see [`CONTRIBUTING.en.md`](../../CONTRIBUTING.en.md) for the complete matrix.

## License

Licensed under the [MIT License](../../LICENSE). Third-party protocol clients such as NapCat remain governed by their own licenses.
