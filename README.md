# Bot Agent

简体中文 | [English](README.en.md)

[![.NET](https://img.shields.io/badge/.NET-10.0-blue.svg)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/Platform-Linux%20(Ubuntu%20%7C%20Debian%20%7C%20CentOS%20%7C%20Arch)%20%7C%20Docker-green.svg)](#快速开始)
[![Protocol](https://img.shields.io/badge/Protocol-OneBot%20v11%20%7C%20QQ%20Official%20%7C%20Feishu-purple.svg)](#系统架构)
[![License](https://img.shields.io/badge/License-MIT-orange.svg)](LICENSE)

Bot Agent 是面向 Linux 构建的无界面、模块化、可插拔多聊天平台 Agent 常驻服务（.NET 10 + 精简 Kestrel）。服务支持 QQ 私域（[NapCat](https://github.com/NapNeko/NapCatQQ) / OneBot v11）、QQ 官方开放平台、飞书应用（WebSocket 与声明式 Webhook）、本地演练场以及隔离的个人工作台（`workspace:owner`），对接 OpenAI / Anthropic / Gemini 兼容大模型与 MCP 工具生态，提供自主回复研判、分层受控记忆与独立部署的 Vue 3 管理控制台（`/web/`）。

---

> [!CAUTION]
> ### 账号安全与风控防范警示
>
> 1. **避免移动端与变动网络**：切勿在安卓手机、Termux 或频繁切换的蜂窝网络下常驻运行协议端，以免高频调用触发风控冻结。
> 2. **推荐稳定运行环境**：部署于云服务器 / VPS、固定宽带 IP 的小型 Linux 主机或标准 Linux 独立设备，保持网络出口稳定。
> 3. **隔离生产与测试账号**：严禁将个人主力账号用作机器人端点；测试使用专用小号，或优先选择 [QQ 官方开放平台](#qq-官方开放平台可选) 通道。

---

## 系统架构

```text
  聊天平台接入层                    BotAgent.Headless (.NET 10 / Kestrel)
┌────────────────────┐  OneBot WS  ┌───────────────────────────────────────────────┐
│ NapCat / OneBot    │◀───────────▶│ • 统一平台主干 (IPlatformEvent / Outbound 4层链)│
├────────────────────┤  Open API   │ • 三层配置与会话 Profile 裁决                  │
│ QQ 官方开放平台     │◀───────────▶│ • 回复节奏调度 & 分层记忆防污染矩阵             │
├────────────────────┤ WS/Webhook  │ • Agent 任务运行时 / RBAC / 写工具审批闭环      │
│ 飞书开放平台 (Lark) │◀───────────▶│ • 9 内置 system.* 包 + 7 SPI 2.0 契约          │
└────────────────────┘             └───────────────────────┬───────────────────────┘
                                                           │ ZBA v1 (/zba/v1/*)
  外部能力与控制台                                          ▼
┌────────────────────┐             ┌───────────────────────────────────────────────┐
│ LLM 与 MCP 工具    │◀───────────▶│ Vue 3 Web 控制台 (/web/, 3组9项领域导航)       │
│ 官方市场 13 插件    │             │ + BotAgent.TestKit 第三方插件测试套件          │
└────────────────────┘             └───────────────────────────────────────────────┘
```

---

## 核心能力

- **智能交互与回复节奏**：[回复节奏调度](docs/reply-pacing.md) 统一管理群聊主动插话概率、完成冷却、续话静默等待与适合度阈值；支持括号旁白过滤、视觉缓存重签、引用解析、拟真分句及云端 TTS。
- **分层记忆与安全矩阵**：按 [ADR-0004](docs/decisions/0004-unified-memory-authorization.md) 与 [ADR-0005](docs/decisions/0005-memory-tool-coexistence-taint-tiers.md) 执行本人逐事实、逐版本、逐目标会话授权与敏感度 × 工具流出面 Fail-Closed 裁决；内置每作用域 BM25 轻量知识库。
- **插件 SPI 2.0 与生态解耦**：宿主仅内置 **9 个 `system.*` 核心与平台驱动包**（4 平台驱动 + 5 系统能力），基于 **7 个 SPI `2.0.0` 契约工程**与 **`BotAgent.TestKit`** 运行。全部 **13 个 `preset.feature.*` 对话功能插件**（定时任务、待办、知识库、搜索、语音、表情包、配额等）托管于官方市场 [`ZhaoJun233/bot-agent-plugins`](https://github.com/ZhaoJun233/bot-agent-plugins)，新实例默认 0 预装且启动零自动联网，支持按需热装、升级与旧版兼容。
- **Web 控制台与控制面安全**：独立静态 SPA 挂载于 `/web/`（`src/web`，3 组 9 项导航：概览、个人工作台、模型供应商、消息平台、插件中心、系统配置、Agent 任务、轨迹与缓存、运行日志），仅通过 ZBA v1（`/zba/v1/*`）通信（旧 `/api/*` 控制面已彻底退役）；Bearer 令牌仅驻留浏览器内存，支持 `origin === "null"` 沙箱插件界面。
- **持久 Agent 内核与受控执行（[ADR-0012](docs/decisions/0012-persistent-agent-session-kernel-and-input-queue.md)–[0016](docs/decisions/0016-remote-nativeaot-execution-node.md)）**：基于 SQLite `v16–v19` 的持久 Agent Session 与多类型输入队列、`IExecutionTarget` 与确定性 `EnvironmentSnapshot` 加上工具级挂起/恢复审批、1 层持久异步子代理与 WorkConsole 统一对话面板、定时任务三元解耦与默认关闭的独立鉴权 Wake 端点，以及默认关闭的 `.NET 10 NativeAOT` 远端执行节点支持。

---

## 快速开始

### 环境依赖

| 组件 | 本地开发 / 构建机 | 服务器运行时 | 说明 |
| :--- | :--- | :--- | :--- |
| **.NET** | .NET 10.0 SDK | 镜像内置 / .NET 10 Runtime | 构建与运行 `BotAgent.slnx`、`BotAgent.Headless` |
| **Node.js** | `22.22.2+` / `24.15.0+` / `26+` | 无需 | 构建与测试 `src/web` 前端静态产物 |
| **Python** | Python 3.12+ | 仅本地脚本需要 | 打包、脱敏检查与日志遮蔽脚本 |
| **容器 / 协议** | Docker（可选） | Docker Compose + Caddy/Nginx + [NapCat](https://github.com/NapNeko/NapCatQQ) | 容器运行、`/web/` 反代与 QQ 私域接入 |

### 三种运行方式

1. **本地开发调试（前后端分离）**：
   ```bash
   dotnet build BotAgent.slnx -c Release
   cp .env.example .env
   dotnet run --project src/BotAgent.Headless/BotAgent.Headless.csproj -c Release   # 默认监听 127.0.0.1:18245
   cd src/web && npm ci && npm run dev                                            # Vite 仅代理 /zba 到后端
   ```
   静态发布请在 `src/web` 执行 `npm run build`（输出 `src/web/dist`），详见 [`src/web/README.md`](src/web/README.md)。

2. **Linux 原生脚本**：
   ```bash
   cp .env.example .env && ./start.sh   # 支持 ./start.sh -f / ./status.sh / ./stop.sh
   ```
   启动后访问 `http://127.0.0.1:18245/healthz` 核对版本与存活状态（容器环境默认端口 `8080`）。

3. **Docker Compose 与 1 GB 低内存主机产物部署**：
   - 标准编排：`cp .env.example .env && docker compose up -d`（切勿用仓库默认 `docker-compose.yml` 直接覆盖线上已修改文件）。
   - **低内存主机（~1 GB）推荐路线**：开发机 `dotnet publish -r linux-x64` 生成 `app.tar.gz`，服务器使用 [`Dockerfile.app`](Dockerfile.app)（基于 `aspnet:10.0`）直接打包运行，避免服务器 OOM。完整操作见 [Linux Docker 首次安装与配置](docs/operations/linux-docker-first-run.md) 与 [回滚预案](docs/operations/rollback-playbook.md)。

---

## 配置参考

Bot Agent 采用**三层配置所有权模型**（详尽 200+ 变量说明见 [`.env.example`](.env.example) 与 [`src/BotAgent.Headless/README.md`](src/BotAgent.Headless/README.md)）：

1. **Compose 层（`.env`）**：仅用于 `docker-compose.yml` 的变量替换，需列入 `environment:` 才会进入容器。
2. **宿主环境层（`BOTAGENT_*` 优先，兼容 `QQCHAT_*` / `OPENAI_*`）**：支持 `{NAME}_FILE` 读取 Docker Secret；密钥与端口/端点地址始终以环境为准。
3. **数据库真源层（`data/botagent.db`，兼容 `qqchat.db`）**：行为类配置仅在首次无库时读取环境变量作种子，经面板保存后由库独占。

### 启动与鉴权核心环境变量

| 规范名（优先） | 兼容别名 | 默认值 / 说明 |
| :--- | :--- | :--- |
| `BOTAGENT_DATA_DIR` | `QQCHAT_DATA_DIR` | `./runtime` 或 `/data`；运行时数据根目录（单次绑定） |
| `BOTAGENT_API_KEY` | `QQCHAT_API_KEY`、`OPENAI_API_KEY` | 必填，主模型 API Key（支持 `_FILE`，永不落盘 `settings`） |
| `BOTAGENT_BASE_URL` | `QQCHAT_BASE_URL`、`OPENAI_BASE_URL` | `https://api.openai.com/v1`；主模型兼容 API 地址 |
| `BOTAGENT_MODEL` | `QQCHAT_MODEL`、`OPENAI_MODEL` | `gpt-4o-mini`；主模型标识 |
| `BOTAGENT_QQ_ONEBOT_PROTOCOL` | `QQCHAT_ONEBOT_PROTOCOL` | `ForwardWebSocket` / `ReverseWebSocket` |
| `BOTAGENT_QQ_ONEBOT_URL` | `QQCHAT_ONEBOT_URL` | `ws://127.0.0.1:3001`；OneBot WebSocket 地址 |
| `BOTAGENT_QQ_ONEBOT_TOKEN` | `QQCHAT_ONEBOT_TOKEN` | OneBot 鉴权令牌（支持 `_FILE`） |
| `BOTAGENT_HEALTH_PORT` / `BOTAGENT_HEALTH_BIND` | `QQCHAT_HEALTH_PORT`、`HEALTH_PORT` / `QQCHAT_HEALTH_BIND` | 原生 `18245`（容器 `8080`） / `127.0.0.1`（无口令时强制回环） |
| `BOTAGENT_ZBA_TOKEN` / `BOTAGENT_ZBA_READ_TOKEN` | `QQCHAT_ZBA_TOKEN` / `QQCHAT_ZBA_READ_TOKEN` | ZBA 管理员与只读 Bearer 令牌；未配置时管理端点 Fail-Closed `503` |
| `BOTAGENT_ZBA_ALLOW_LOOPBACK` / `BOTAGENT_ZBA_URL` | `QQCHAT_ZBA_ALLOW_LOOPBACK` / — | 仅本地开发设 `1` 放行回环无令牌 ZBA；CLI 连接基址 |
| `BOTAGENT_FEISHU` / `BOTAGENT_FEISHU_APP_ID` / `BOTAGENT_FEISHU_APP_SECRET` | `QQCHAT_FEISHU` | 飞书通道开关、AppId 与 AppSecret（支持 `_FILE`） |
| `TZ` | — | 系统本地或 `Asia/Shanghai` |

> [!NOTE]
> 旧 `/api/*` 管理控制面已全部退役；现行 `BOTAGENT_PANEL_TOKEN` 仅用于保护 `GET /status`，`QQCHAT_PANEL_PASSWORD` 仅用于控制是否放开非回环监听与 `/status` 凭据。

### QQ 官方开放平台（可选）

官方通道与私域白名单、已发消息账本完全隔离（会话带 `official:` 前缀）：`BOTAGENT_OFFICIAL`（兼容 `QQCHAT_OFFICIAL`，`1` 启用）、`QQCHAT_OFFICIAL_APP_ID`、`BOTAGENT_OFFICIAL_APP_SECRET`（兼容 `QQCHAT_OFFICIAL_APP_SECRET`，仅读环境变量）。

---

## 反向代理与 TLS

`BotAgent.Headless` 通过精简 **Kestrel** 仅监听明文 HTTP，不终止 TLS。生产 HTTPS 与 `/web/` 静态托管必须由 Caddy / Nginx 承担；缺失 `/web/assets/*` 资源须严格返回 `404`（禁用 `200` HTML 回退防止 CDN 缓存中毒）。本地自签测试证书可运行 `./tools/gencert.sh [域名] [IP]`。

---

## 文档导航

| 文档 | 内容说明 |
| :--- | :--- |
| [文档总目录（`/docs`）](docs/index.md) | 全仓文档中心入口（领域、存储、架构、ADR、运维与术语表） |
| [核心业务规则](docs/domain/core-business-rules.md) | 5 通道信任边界、三层配置与 Profile 裁决、回复节奏、记忆敏感度矩阵与任务状态机 |
| [数据库设计](docs/storage/database-design.md) | SQLite WAL、Schema v1–v19、ER 图、40 张物理表（含 v16–v19 Agent/Wake 表）与隔离 `meta` JSON 账本 |
| [接口地图](docs/api-surface.md) | ZBA v1 全部路由（125 条目）及宿主保留的 8 条非 ZBA 端点（已同步校验） |
| [工程规范与 ADR 索引](docs/decisions/engineering-standards-and-adr.md) | 仓结构、`ArchitectureProbe` 棘轮门禁、发版流、技术选型与 **ADR 0001–0016** |
| [运维排障手册](docs/operations/runbook.md) | 监控指标、隐私安全查日志规范（`mask-cjk.py`）、常见报错速查表与应急回滚流 |
| [核心术语表](docs/glossary.md) | 领域模型、安全不变量、ZBA、SPI 2.0 与 `BotAgent.TestKit` 术语定义 |
| [贡献指南](CONTRIBUTING.md) · [安全策略](SECURITY.md) · [变更日志](CHANGELOG.md) | 分支/PR 规范、完整探针与 Harness 清单、威胁模型及版本变更记录 |

---

## 测试与质量验证

运行合成测试前请先清理可能污染进程的环境变量，常见故障排查请查阅 [运维排障手册](docs/operations/runbook.md)；完整探针清单与场景矩阵见 [CONTRIBUTING.md](CONTRIBUTING.md) 与 [`.github/workflows/ci.yml`](.github/workflows/ci.yml)：

```bash
# 1. 重建 Headless 宿主（修改 src/ 后运行集成套件前必须执行）
dotnet build src/BotAgent.Headless/BotAgent.Headless.csproj -c Release -t:Rebuild

# 2. 构建并运行架构与核心安全探针（全仓 41 个探针/评测详见 CONTRIBUTING.md）
dotnet build BotAgent.slnx -c Release
dotnet tests/BotAgent.ArchitectureProbe/bin/Release/net10.0/BotAgent.ArchitectureProbe.dll
dotnet tests/BotAgent.SafetyProbe/bin/Release/net10.0/BotAgent.SafetyProbe.dll
dotnet tests/BotAgent.ZbaProbe/bin/Release/net10.0/BotAgent.ZbaProbe.dll

# 3. 运行集成测试套件（支持 99 个独立合成场景，101 项注册，s1–s178）
dotnet tests/BotAgent.IntegrationHarness/bin/Release/net10.0/BotAgent.IntegrationHarness.dll

# 4. 运行前端类型检查、单元测试与 Playwright E2E
cd src/web && npm run typecheck && npm run test:unit && npm run test:e2e -- --project=chromium
```

---

## 开源协议

本项目源码基于 [MIT License](LICENSE) 协议开源。使用的第三方协议端（如 NapCat）遵循其各自许可与平台条款。
