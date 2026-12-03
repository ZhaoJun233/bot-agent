# Bot Agent Headless

[English](README.en.md) | 简体中文

**无界面、模块化、支持多平台的聊天机器人核心运行时**：`BotAgent.Headless` 是 Bot Agent 的常驻后台核心服务（.NET 10 + 精简 Kestrel），支持 QQ 私域（NapCat / OneBot v11）、QQ 官方开放平台、飞书（WebSocket 与 Webhook）、本地调试通道及个人工作台（`workspace:owner`）。宿主自身**不内置任何 HTML 页面**，所有管理界面由 [独立 Vue 3 Web 控制台](../web/README.md) 静态托管并通过 ZBA v1（`/zba/v1/*`）通信。

```text
聊天平台 (QQ / 飞书 / 本地 / 工作台)  ◀── 统一平台主干 ──▶  BotAgent.Headless (.NET 10 / Kestrel)  ──▶  模型 API & MCP
                                                                        ▲
                                                                        │ ZBA v1 (/zba/v1/*)
                                                              独立前端 /web/ (Vue 3 静态产物)
```

- **轻量化与低内存友好**：基于 `mcr.microsoft.com/dotnet/aspnet:10.0`（纯产物部署包约 105 MiB；1 GB 内存主机请走根目录 [`Dockerfile.app`](../../Dockerfile.app)），非 root 运行，支持 `SIGTERM` 优雅 6 阶段逆序停机。
- **插件解耦（SPI 2.0）**：宿主仅内置 **9 个 `system.*` 核心与平台驱动包**；全部 **13 个 `preset.feature.*` 对话功能插件**托管于官方市场 `ZhaoJun233/bot-agent-plugins`，可在 `/web/`「插件中心」按需安装或升级。
- **数据持久与安全隔离**：核心数据存放在 `/data/botagent.db`（SQLite WAL，`user_version = 15`，兼容回退 `qqchat.db`），密钥隔离存放在 `secrets` 表且数据库文件收敛为 POSIX `600` 权限；探针提供 `/healthz`、`/readyz`、`/status` 与 `/metrics`。

---

## 快速开始（Docker Compose）

1. **准备环境文件**：`cp .env.example .env`，填写模型密钥（`MODEL_API_KEY`）与白名单（`WHITELIST`）。
2. **启动容器**：`docker compose up -d`（**1 GB 低内存主机**请改用开发机发布 `app.tar.gz` + [`Dockerfile.app`](../../Dockerfile.app)，见 [Linux Docker 首次安装](../../docs/operations/linux-docker-first-run.md)）。
3. **QQ 私域首次登录**：
   - 推荐在独立 `/web/` 控制台登录管理员后，于「消息平台」打开协议端扫码卡片；
   - 或登录 NapCat WebUI（`http://<主机IP>:6099`）进入 **网络配置 → 添加 WebSocket 客户端（正向 WS）**：URL 填 `ws://qqchat:3001`，Token 与 `.env` 中的 `ONEBOT_TOKEN` 一致。
4. **验证连通性**：
   ```bash
   curl -fsS http://127.0.0.1:8080/healthz   # 200：进程存活
   curl -fsS http://127.0.0.1:8080/readyz    # 200：已启用平台驱动全部就绪（否则 503）
   ```

> **提示**：如从外部需要访问管理面板，必须配合 Caddy / Nginx 部署 `src/web/dist` 并反代 `/zba/*`（旧 `/api/*` 控制面已于 Stage 6B 彻底退役，仅当启用飞书 Webhook 时透传 `/api/webhooks/feishu`）。

---

## 配置与环境变量

环境变量优先级为 **`BOTAGENT_*` > `QQCHAT_*` > `OPENAI_*`**，后缀 `_FILE` 支持读取 Docker Secrets；行为类设置仅在首次无库时作为种子，经 `/web/` 控制台保存后以 SQLite 数据库为准（详见[配置 UI 归属](../../docs/configuration-ui-ownership.md)与根目录 [`.env.example`](../../.env.example)）。

### 核心模型、通道与控制面变量

