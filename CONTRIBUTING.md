# 贡献指南

[English](CONTRIBUTING.en.md) | 简体中文

这个仓库是经过**隐私脱敏过滤**的 Bot Agent 公开镜像。**严禁**将生产会话正文、成员档案、协议原始报文、真实日志片段、凭据或截图用于测试夹具与 issue 附件，统一使用合成数据。发现怀疑密钥或隐私暴露时，请通过 [SECURITY.md](SECURITY.md) 私下联系维护者。

---

## 分支与评审流程

- 从 `dev` 切出短生命周期分支（`feat/*`、`fix/*`、`docs/*`）。
- 向 `dev` 提交聚焦单一问题的 PR，写明变更、风险、验证、迁移与回滚方案；`Zhaodev` 仅作内部集成分支不收 PR，`main` 仅接受来自 `dev` 且经评审及全检查绿灯的 PR（严禁绕过必需检查或强推 `main`）。
- 提交遵循 Conventional Commits（例如 `fix(persistence): reuse settings read for presence check`），禁止把无关改动混入同一提交。

---

## 本地验证

需要 **.NET 10 SDK**、**Node.js `22.22.2+`（或 `24.15.0+` / `26+`）** 与 **Python 3.12+**。Windows 下建议使用 PowerShell 7（`pwsh`）并在每条原生命令后检查 `$LASTEXITCODE`。运行合成测试前，先在隔离进程清空 `BOTAGENT_*`、`QQCHAT_*`、`OPENAI_*`、`MINIMAX_*`、`TTS_*`、`HARNESS_*`、`HEALTH_PORT`；依赖数据的探针必须使用全新合成临时目录。

```sh
# 市场探针、Harness、E2E：用已构建的固定版本插件生成仅限测试的清单，输出须是新的临时目录。
export BOTAGENT_OFFICIAL_RELEASES_ROOT="$(mktemp -d)/synthetic-releases"
python tests/fixtures/prepare-official-test-releases.py ../bot-agent-plugins/artifacts/official-releases "$BOTAGENT_OFFICIAL_RELEASES_ROOT"

# 1. 全仓构建（含 ArchitectureProbe、TestKit、9 个系统包与 7 个 SPI 2.0 契约工程）
dotnet build BotAgent.slnx -c Release
dotnet build src/BotAgent.Headless/BotAgent.Headless.csproj -c Release -t:Rebuild

# 2. 架构棘轮与核心探针（按改动面增跑其余白盒探针；.github/workflows/ci.yml 共 41 个 verify 探针单元：4 个独跑 + 37 个并行）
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

# 3. Python 运维/CD/迁移回归测试
python tests/BotAgent.ServerFilesProbe/test_server_files.py
python tests/BotAgent.ServerFilesProbe/test_cd_pipeline.py
python tests/BotAgent.ServerFilesProbe/test_conversation_key_migration.py

# 4. 前端静态检查、单测与 E2E（src/web）
(cd src/web && npm run typecheck && npm run test:unit)
(cd src/web && npm run test:e2e -- --project=chromium)

# 5. 进程级集成测试（100 个独立场景标签 / 101 项注册，S1–S179）
dotnet tests/BotAgent.IntegrationHarness/bin/Release/net10.0/BotAgent.IntegrationHarness.dll
```

### 验证纪律与覆盖边界

- **重建 Headless 后再跑 Harness**：`BotAgent.IntegrationHarness` 会拉起真实宿主子进程；只编 Harness 不会重编宿主。在 `pwsh` 中设 `BOTAGENT_HEADLESS_DLL` 指向本工作树刚重编的 `BotAgent.Headless.dll`。按需设 `BOTAGENT_IT_ONLY`（例如 `s1,s36,s54`）；退出码为 `0` **且**实际执行的断言数大于 `0` 才算通过。
- **集成场景与 CI 矩阵**：合成套件覆盖 `S1–S179` 中的 **100 个独立场景标签（101 项注册，S4 注册两个函数）**，包括 `S42` 官方通道回环 mock、`S52` 平台策略、`S53` MCP、`S54/S55` ZBA 控制面与事件恢复、`S56–S64` 不变量、`S153–S166` 记忆/SPI 2.0/Kestrel/插件兼容、`S167–S178` Phase A–E Agent 会话内核/工具审批/子代理/Wake/远端执行节点，以及 `S179` 流式输出和目录探测。在 [`.github/workflows/ci.yml`](.github/workflows/ci.yml) 中，**`verify`（41 个探针单元：4 个独跑 + 37 个并行）与 `integration`（`Core & Chat` / `Media & Tools` / `Governance & Multi-Platform`，分别 24/23/53 个标签）并行执行**。`cd.yml` 的 `verify-ci-gate` 要求 **13 个执行 Job** 全部成功。
- **本地合成不等于真实环境全绿**：本地定向跑不能代替远程 CI 矩阵；所有集成/探针（包含 `ZbaProbe`、官方通道、`TestKit` 与 Web E2E）均基于合成夹具与本地 mock，不证明真实开放平台凭据、公网 Caddy/Cloudflare 反代或线上机器环境互通。
- **传递性 NuGet 审计门**：[`Directory.Build.props`](Directory.Build.props) 为全仓开启 `<NuGetAudit>true</NuGetAudit>` / `<NuGetAuditMode>all</NuGetAuditMode>` / `<NuGetAuditLevel>high</NuGetAuditLevel>`，将 `NU1903` / `NU1904` 视作编译错误。

