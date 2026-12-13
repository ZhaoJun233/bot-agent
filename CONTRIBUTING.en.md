# Contributing

English | [简体中文](CONTRIBUTING.md)

This repository is a privacy-filtered public mirror of Bot Agent. **Never** include production chat transcripts, member records, raw protocol payloads, unmasked logs, credentials, or live screenshots in test fixtures or issues—use synthetic data only. Report suspected leaks privately per [SECURITY.en.md](SECURITY.en.md).

---

## Branches & Review Workflow

- Branch off `dev` using short-lived `feat/*`, `fix/*`, or `docs/*` branches.
- Open focused PRs targeting `dev` with behavior summary, risks, test evidence, migration, and rollback notes. `Zhaodev` does not accept external contributions, and `main` only receives reviewed PRs promoted from `dev` with all required checks green (never bypass checks or force-push `main`).
- Follow Conventional Commits (e.g., `fix(persistence): reuse settings read for presence check`), keeping one logical concern per commit.

---

## Local Verification

Requires **.NET 10 SDK**, **Node.js `22.22.2+` (or `24.15.0+` / `26+`)**, and **Python 3.12+**. On Windows, run commands in PowerShell 7 (`pwsh`) and check `$LASTEXITCODE` after each native command. Always clear `BOTAGENT_*`, `QQCHAT_*`, `OPENAI_*`, `MINIMAX_*`, `TTS_*`, `HARNESS_*`, and `HEALTH_PORT` in isolated synthetic test shells, and give data-dependent probes fresh synthetic temporary directories.

```sh
# Market probes, Harness and E2E use synthetic manifests derived from pinned builds, never published packages.
export BOTAGENT_OFFICIAL_RELEASES_ROOT="$(mktemp -d)/synthetic-releases"
python tests/fixtures/prepare-official-test-releases.py ../bot-agent-plugins/artifacts/official-releases "$BOTAGENT_OFFICIAL_RELEASES_ROOT"

# 1. Build entire solution (Core/Engine/Platforms/Model/Storage/Mcp/Panel/Headless + 7 contracts + 9 system pkgs + TestKit + tests)
dotnet build BotAgent.slnx -c Release
dotnet build src/BotAgent.Headless/BotAgent.Headless.csproj -c Release -t:Rebuild

# 2. Architecture ratchets and core probes (see .github/workflows/ci.yml for all 41 verify probe units: 4 solo + 37 parallel)
dotnet tests/BotAgent.ArchitectureProbe/bin/Release/net10.0/BotAgent.ArchitectureProbe.dll
dotnet tests/BotAgent.ArchitectureProbe/bin/Release/net10.0/BotAgent.ArchitectureProbe.dll --versions
dotnet tests/BotAgent.EngineProbe/bin/Release/net10.0/BotAgent.EngineProbe.dll
dotnet tests/BotAgent.ExecutionNodeProbe/bin/Release/net10.0/BotAgent.ExecutionNodeProbe.dll
dotnet tests/BotAgent.SafetyProbe/bin/Release/net10.0/BotAgent.SafetyProbe.dll
dotnet tests/BotAgent.ZbaProbe/bin/Release/net10.0/BotAgent.ZbaProbe.dll
dotnet tests/BotAgent.McpProbe/bin/Release/net10.0/BotAgent.McpProbe.dll
dotnet tests/BotAgent.PluginPackageProbe/bin/Release/net10.0/BotAgent.PluginPackageProbe.dll
dotnet tests/BotAgent.PluginMarketProbe/bin/Release/net10.0/BotAgent.PluginMarketProbe.dll
dotnet tests/BotAgent.ConfigurationProbe/bin/Release/net10.0/BotAgent.ConfigurationProbe.dll
dotnet tests/BotAgent.ReviewRemediationProbe/bin/Release/net10.0/BotAgent.ReviewRemediationProbe.dll
dotnet tests/BotAgent.OfficialIdentityProbe/bin/Release/net10.0/BotAgent.OfficialIdentityProbe.dll
dotnet tests/BotAgent.SchedulerProbe/bin/Release/net10.0/BotAgent.SchedulerProbe.dll
dotnet tests/BotAgent.UnifiedMemoryProbe/bin/Release/net10.0/BotAgent.UnifiedMemoryProbe.dll
dotnet tests/BotAgent.PipelineEval/bin/Release/net10.0/BotAgent.PipelineEval.dll

# 3. Python ops/CD/migration unit suites
python tests/BotAgent.ServerFilesProbe/test_server_files.py
python tests/BotAgent.ServerFilesProbe/test_cd_pipeline.py
python tests/BotAgent.ServerFilesProbe/test_conversation_key_migration.py

# 4. Frontend typecheck, unit tests, and Playwright E2E (src/web)
(cd src/web && npm run typecheck && npm run test:unit)
(cd src/web && npm run test:e2e -- --project=chromium)

# 5. Process-level synthetic integration suite (100 unique scenario tags / 101 registrations across S1–S179)
dotnet tests/BotAgent.IntegrationHarness/bin/Release/net10.0/BotAgent.IntegrationHarness.dll
```

### Verification Discipline & Scope Boundaries