| 变量（`BOTAGENT_*` 优先） | 兼容别名 | 默认值 | 说明 |
| :--- | :--- | :--- | :--- |
| `BOTAGENT_DATA_DIR` | `QQCHAT_DATA_DIR` | `/data` / `./runtime` | 运行时数据根目录（单次绑定） |
| `BOTAGENT_API_KEY` | `QQCHAT_API_KEY`、`OPENAI_API_KEY` | 必填（支持 `_FILE`） | 主模型 API Key（永不落盘 `settings.json`） |
| `BOTAGENT_BASE_URL` | `QQCHAT_BASE_URL`、`OPENAI_BASE_URL` | `https://api.openai.com/v1` | OpenAI 兼容模型基址（面板「模型供应商」可多节点热切） |
| `BOTAGENT_MODEL` | `QQCHAT_MODEL`、`OPENAI_MODEL` | `gpt-4o-mini` | 默认主模型名称 |
| `BOTAGENT_QQ_ONEBOT_PROTOCOL` | `QQCHAT_ONEBOT_PROTOCOL` | `ForwardWebSocket` | `ForwardWebSocket` / `ReverseWebSocket` / `Http` |
| `BOTAGENT_QQ_ONEBOT_URL` | `QQCHAT_ONEBOT_URL` | `ws://127.0.0.1:3001` | 协议端 WebSocket 地址（Compose 正向填 `ws://napcat:3001`） |
| `BOTAGENT_QQ_ONEBOT_TOKEN` | `QQCHAT_ONEBOT_TOKEN` | 空（支持 `_FILE`） | OneBot 鉴权 Token |
| `BOTAGENT_QQ_UIN` | `QQCHAT_UIN` | 空 | 机器人 QQ 号（留空则连上协议端后自动获取） |
| `QQCHAT_WHITELIST` | — | 空 | **白名单**：留空忽略全部消息；逗号分隔群/QQ 号或 `*` |
| `BOTAGENT_HEALTH_PORT` | `QQCHAT_HEALTH_PORT`、`HEALTH_PORT` | 原生 `18245` / 容器 `8080` | Kestrel HTTP 监听端口（`0` = 关闭） |
| `BOTAGENT_HEALTH_BIND` | `QQCHAT_HEALTH_BIND` | `127.0.0.1` | 绑定地址（未设 `QQCHAT_PANEL_PASSWORD` 时强制回环） |
| `BOTAGENT_ZBA_TOKEN` | `QQCHAT_ZBA_TOKEN` | 空 | ZBA Admin Bearer 令牌（写操作必需；未配置时管理端点 Fail-Closed `503`） |
| `BOTAGENT_ZBA_READ_TOKEN` | `QQCHAT_ZBA_READ_TOKEN` | 空 | ZBA Read Bearer 令牌 |
| `BOTAGENT_ZBA_ALLOW_LOOPBACK` | `QQCHAT_ZBA_ALLOW_LOOPBACK` | `0` | 仅本地开发设 `1` 允许无令牌回环访问 ZBA |
| `BOTAGENT_PANEL_TOKEN` | `QQCHAT_PANEL_TOKEN` | 空 | 当前仅用于保护 `GET /status` 摘要端点 |
| `BOTAGENT_VERBOSE` / `BOTAGENT_LOG_FILE` | `QQCHAT_VERBOSE` / `QQCHAT_LOG_FILE` | `1` / `1` | 详细日志与落盘开关（`10 MiB` 或跨天自动 gzip 轮转留 7 天） |
| `TZ` | — | `Asia/Shanghai` | 时区（直接影响时间戳与 `[现在的时间]` 提示词注入） |

> **说明**：多模态（视觉 URL 缓存与时效重签）、回复节奏（`ReplyPacing`）、表情包、戳一戳、云端 TTS 语音、联网搜索与 `//` Agent 任务等详细参数与功能开关，均可在控制台`/web/`对应页面按需调整，或于根目录 `.env.example` 中设置首次启动种子；其中 13 项对话功能插件的配置遵循各插件清单声明（`ZBA /zba/v1/plugins/{id}/settings`）。

### 本地调试通道与平台实例策略

- 各平台（QQ 私域、QQ 官方、飞书、本地演练场）在控制台「消息平台」拥有独立驱动卡片与「启用平台 / 启用聊天」双开关及策略列表。
- **本地演练场（`local:<id>`）**：通过控制台开启并在策略白名单添加虚拟 ID 后，使用 ZBA `POST /zba/v1/ops/local/message` 注入合成消息，回复落入受控出箱（`GET /zba/v1/ops/local` 可查），完整经过回复节奏、配额与记忆矩阵；空名单返回 `403 local_channel_disabled`。

---

## 数据目录与关键不变量