---

## ZBA 控制面、Kestrel 与 `BotAgent.TestKit`

- **精简 Kestrel 与 ZBA v1**：`BotAgent.Headless` 使用精简 Kestrel（`KestrelInboundHttpServer`，零 MVC/Razor）承载 8 条非 ZBA 宿主端点（`/favicon.ico`、`/healthz`、`/readyz`、`/status`、`/metrics`、声明式 `/api/webhooks/feishu` 及启用时的远端执行节点入口 `/ws/execution-nodes`、`/execution-nodes/v1/callback`）与 `src/BotAgent.Panel` 提供的 ZBA v1 契约（125 条路由，运行时 OpenAPI 真源位于 `GET /zba/v1/openapi.json`）。旧 `/api/*` 控制面及 `wwwroot/` 内嵌前端均已彻底移除；Bearer 令牌（`BOTAGENT_ZBA_TOKEN` / `BOTAGENT_ZBA_READ_TOKEN`）缺失时所有管理端点 Fail-Closed 返回 `503`（仅 `/zba/v1/health` 保持匿名可读）。
- **只读 CLI**：无需浏览器或启动本地数据库，可直接验证宿主只读视图：
  ```sh
  BOTAGENT_ZBA_URL=http://127.0.0.1:18245/zba/v1 BOTAGENT_ZBA_READ_TOKEN=... \
    dotnet src/BotAgent.Headless/bin/Release/net10.0/BotAgent.Headless.dll --status
  # 其他参数：--capabilities、--tasks、--events --after 0、--zba-meta
  ```
- **SPI 2.0 与 `BotAgent.TestKit`**：宿主向官方与社区插件暴露 7 个 `contracts/*` 契约工程（`2.0.0`）以及随 Release 分发的 [`src/BotAgent.TestKit`](src/BotAgent.TestKit/TestKitHarness.cs)（`botagent-vX.Y.Z-plugin-sdk.tar.gz`），插件作者可在零真机环境中测试入站命令分发、轮次上下文贡献者、发送阻断、延迟调度、沙箱存储与确定性 `FakeClock`。

---

## 容器发布与脱敏同步

- **源码镜像 vs 低内存产物镜像**：`src/BotAgent.Headless/Dockerfile` 面向开发/CI 容器多阶段编译，必须使用仅含白名单跟踪文件的干净上下文；~1 GB 内存部署机继续走开发机 `linux-x64` 发布 + [`Dockerfile.app`](Dockerfile.app)（`aspnet:10.0`）纯产物路线。
- **公开镜像脱敏审计**：公开推送通过 `git archive HEAD` 生成独立快照，经过黑名单扫描、分类正则审计与远端克隆复检后快进推送到公开 `dev`；严禁未提交前推送或为求通过而弱化任何检查。

---

## 大文件治理与重构 PR 纪律

- 架构依赖边界、方法长度（`LongestMethodAnywhere <= 193`）与文件规模棘轮（`MaxFileLines <= 1355`）定义于 [`tests/BotAgent.ArchitectureProbe/Baseline.cs`](tests/BotAgent.ArchitectureProbe/Baseline.cs)（参见 [工程规范与 ADR 索引](docs/decisions/engineering-standards-and-adr.md)）：超过 1000 行的源文件修改前需完成职责边界审查，禁止机械拆分 `partial class` 凑行数，棘轮只许下调、严禁上抬。
- **重构 PR 必填项**：必须附带「重构前后 harness 场景对比」（见 [`.github/PULL_REQUEST_TEMPLATE.md`](.github/PULL_REQUEST_TEMPLATE.md)），并**禁止在重构 PR 中顺手改弱任何已有断言**。