- **Always Rebuild Headless Before Harness Runs**: `BotAgent.IntegrationHarness` launches a real host process. Set `BOTAGENT_HEADLESS_DLL` to this checkout's rebuilt Release `BotAgent.Headless.dll`. To select scenarios, set `BOTAGENT_IT_ONLY` (e.g. `s1,s36,s54`). Verify both exit code `0` and a nonzero assertion count.
- **Integration scenarios and CI matrix**: The harness covers **100 unique tags across S1–S179 (101 registrations because S4 runs two functions)**. These include `S42` official channel loopback mocks, `S52` platform policies, `S53` MCP allowlist, `S54/S55` ZBA and event resync, `S56–S64` reply invariants, `S153–S166` memory/SPI 2.0/Kestrel/compat regressions, `S167–S178` Phase A–E Agent kernel/tool-approval/subagent/Wake/execution-node regressions, and `S179` streaming and directory probes. In [`.github/workflows/ci.yml`](.github/workflows/ci.yml), **`verify` (4 solo and 37 parallel probe units) and the 3 `integration` slices (`Core & Chat`, `Media & Tools`, `Governance & Multi-Platform`, with 24/23/53 tags respectively) run in parallel**. The `verify-ci-gate` job in `cd.yml` requires all **13 execution jobs** to succeed.
- **Synthetic Coverage Limits**: Local directed runs do not replace the full GitHub CI matrix, and green synthetic tests (including `ZbaProbe`, fake gateways, `TestKit`, and E2E) do not prove real Open Platform credentials, Caddy/Cloudflare public proxies, or live production interoperability.
- **Repo-Wide NuGet Audit Gate**: [`Directory.Build.props`](Directory.Build.props) enables `<NuGetAudit>true</NuGetAudit>`, `<NuGetAuditMode>all</NuGetAuditMode>`, and `<NuGetAuditLevel>high</NuGetAuditLevel>`, treating `NU1903`/`NU1904` as build errors across all projects.

---

## ZBA Control Plane, Kestrel & `BotAgent.TestKit`

- **Minimal Kestrel & ZBA v1**: `BotAgent.Headless` runs minimal Kestrel (`KestrelInboundHttpServer`, zero MVC/Razor) serving 8 non-ZBA host endpoints (`/favicon.ico`, `/healthz`, `/readyz`, `/status`, `/metrics`, declarative `/api/webhooks/feishu`, and opt-in execution-node endpoints `/ws/execution-nodes`, `/execution-nodes/v1/callback`) plus the 125-route ZBA v1 surface from `src/BotAgent.Panel` (`GET /zba/v1/openapi.json`). All legacy `/api/*` control endpoints and embedded `wwwroot/` pages are removed; when `BOTAGENT_ZBA_TOKEN` / `BOTAGENT_ZBA_READ_TOKEN` are unset, all management endpoints fail closed (`503`) except anonymous `/zba/v1/health`.
- **Read-Only CLI**: Inspect safe server projections without starting a host or opening SQLite:
  ```sh
  BOTAGENT_ZBA_URL=http://127.0.0.1:18245/zba/v1 BOTAGENT_ZBA_READ_TOKEN=... \
    dotnet src/BotAgent.Headless/bin/Release/net10.0/BotAgent.Headless.dll --status
  # Also supported: --capabilities, --tasks, --events --after 0, --zba-meta
  ```
- **SPI 2.0 & `BotAgent.TestKit`**: The host exposes 7 `contracts/*` assemblies (`2.0.0`) and ships [`src/BotAgent.TestKit`](src/BotAgent.TestKit/TestKitHarness.cs) (`botagent-vX.Y.Z-plugin-sdk.tar.gz`) so marketplace/community plugins can test command dispatch, turn context/delivery contributors, delayed scheduling, isolated storage, and deterministic `FakeClock` runs without hosting dependencies.

---

## Container Builds & Desensitized Publishing

- **Source Image vs Artifact Image**: `src/BotAgent.Headless/Dockerfile` expects a clean tracked source context free of local runtime data/secrets; 1 GB production hosts must build `linux-x64` locally and deploy via [`Dockerfile.app`](Dockerfile.app) (`aspnet:10.0`).
- **Two-Gate Public Mirror Sync**: Public snapshots export via `git archive HEAD`, pass blacklist + category regex audits, fast-forward to `dev`, and pass a post-push remote re-clone scan. Never bypass audits or publish uncommitted trees.

---

## Large Files & Refactoring PRs

- Architectural boundaries, method ceilings (`LongestMethodAnywhere <= 193`), and file ratchets (`MaxFileLines <= 1355`) live in [`tests/BotAgent.ArchitectureProbe/Baseline.cs`](tests/BotAgent.ArchitectureProbe/Baseline.cs) (see [Engineering Standards & ADR Index](docs/decisions/engineering-standards-and-adr.en.md)). Files over 1000 lines require boundary review before modification; mechanical `partial class` splits and upward ratchet edits are prohibited.
- **Refactoring PR Requirement**: Attach before/after comparisons for the same `IntegrationHarness` scenarios (see [`.github/PULL_REQUEST_TEMPLATE.md`](.github/PULL_REQUEST_TEMPLATE.md)) and **never relax or alter existing test assertions in a refactoring PR**.
