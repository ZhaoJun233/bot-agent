# ADR-0010：统一入站传输驱动与精简 Kestrel 准入裁决

- 状态：Stage 5C 架构演进设计基线（Stage 4 Q3 Linux x86_64 实测 POC 已通过 `PASS_ADMIT_KESTREL`）；遵循 [ADR-0008](0008-incremental-persistence-io-isolation-and-turn-context.md)、[ADR-0009](0009-platform-trunk-inversion-and-message-segments.md)、[Baseline.cs](../../tests/BotAgent.ArchitectureProbe/Baseline.cs) 与容器可复现基线要求。
- 关联：`IInboundHttpServer`、`IPlatformWebhookRegistry`、`ControlPlaneHttpServer`、`PanelHttpListener`、`WebUiServer`、`PanelRoutes`、`ReverseWsTransport`、`FeishuBotGateway`、`Dockerfile.app`、`src/BotAgent.Headless/Dockerfile`、`build/package-release.py`。

---

## 1. 背景与问题

当前入站 HTTP 与 WebSocket 传输分散在两套手工栈中：

1. **控制面与平台 Webhook 共用原始 `HttpListener`**：`ControlPlaneHttpServer` 与 `WebUiServer` 直接耦合 `HttpListenerContext`，`PanelRoutes.cs` 需手写挂载平台 Webhook（如 `POST /api/webhooks/feishu`）与本地测试入口（`POST /api/local/message`），缺少统一的驱动挂载接口、通用请求体上限、预鉴权超时与按路由声明并发保护。
2. **OneBot 反向 WS 独立手写 `TcpListener` + RFC6455 帧解析**：新增需要 Webhook 或反向 WS 的平台时需重复实现协议头校验、握手超时与优雅停机排空。
3. **~`913 MiB` 低内存宿主机硬约束（Q3）**：`bot-host` 总内存仅约 `913 MiB`，引入精简 Kestrel 之前必须经实测证明其稳态 `VmRSS` 增量 `< 20 MiB` 且冷启动增量 `< 200 ms`，且绝不能引入重型 MVC / Razor / 全程序集反射扫描 DI。

---

## 2. Stage 4 Q3 Linux x86_64 POC 实测裁决

在 WSL2 Ubuntu Linux x86_64 环境（`DOTNET_EnableDiagnostics=0`、`DOTNET_gcServer=0`、`DOTNET_TieredPGO=1`，5 轮中位值）对当前传输组合（`HttpListener` + `TcpListener` RFC6455 WS）与精简 `KestrelServer`（`WebApplication.CreateEmptyBuilder` + `UseKestrelCore` + `UseSockets` + `UseWebSockets`，零 MVC / Razor / Routing 中间件）进行等价并发压测后得到如下基线数据：

| 指标 | 基线（`HttpListener + TcpWs`） | 候选（精简 `Kestrel`） | 增量 | Q3 硬门禁 | 结论 |
| :--- | :---: | :---: | :---: | :---: | :---: |
| **冷启动中位耗时** | `98.6 ms` | `146.1 ms` | **`+47.5 ms`** | `< 200 ms` | 通过 |
| **空闲态 `VmRSS`** | `40.69 MiB` | `53.62 MiB` | `+12.93 MiB` | — | 观测 |
| **压测后稳态 `VmRSS`** | `58.12 MiB` | `66.38 MiB` | **`+8.26 MiB`** | `< 20 MiB` | 通过 |
| **压测后 `post-GC VmRSS`** | `56.96 MiB` | `63.74 MiB` | `+6.78 MiB` | `< 20 MiB` | 通过 |
| **Linux x64 发布体积** | `78.77 MiB` | `104.57 MiB` | `+25.80 MiB` | 评估磁盘预留 | 可接受 |

裁决：**`PASS_ADMIT_KESTREL`**——Stage 5C 准予采用精简 `KestrelServer` 实现统一入站传输驱动。

---

## 3. 决策摘要与不变量

1. **抽象宿主统一入站传输端口（Stage 5C）**：
   - 定义 `IInboundHttpServer` 与 `IPlatformWebhookRegistry`：允许控制面（`/zba/v1/*`）、面板 SSE/REST 与所有已启用平台驱动以声明式路由元数据注册 Webhook（HTTP POST/GET）与 WebSocket 端点，宿主不再通过手改 `PanelRoutes.cs` 拼接平台路由。
   - **统一安全与限流基线**：入站管道统一强制预鉴权/首包超时（`30s`）、请求体上限（ZBA 未鉴权门控 `64 KiB`、Webhook `1 MiB`）、每路由/全局并发信号量与优雅排空（`HostedShutdownOrder.InboundIngress` / `WebSurface`）。
2. **精简 `KestrelServer` 运行时边界**：
   - 仅允许使用轻量级组装路径（`WebApplication.CreateEmptyBuilder` / `KestrelServer` + `UseSockets` + `UseWebSockets`，或框架内置最小配置），**严禁引入 MVC、`AddControllers`、Razor、反射程序集扫描或第三方重量级框架**。
   - SSE（`32` 客户端、`64` 帧队列、`5s` 写超时）与 WebSocket 心跳/反压语义必须与 Stage 3/4 完全等价。
3. **容器基础镜像与发布产物同步切换**：
   - 由于 `CreateEmptyBuilder` / Kestrel 依赖 `Microsoft.AspNetCore.App` 共享框架，`src/BotAgent.Headless/BotAgent.Headless.csproj` 若引入 `FrameworkReference Include="Microsoft.AspNetCore.App"`，则 Stage 5C 必须同步将 [`Dockerfile.app`](../../Dockerfile.app) 与 [`src/BotAgent.Headless/Dockerfile`](../../src/BotAgent.Headless/Dockerfile) 的运行时基线镜像从 `mcr.microsoft.com/dotnet/runtime:10.0@sha256:...` 升级为带固定 `@sha256:` digest 的 `mcr.microsoft.com/dotnet/aspnet:10.0@sha256:...`，并同步验证 `build/package-release.py`、容器 `/healthz` 冒烟及 `test_cd_pipeline.py`。

---

## 4. 不可破坏的语义（及守护探针/场景）

- **镜像摘要锁定与打包禁令**：`ArchitectureProbe` 强制检查所有 `*Dockerfile*` 的 `FROM` 均带 `@sha256:` digest，禁止在 `bot-host` ~`913 MiB` 宿主机现场运行 `dotnet publish`。
- **本地与 ZBA 安全门禁不变**：未配 `PanelToken` 时本地注入、审批、未鉴权 ZBA 管理面保持 Fail-Closed（403/503）；Webhook 验签、防重放去重与同源校验继续有效。
- **Stage 5C 验收门禁**：精简 Kestrel 落地后必须继续全绿通过 `BotAgent.IntegrationHarness`（含 SSE、ZBA Auth/Status、Feishu Webhook、Local Ingress、并发连接压测）及 Docker `/healthz` 容器冒烟测试。

---

## 5. 明确不做的事项

- 不在 Stage 5A/5B 提前切换 `HttpListener` 或改动 `Dockerfile.app` 基线镜像（留待 Stage 5C 原子落地并验证容器启动与 `/healthz`）。
- 不引入 ASP.NET Core MVC、Razor Pages、SignalR 或重型 Swagger/Swashbuckle 运行时反射包（OpenAPI 继续沿用现行确定性生成器）。
- 不开放社区/外部插件向公网 HTTP 服务任意注册未受控路由（坚守 Q10 隔离）。