| 路径 | 内容与机制 |
| :--- | :--- |
| `data/botagent.db`（兼 `qqchat.db`） | SQLite WAL 核心库（`user_version = 15`，权限 `600`）；含会话、消息（含 Stage 5B `segments_json`）、档案、`agent_tasks`、`own_messages_scoped`、`token_usage` 与 `secrets` |
| `data/plugins/` | 官方市场与社区已安装插件、SHA-256 缓存、操作回执（`operations.json`）及热更新历史 |
| `data/feishu-ids-v2.json` | 飞书原生身份别名映射表（与数据库成对备份） |
| `data/legacy-json/` | 首次启动从旧版 JSON 自动导入后的只读归档 |
| `logs/qqchat.log` | 后台运行日志（10 MiB / 跨天自动 gzip 轮转保留 7 天） |

- **全量冷/热备**：支持 ZBA `POST /zba/v1/ops/backup`（`VACUUM INTO`）与每日自动热备（保留 3 份），升级或跨版本回退必须同时保留 `data/botagent.db` 与 `data/plugins/`，详见[回滚预案](../../docs/operations/rollback-playbook.md)。
- **写工具人工审批（ADR-0007）**：开启审批后，非只读高影响工具调用会在群内发送一次性审批凭据，由具备权限的管理员确认回复后方可执行并冻结参数。

---

## 裸跑容器与原生 .NET 启动

```bash
# 1. 原生构建并查看命令行选项
dotnet build src/BotAgent.Headless/BotAgent.Headless.csproj -c Release
dotnet run --project src/BotAgent.Headless -- --help

# 2. 原生启动（反向 WS 监听示例）
BOTAGENT_API_KEY=sk-test-replace \
BOTAGENT_QQ_ONEBOT_PROTOCOL=ReverseWebSocket \
BOTAGENT_QQ_ONEBOT_URL=http://0.0.0.0:3001 \
BOTAGENT_QQ_ONEBOT_TOKEN=replace-with-token \
dotnet run --project src/BotAgent.Headless -c Release
```

---

## 健康检查、只读 CLI 与隐私安全排查

- **公开探针与指标**：`GET /healthz`（进程存活）、`GET /readyz`（全启用平台驱动就绪）、`GET /metrics`（Prometheus 指标）、`GET /status`（受凭证保护）；其余 95 条控制面契约全部位于 `/zba/v1/*`（OpenAPI 文档在 `GET /zba/v1/openapi.json`），详见[接口地图](../../docs/api-surface.md)。
- **只读 ZBA CLI**：不启动宿主也不直读 SQLite，安全打印服务投影：
  ```bash
  BOTAGENT_ZBA_URL=http://127.0.0.1:18245/zba/v1 BOTAGENT_ZBA_READ_TOKEN=... \
    dotnet src/BotAgent.Headless/bin/Release/net10.0/BotAgent.Headless.dll --status
  # 其他只读命令：--capabilities、--tasks、--events --after 0、--zba-meta
  ```
- **隐私安全查日志红线**：真实环境严禁直接 `docker logs` 或 `tail qqchat.log` 输出群聊原文！必须先按错误关键字过滤再经 [`tools/mask-cjk.py`](../../tools/mask-cjk.py) 遮蔽中文：
  ```bash
  grep -aE 'ERROR|Exception|Unhandled|Traceback' runtime/logs/qqchat.log | tail -30 | python3 tools/mask-cjk.py
  ```

---

## 合成测试

测试套件全部运行在纯合成数据下（Fake 模型与模拟协议端）：

```bash
# 先重编 Headless 宿主（Harness 另起子进程，只编 Harness 不会重编宿主）
dotnet build src/BotAgent.Headless/BotAgent.Headless.csproj -c Release -t:Rebuild
dotnet build tests/BotAgent.IntegrationHarness/BotAgent.IntegrationHarness.csproj -c Release

# 全量运行 88 个已注册场景（s1–s166），或通过 BOTAGENT_IT_ONLY 定向过滤（如 s1,s36,s54）
dotnet tests/BotAgent.IntegrationHarness/bin/Release/net10.0/BotAgent.IntegrationHarness.dll
```

另有 `ArchitectureProbe`、`SafetyProbe`、`EngineProbe`、`ZbaProbe` 等 **40 个白盒探针/评测工程**，完整清单见 [`CONTRIBUTING.md`](../../CONTRIBUTING.md)。

## 开源许可

本程序源码基于 [MIT License](../../LICENSE) 开源；NapCat 等第三方协议端遵循其各自许可与规范。
