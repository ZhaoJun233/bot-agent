# 接口面地图

**这一页是索引，不是手册。** 逐端点的请求/响应 schema 不在仓库里手写 —— 那样会立刻过期。
权威定义只有两处，都在运行时：

| 面 | 权威来源 | 说明 |
| :--- | :--- | :--- |
| ZBA（唯一控制面契约） | `GET /zba/v1/openapi.json` | 由 `src/BotAgent.Panel/ZbaOpenApi.cs` 根据端点构造时冻结的路由与 schema 目录**运行时生成** OpenAPI 3.1；含 operationId / summary / tags / security / `x-zba-scope` / requestBody schema |
| 宿主最小探针与平台回调 | `src/BotAgent.Headless/Adapters/Panel/PanelRoutes.cs` + `PlatformWebhookRegistry.cs` | 仅保留 `/favicon.ico`、`/healthz`、`/readyz`、`/status`、`/metrics` 与声明式平台 Webhook；旧 `/api/*` 控制面已于 Stage 6B 退役 |

前端只认 ZBA：`src/web/src` 与测试套件均已清零对已退役旧 `/api/*` 的依赖。
`src/web/src/api/compat.ts` 用 `EXPECTED_CONTRACT` 校验契约版本，版本不匹配即拒绝连接。

---

## 一、ZBA 契约（130 条路由条目，`/zba/v1/*`）

下表对应当前宿主的显式组合。三个配额端点与六个 schema 由 `contracts/quota/QuotaHttpContract.cs` 提供；通用 Panel 不隐式注册配额路由。路由、meta 能力、405 Allow 与 OpenAPI 使用同一冻结目录，见 [HTTP 契约注册](architecture/http-contract-registration.md)。D2 已落地运行期独立插件 UI 会话/资产交付（`/zba/v1/plugins/{id}/ui/...`）与多包组合事务（`/zba/v1/plugins/bundle/...`）；按 [ADR-0011](decisions/0011-plugin-spi-v2-legacy-retirement-and-testkit.md)（Q10），宿主永久不向第三方插件开放动态注册任意业务 HTTP 路由的能力。

鉴权：`Authorization: Bearer <ZBA 令牌>`。作用域两档 —— `Read`（只读）与 `Admin`（写）。
**默认失败关闭**：宿主没有配置 ZBA 令牌时，除 `/zba/v1/health` 外全部返回 503。

| 方法 | 路径 | 作用域 | operationId | 用途 |
| :--- | :--- | :--- | :--- | :--- |
| `GET` | `/zba/v1/health` | Read · **匿名** | `health` | 存活探针：进程是否起来、契约是否已加载。**唯一不需要令牌的 ZBA 端点** |
| `GET` | `/zba/v1/meta` | Read · 需令牌 | `meta` | 契约版本号与支持的能力清单（前端用它校验 `EXPECTED_CONTRACT`） |
| `GET` | `/zba/v1/openapi.json` | Read · 需令牌 | `openapi` | 本服务**运行时生成**的 OpenAPI 3.1 文档 —— 逐端点手册的权威来源就是它 |
| `GET` | `/zba/v1/quotas` | Read · 需令牌 | `quotas.list` | 读已登记 SourceKey 的每日 Token 配额上限与已用量 |
| `POST` | `/zba/v1/quotas/save` | Admin · 需令牌 | `quotas.save` | 保存单个配额上限（CAS 期望版本 + 幂等键 + 持久化回执） |
| `POST` | `/zba/v1/quotas/find` | Admin · 需令牌 | `quotas.find` | 按幂等键对账一次配额保存的最终状态 |
| `POST` | `/zba/v1/operations/find` | Admin · 需令牌 | `operations.find` | 按插件 owner 与原幂等键查询当前调用者的安全证据；业务未就绪仍可读，不执行或重放操作 |
| `GET` | `/zba/v1/status` | Read · 需令牌 | `status` | 安全的总体与分组件状态（不含正文、不含密钥） |
| `GET` | `/zba/v1/sessions` | Read · 需令牌 | `sessions.list` | 按工作区 SourceKey 列出服务器 Agent 会话（脱敏形状） |
| `POST` | `/zba/v1/sessions/ensure` | Admin · 需令牌 | `sessions.ensure` | 确保当前服务器 Agent 会话存在（幂等） |
| `GET` | `/zba/v1/capabilities` | Read · 需令牌 | `capabilities.list` | 已登记的驱动、插件、模型供应商及其**真实**运行状态 |
| `POST` | `/zba/v1/capabilities/inspect` | Read · 需令牌 | `capabilities.inspect` | 按稳定能力键查看单个能力的详情 |
| `POST` | `/zba/v1/capabilities/validate` | Admin · 需令牌 | `capabilities.validate` | 只校验不落盘：验证一份能力配置是否合法 |
| `POST` | `/zba/v1/capabilities/execute` | Admin · 需令牌 | `capabilities.execute` | 执行一个受支持的管理动作（写路径，受 scope 与幂等键约束） |
| `POST` | `/zba/v1/capabilities/query` | Read · 需令牌 | `capabilities.query` | 按操作键查询一次管理动作的状态 |
| `POST` | `/zba/v1/capabilities/cancel` | Admin · 需令牌 | `capabilities.cancel` | 请求取消一个管理动作（不承诺远端已停止） |
| `POST` | `/zba/v1/configuration/read` | Read · 需令牌 | `configuration.read` | 读一份**已脱敏**的配置快照（秘密槽位只回形状）；可选 `runtimeEffects` 独立说明字段当前的生效状态 |
| `POST` | `/zba/v1/configuration/save` | Admin · 需令牌 | `configuration.save` | 批量保存：必须带期望版本 + 幂等键，冲突即失败 |
| `POST` | `/zba/v1/configuration/find` | Admin · 需令牌 | `configuration.find` | 按幂等键对账一次配置保存的最终状态 |
| `GET` | `/zba/v1/tasks` | Read · 需令牌 | `tasks.list` | 列出 Agent 任务摘要（不含正文） |
| `POST` | `/zba/v1/tasks` | Admin · 需令牌 | `tasks.submit` | 提交一个 Agent 任务（必须带幂等键） |
| `POST` | `/zba/v1/tasks/find` | Admin · 需令牌 | `tasks.find` | 按幂等键查提交回执 |
| `GET` | `/zba/v1/tasks/{id}` | Read · 需令牌 | `tasks.get` | 读单个任务的运行中或终态 |
| `GET` | `/zba/v1/tasks/{id}/result` | Admin · 需令牌 | `tasks.result` | 读面板任务的有界结果摘要 |
| `POST` | `/zba/v1/tasks/{id}/cancel` | Admin · 需令牌 | `tasks.cancel` | 请求取消任务（不声称远端已成功） |
| `GET` | `/zba/v1/approvals` | Read · 需令牌 | `approvals.list` | 列出待审批请求（摘要已脱敏） |
| `POST` | `/zba/v1/approvals/{id}/decide` | Admin · 需令牌 | `approvals.decide` | 批准或拒绝一条待审批请求（高权限写路径） |
| `GET` | `/zba/v1/events` | Read · 需令牌 | `events.read` | 按序号读取有序事件；断档时必须 resync |
| `GET` | `/zba/v1/traces` | Read · 需令牌 | `traces.list` | 最近若干轮轨迹的**形状**（条数 / token / 耗时 / 未知轮数）与缓存用量合计；**不含会话 key 与消息正文** |
| `GET` | `/zba/v1/logs` | Read · 需令牌 | `logs.list` | 最近运行日志的**安全摘要**：固定组件名 + 固定摘要文案，未知行只给「已隐藏 + 原始字符数」；`limit` 1..600（默认 200），最新在前；**不含日志原文**（发言/成员/路径/URL/凭据均不出宿主） |
| `GET` | `/zba/v1/logs/feed` | Read · 需令牌 | `logs.feed` | 有序安全摘要增量；仅接受可选不透明 `cursor`，首次取最近 200 条、之后每批最多 200 条，旧到新；独立 600 条缓冲，重启/过期/超前游标明确重置；不含原文，`no-store` |
| `GET` | `/zba/v1/plugins/catalog` | Read · 需令牌 | `plugins.catalog` | 浏览已配置的插件市场目录 |
| `GET` | `/zba/v1/plugins/installed` | Read · 需令牌 | `plugins.installed` | 列出已安装插件包与其真实状态 |
| `POST` | `/zba/v1/plugins/sources/resolve` | Admin · 需令牌 | `plugins.sources.resolve` | 把一个**固定版本**的公开 GitHub release 解析成插件清单 |
| `POST` | `/zba/v1/plugins/source/discover` | Admin · 需令牌 | `plugins.source.discover` | 只读解析 GitHub 不可变提交，列出插件与版本候选；不下载 ZIP、不安装 |
| `POST` | `/zba/v1/plugins/preview` | Admin · 需令牌 | `plugins.preview` | 对仓库候选、市场条目或技术 JSON 只读预览；返回调用者绑定的短期 previewId，不写设置或回执、不下载或执行包 |
| `POST` | `/zba/v1/plugins/install` | Admin · 需令牌 | `plugins.install` | 以必填 previewId 确认同一完整候选，通过配置协调器保持停用后暂存并热应用安装 |
| `POST` | `/zba/v1/plugins/lifecycle/preview` | Admin · 需令牌 | `plugins.lifecycle.preview` | 只读预览升级、上一版本回滚或卸载的完整差异、配置保留与依赖影响；不下载或执行包 |
| `POST` | `/zba/v1/plugins/update` | Admin · 需令牌 | `plugins.update` | 以必填 previewId 确认固定升级候选，保留配置、用户数据与启用意图 |
| `POST` | `/zba/v1/plugins/rollback` | Admin · 需令牌 | `plugins.rollback` | 确认 Previous 回滚或有失败回执依据的 Active 恢复，核验缓存后复用热应用／待重启路径 |
| `POST` | `/zba/v1/plugins/{id}/uninstall` | Admin · 需令牌 | `plugins.uninstall` | 以必填 previewId 确认依赖影响，保留配置与用户数据后暂存卸载 |
| `GET` | `/zba/v1/plugins/operations/{key}` | Read · 需令牌 | `plugins.operations.get` | 按幂等键读一次插件操作回执（含 `status` 与 `restartRequired`） |
| `GET` | `/zba/v1/plugins/{id}/settings` | Read · 需令牌 | `plugins.settings.read` | 读插件声明的设置项（**不回显秘密值**） |
| `PUT` | `/zba/v1/plugins/{id}/settings` | Admin · 需令牌 | `plugins.settings.save` | 按期望修订号保存插件设置 |
| `POST` | `/zba/v1/plugins/{id}/ui/sessions` | Read · 需令牌 | `plugins.ui.session.open` | 打开与当前插件代次绑定的受控运行界面会话并签发只读短效资产票据 |
| `DELETE` | `/zba/v1/plugins/{id}/ui/sessions/{sessionId}` | Read · 需令牌 | `plugins.ui.session.close` | 关闭插件运行界面会话并释放代次租约 |
| `GET` | `/zba/v1/plugins/{id}/ui/{sha256}/{ticket}/{*asset}` | Read · 票据或令牌 | `plugins.ui.asset` | 按发布 SHA-256 提供只读、摘要核验且带严格 CSP 的包内静态 UI 资源（缺失返回 404 `no-store`） |
| `POST` | `/zba/v1/plugins/bundle/preview` | Admin · 需令牌 | `plugins.bundle.preview` | 只读预览多包精确依赖组合升级/切换的依赖闭包与反向依赖影响 |
| `POST` | `/zba/v1/plugins/bundle/apply` | Admin · 需令牌 | `plugins.bundle.apply` | 以预览绑定与幂等键原子暂存并应用多包精确依赖组合 |
| `GET` | `/zba/v1/providers/{key}/models` | Read · 需令牌 | `providers.models` | 发现某个已保存供应商路由的上游模型列表 |
| `GET` | `/zba/v1/mcp/servers` | Read · 需令牌 | `mcp.servers.list` | 读取环境变量锁定与控制台托管的 MCP 服务器及已发现工具清单（不回显密钥） |
| `POST` | `/zba/v1/mcp/servers/save` | Admin · 需令牌 | `mcp.servers.save` | 创建或更新一个控制台托管 Streamable HTTP MCP 服务器（带 CAS、SSRF 校验与只写 Bearer 令牌） |
| `POST` | `/zba/v1/mcp/servers/delete` | Admin · 需令牌 | `mcp.servers.delete` | 删除一个控制台托管 MCP 服务器（带 CAS，env 锁定条目返回 409） |
| `POST` | `/zba/v1/mcp/servers/test` | Admin · 需令牌 | `mcp.servers.test` | 探活测试 MCP 服务器连接并发现工具候选列表（强制经 SSRF 校验，不落盘） |
| `POST` | `/zba/v1/mcp/reload` | Admin · 需令牌 | `mcp.reload` | 原子热替换并刷新托管 MCP 工具目录 |
| `GET` | `/zba/v1/permissions/roles` | Read · 需令牌 | `permissions.roles.get` | 读取跨平台群组/私聊 RBAC 角色绑定（展示字段脱敏，附带编辑原值） |
| `POST` | `/zba/v1/permissions/roles/save` | Admin · 需令牌 | `permissions.roles.save` | 保存跨平台 RBAC 角色绑定（CAS + 领域校验 + 热更新解析器） |
| `GET` | `/zba/v1/scheduler/jobs` | Read · 需令牌 | `scheduler.jobs.list` | 读取持久化定时与提醒任务快照（含作用域脱敏标识） |
| `POST` | `/zba/v1/scheduler/save` | Admin · 需令牌 | `scheduler.jobs.save` | 创建或更新定时/提醒任务（CAS、幂等键与 QQ 官方被动拦截） |
| `POST` | `/zba/v1/scheduler/delete` | Admin · 需令牌 | `scheduler.jobs.delete` | 删除定时/提醒任务（CAS 与幂等键） |
| `POST` | `/zba/v1/scheduler/runs` | Read · 需令牌 | `scheduler.runs.list` | 有界查询（按 jobId/limit）定时执行与防重放账本历史 |
| `GET` | `/zba/v1/todos` | Admin · 需令牌 | `todos.list` | 读取个人专属待办清单（严格限工作台与私有作用域） |
| `POST` | `/zba/v1/todos/save` | Admin · 需令牌 | `todos.save` | 创建、更新或完成个人待办（支持到期提醒联动与完成级联取消） |
| `POST` | `/zba/v1/todos/delete` | Admin · 需令牌 | `todos.delete` | 删除个人待办并级联取消已绑定的定时提醒 |
| `GET` | `/zba/v1/workspace/messages` | Admin · 需令牌 | `workspace.messages.read` | 读取本人工作台 `workspace:owner` 专属消息流（绝不暴露群聊正文） |
| `POST` | `/zba/v1/workspace/messages/send` | Admin · 需令牌 | `workspace.messages.send` | 向 `workspace:owner` 发送对话/后台任务提示或受控文档附件（≤ 10 MiB，按路由放宽请求体上限至 15 MiB） |
| `POST` | `/zba/v1/workspace/messages/clear` | Admin · 需令牌 | `workspace.messages.clear` | 清空本人 `workspace:owner` 工作台会话缓存 |
| `GET` | `/zba/v1/workspace/identity` | Read · 需令牌 | `workspace.identity.read` | 读取 ADR-0006 可选跨平台本人身份关联与共享开关状态 |
| `POST` | `/zba/v1/workspace/identity/toggle` | Admin · 需令牌 | `workspace.identity.toggle` | 启停跨平台本人身份关联及待办/知识库/偏好共享项 |
| `GET` | `/zba/v1/ops/backup` | Read · 需令牌 | `ops.backup.status` | 读取每日热备调度状态、过期判定与运维水位 |
| `POST` | `/zba/v1/ops/backup` | Admin · 需令牌 | `ops.backup.run` | 立即执行一次受控 SQLite 热备 |
| `GET` | `/zba/v1/ops/health-report` | Read · 需令牌 | `ops.health_report.status` | 读取服务器健康日报配置、目标与下次运行时刻 |
| `POST` | `/zba/v1/ops/health-report` | Admin · 需令牌 | `ops.health_report.run` | 预览或立即发送一次健康日报 |
| `GET` | `/zba/v1/ops/deploy` | Read · 需令牌 | `ops.deploy.status` | 读取面板一键部署开关与镜像/产物状态 |
| `POST` | `/zba/v1/ops/deploy/upload` | Admin · 需令牌 | `ops.deploy.upload` | 上传 gzip 打包发布产物以重建宿主镜像 |
| `POST` | `/zba/v1/ops/deploy/url` | Admin · 需令牌 | `ops.deploy.url` | 从 http(s) 地址拉取发布产物执行部署 |
| `POST` | `/zba/v1/ops/deploy/rollback` | Admin · 需令牌 | `ops.deploy.rollback` | 回滚容器至上一个本地保留镜像标签 |
| `POST` | `/zba/v1/ops/restart` | Admin · 需令牌 | `ops.restart` | 触发受控宿主进程重启 |
| `GET` | `/zba/v1/ops/tools` | Read · 需令牌 | `ops.tools.list` | 只读工具目录、MCP 分列与会话策略计数摘要 |
| `GET` | `/zba/v1/ops/dashboard` | Read · 需令牌 | `ops.dashboard.read` | 只读运行仪表盘汇总与当前心情摘要（不含聊天正文） |
| `GET` | `/zba/v1/ops/participation` | Read · 需令牌 | `ops.participation.read` | 只读参与状态机快照（会话键脱敏、不含正文） |
| `GET` | `/zba/v1/ops/local` | Read · 需令牌 | `ops.local.status` | 读取本地通道开关与脱敏元数据出箱形状 |
| `POST` | `/zba/v1/ops/local/message` | Admin · 需令牌 | `ops.local.inject` | 经白名单与统一入站链路注入一条本地消息 |
| `POST` | `/zba/v1/ops/qqlogin` | Admin · 需令牌 | `ops.qqlogin.snapshot` | 通过 NapCat WebUI 代理获取 QQ 登录二维码状态与可选 SVG |
| `GET` | `/zba/v1/ops/agent/status` | Read · 需令牌 | `ops.agent.status` | 读取服务器内置 Agent 能力与 Docker 可用状态 |
| `GET` | `/zba/v1/ops/stickers` | Read · 需令牌 | `ops.stickers.status` | 读取表情包库计数与巡检状态（只给数值形状） |
| `POST` | `/zba/v1/ops/stickers/curate` | Admin · 需令牌 | `ops.stickers.curate` | 将一次性表情包库自巡检排入后台队列 |
| `GET` | `/zba/v1/ops/conversations` | Admin · 需令牌 | `ops.conversations.list` | 列出脱敏会话元数据（不含历史聊天消息正文） |
| `POST` | `/zba/v1/ops/conversations/action` | Admin · 需令牌 | `ops.conversations.action` | 执行会话改名、清空、删除或受白名单门控代发 |
| `GET` | `/zba/v1/diagnostics/voice` | Read · 需令牌 | `diagnostics.voice.health` | 查询云端 TTS 健康状态与可用音色列表 |
| `POST` | `/zba/v1/diagnostics/voice/test` | Admin · 需令牌 | `diagnostics.voice.test` | 合成试听 WAV 音频片段（仅返回受控诊断数据，不发群） |
| `POST` | `/zba/v1/diagnostics/music/qr` | Admin · 需令牌 | `diagnostics.music.qr` | 向自建网易云接口请求扫码登录二维码 |
| `POST` | `/zba/v1/diagnostics/music/qr/check` | Admin · 需令牌 | `diagnostics.music.qr_check` | 轮询网易云扫码状态并在 803 时安全持久化密钥库 cookie |
| `POST` | `/zba/v1/diagnostics/music/test` | Admin · 需令牌 | `diagnostics.music.test` | 执行音乐搜索、歌词与音源链路诊断自测 |
| `POST` | `/zba/v1/diagnostics/search` | Admin · 需令牌 | `research.test` | 执行联网搜索或网页正文抽取自测（受 SSRF 门禁约束） |
| `GET` | `/zba/v1/agent/sessions` | Read · 需令牌 | `agent.sessions.list` | 列出 `workspace:owner` 持久 Agent 会话与软上限告警状态 |
| `POST` | `/zba/v1/agent/sessions` | Admin · 需令牌 | `agent.sessions.create` | 新建 `workspace:owner` 持久 Agent 会话（需幂等键） |
| `POST` | `/zba/v1/agent/sessions/search` | Read · 需令牌 | `agent.sessions.search` | 仅限 `workspace:owner` 的受权字面子串检索（`limit <= 200`；查 `chat_agent` 返回 `403`） |
| `PATCH` | `/zba/v1/agent/sessions/default-approval-mode` | Admin · 需令牌 | `agent.sessions.defaultApprovalMode.update` | 设置新建 `workspace:owner` 会话的全局默认权限模式（`tool_level` / `full_access`） |
| `POST` | `/zba/v1/agent/sessions/{id}/prompt` | Admin · 需令牌 | `agent.sessions.prompt` | 启动空闲 WorkConsole 会话执行轮次（运行中返回 `409 session_busy`） |
| `GET` | `/zba/v1/agent/sessions/{id}/inputs` | Read · 需令牌 | `agent.sessions.inputs.list` | 读取会话待消费驱动输入队列 |
| `POST` | `/zba/v1/agent/sessions/{id}/inputs` | Admin · 需令牌 | `agent.sessions.inputs.enqueue` | 向队列追加 `steer`、`followup` 或 `prompt` 输入 |
| `POST` | `/zba/v1/agent/sessions/{id}/inputs/reorder` | Admin · 需令牌 | `agent.sessions.inputs.reorder` | 重排待消费输入队列顺序 |
| `PATCH` | `/zba/v1/agent/sessions/{id}/inputs/{inputId}` | Admin · 需令牌 | `agent.sessions.inputs.update` | 编辑待消费输入正文或升级为 `steer` 引导 |
| `DELETE` | `/zba/v1/agent/sessions/{id}/inputs/{inputId}` | Admin · 需令牌 | `agent.sessions.inputs.delete` | 取消并移除待消费输入项 |
| `POST` | `/zba/v1/agent/sessions/{id}/continue` | Admin · 需令牌 | `agent.sessions.continue` | 在空闲会话上继续消费排队输入 |
| `POST` | `/zba/v1/agent/sessions/{id}/stop` | Admin · 需令牌 | `agent.sessions.stop` | 取消当前活跃 Agent Run |
| `POST` | `/zba/v1/agent/sessions/{id}/compact` | Admin · 需令牌 | `agent.sessions.compact` | 对空闲会话执行无损 Compaction 摘要检查点 |
| `POST` | `/zba/v1/agent/sessions/{id}/fork` | Admin · 需令牌 | `agent.sessions.fork` | 基于指定序号分叉出独立无 IM 绑定的会话副本 |
| `POST` | `/zba/v1/agent/sessions/{id}/archive` | Admin · 需令牌 | `agent.sessions.archive` | 归档指定 WorkConsole 会话 |
| `POST` | `/zba/v1/agent/sessions/{id}/restore` | Admin · 需令牌 | `agent.sessions.restore` | 恢复已归档的 WorkConsole 会话 |
| `PATCH` | `/zba/v1/agent/sessions/{id}/approval-mode` | Admin · 需令牌 | `agent.sessions.approvalMode.update` | 切换 `workspace:owner` 会话权限模式（`tool_level` / `full_access`，仅对后续新工具生效并由子代理继承） |
| `PATCH` | `/zba/v1/agent/sessions/{id}/target` | Admin · 需令牌 | `agent.sessions.target.update` | 空闲时热切换 `workspace:owner` 会话的执行节点 `targetId` 与工作目录 `cwd`（运行中返回 `409 session_busy`） |
| `GET` | `/zba/v1/agent/directories` | Admin · 需令牌 | `agent.directories.list` | 只读枚举执行目标下的安全直接子目录与推荐工作区根路径（严禁返回普通文件名，过滤常见私密目录） |
| `GET` | `/zba/v1/agent/sessions/{id}/stream` | Admin · 需令牌 | `agent.sessions.stream` | 通过 Fail-Closed Bearer-SSE 实时推流 Agent 会话运行事件（支持 `afterSeq` 环形补齐） |
| `GET` | `/zba/v1/agent/sessions/{id}/rollout` | Read · 需令牌 | `agent.sessions.rollout` | 按 Compaction 纪元与游标分页读取 Rollout 轨迹（`limit <= 200`） |
| `GET` | `/zba/v1/agent/sessions/{id}/attempts` | Read · 需令牌 | `agent.sessions.attempts` | 读取模型调用尝试与协议回退诊断列表（`limit <= 200`） |
| `GET` | `/zba/v1/agent/sessions/{id}/subagents` | Read · 需令牌 | `agent.sessions.subagents.list` | 列出当前根会话直属 1 层异步子代理列表 |
| `POST` | `/zba/v1/agent/sessions/{id}/subagents/{childId}/control` | Admin · 需令牌 | `agent.sessions.subagents.control` | 控制指定子代理（`send`/`followup`/`steer`/`stop`/`archive`） |
| `GET` | `/zba/v1/wakes` | Admin · 需令牌 | `wakes.list` | 列出已注册 Wake 端点（不回显明文 Secret，仅给掩码前缀） |
| `POST` | `/zba/v1/wakes` | Admin · 需令牌 | `wakes.create` | 为根会话创建受控 Wake 端点（默认停用，仅响应返回一次明文 Secret） |
| `PATCH` | `/zba/v1/wakes/{id}` | Admin · 需令牌 | `wakes.update` | 更新 Wake 端点名称、鉴权模式、启停状态或限流缓冲参数 |
| `DELETE` | `/zba/v1/wakes/{id}` | Admin · 需令牌 | `wakes.delete` | 删除 Wake 端点并吊销关联凭据 |
| `POST` | `/zba/v1/wakes/{id}/rotate-secret` | Admin · 需令牌 | `wakes.rotateSecret` | 轮换 Wake 端点密钥并一次性返回新明文 Secret |
| `POST` | `/zba/v1/wakes/{id}/trigger` | **独立 Endpoint Secret** | `wakes.trigger` | 外部事件唤醒触发（Bearer / HMAC-SHA256，严禁混用 ZBA 令牌；默认停用 `403`、归档 `409`、超频 `429`） |
| `GET` | `/zba/v1/execution-nodes` | Read · 需令牌 | `executionNodes.list` | 查看 Phase E 远端 `.NET 10 NativeAOT` 执行节点状态、Server Pin 与活跃临时授权数（默认关闭时返回 `enabled=false`） |
| `POST` | `/zba/v1/execution-nodes/pairings` | Admin · 需令牌 | `executionNodes.pairing.create` | 为指定 `nodeId` 签发一次性过期配对口令与 Server Pin（未启用返回 `403 execution_nodes_disabled`） |
| `PATCH` | `/zba/v1/execution-nodes/{nodeId}` | Admin · 需令牌 | `executionNodes.update` | 开关单节点的每命令临时 Bearer 回调授权（关闭时立即吊销该节点在途授权） |
| `POST` | `/zba/v1/execution-nodes/{nodeId}/kill` | Admin · 需令牌 | `executionNodes.kill` | 一键断开指定远端节点并立即吊销全部在途命令授权与活跃进程句柄 |
| `POST` | `/zba/v1/execution-nodes/kill-all` | Admin · 需令牌 | `executionNodes.killAll` | 全局 Fail-Closed 熔断开关：作废全部配对口令、吊销全部临时授权并断开所有远端执行节点 |

**安全导入迁移（#152 M2）**：新增只读发现与预览仍要求 Admin 身份。`previewId` 绑定完整技术清单、来源快照、调用者与安装状态代际，有效期 10 分钟；来源、候选、依赖或代际变化须重新预览。首次确认在回执预留和 ZIP 下载前校验预览；已完成的同幂等键请求优先回放原回执。新安装在发布 Pending 状态前通过既有配置协调器清除残留启用意图，之后须另行启用。停用不是进程隔离：加载程序集、模块初始化、构造器或属性访问仍可能执行第三方代码，权限声明不构成沙箱。旧 `plugins/sources/resolve` 仅保留只读单候选兼容，不能绕过预览。M2 当时未迁移更新协议；当前 M3 候选补充如下。

**生命周期迁移（#152 M3）**：升级、回滚和卸载都先走 `plugins/lifecycle/preview`；新写请求必须带同一 `previewId` 与显式风险确认，已完成旧请求仍优先回放原回执。预览绑定调用者、完整新旧清单、来源、安装修订、设置修订及启用意图；所有技术字段差异、精确版本依赖和反向依赖都须核对。普通回滚只接受安装记录中的 Previous 与已保存 ZIP；已知失败升级留下 Active + Pending 时，可显式预览恢复到仍可用的 Active，但必须绑定对应调用者的终态失败回执与同一包状态。首次安装失败、仅有 Pending 而无 Active 时，也保留显式预览卸载入口；只能凭同一调用者、同一包状态的终态失败依据确认，并标明未生效安装候选。缺失、过期、未知或进行中的依据不能授权清理；不自动丢弃 Pending。确认时重新核验本地缓存完整性，不把任意旧版本或孤立目录当成可回滚候选，也不把包回滚称为用户数据回滚。配置、秘密引用、用户数据及启用意图不被生命周期操作重写；已保存配置与目标 schema 不兼容时在暂存前阻断，不自动清空或强制迁移。新增 `previousManifest` / `pendingManifest` 仅来自本地安装记录；生命周期预览另绑定并显示当时的 Pending。缺失时不能推断支持普通回滚或失败恢复。生效结果仍以原生回执、安装状态及 `restartRequired` 为准；不自动重启，未知结果必须核对原操作键。

**配置运行态元数据（#146）**：`configuration.read` 可选返回 `runtimeEffects` 数组；每项只有字段地址 `field`（含可选平台策略目标）、`state`（`current` / `restartRequired` / `applyFailed` / `unknown`）以及需重启时的 `restartTarget: "botAgent"`。不包含字段原值、密钥或异常正文，且只为该身份可见的字段提供状态。状态依据当前运行快照和已确认应用结果，不等同于最近一次保存回执；无关字段的成功保存不能清除待重启或应用失败状态。旧服务端缺失元数据、未来未知状态均显示待核对，不能推断为已生效。服务重启或配置改回运行值后，后续读取再确认状态。

**断言**：`tests/BotAgent.ZbaProbe/Program.cs` 校验 OpenAPI 文档与上表的路由表一致 ——
每条声明路由都出现在文档里、文档里没有多余路径、operationId 唯一、405/410/422 语义正确。

---

## 二、宿主保留的最小探针、指标与平台回调（8 条非 ZBA 端点）

> **Stage 6B 退役声明**：旧 `/api/*` 控制面与 `PanelLegacy*.cs` 已全面退役移除（未匹配路径统一返回 `404`）。
> 宿主 `PanelRoutes.cs` 与 `PlatformWebhookRegistry.cs` 仅保留容器健康检查、运维指标、`/favicon.ico` 及外部平台入站 Webhook：

| 方法 | 路径 | 归属 | 用途 |
| :--- | :--- | :--- | :--- |
| `*` | `/favicon.ico` | `PanelRoutes.cs` (ExactFile) | 返回 204 空图标（浏览器无条件请求；旧内置面板页面已移除） |
| `GET` | `/healthz` | `PanelRoutes.cs` (Exact) | 存活探针：**始终 200**，容器 HEALTHCHECK 用它 |
| `GET` | `/readyz` | `PanelRoutes.cs` (Exact) | 就绪探针：聚合所有已启用平台驱动连接状态，全部就绪返回 200，否则 **503** |
| `GET` | `/status` | `PanelRoutes.cs` (Exact) | 宿主运行状态摘要（配口令/面板令牌时需凭证） |
| `GET` | `/metrics` | `PanelRoutes.cs` (Exact) | Prometheus 格式进程内计数器与耗时分位指标 |
| `POST` | `/api/webhooks/feishu` | `PlatformWebhookRegistry.cs` | 飞书声明式外部事件回调入口（验签 + 去重，不属面板控制面） |
| `WS` | `/ws/execution-nodes` | `PlatformWebhookRegistry.cs` | Phase E 远端执行节点反向认证 WebSocket 隧道（`BOTAGENT_EXECUTION_NODES_ENABLED=1` 时启用，一次性配对口令 + Server Pin 双向校验） |
| `POST` | `/execution-nodes/v1/callback` | `PlatformWebhookRegistry.cs` | Phase E 远端命令级 32 字节临时 Bearer Token 回调校验入口（严禁混用 ZBA 令牌） |

**断言**：`tests/BotAgent.ArchitectureProbe` 校验 `PanelRoutes.cs` 每条声明路径都在上表、不存在任何 `PanelLegacy*.cs`、且不再绑定任何旧 `/api/*` 控制面路由。

---

## 三、配置面（不是接口，但常被一起问）

配置有三个层，**优先级从低到高**：

| 层 | 位置 | 谁负责 | 说明 |
| :--- | :--- | :--- | :--- |
| ① compose 层 | `.env` → `docker-compose.yml` 的 `${VAR}` | 部署者 | `.env` **不会自动进容器**，只是 compose 的变量替换；新变量必须同时在 `environment:` 里声明 |
| ② 环境变量层 | 容器内的 `BOTAGENT_*` / `QQCHAT_*` | 部署者 | `BOTAGENT_*` 是规范名、优先；`QQCHAT_*` 兼容旧部署。同名时规范名赢 |
| ③ 面板 + 数据库 | `settings` 表 / ZBA `configuration.*` | 面板使用者 | **这才是真源**：面板保存过一次之后，同名环境变量就不再起作用（面板会提示「已被面板里的设置覆盖」） |

配置键的完整清单见 [README 的配置参考](../README.md#配置参考)；
配置读取与校验的代码事实在 `src/BotAgent.Core/Contracts/AppSettingsSlices.cs`、`AppSettings.*.cs`、
`src/BotAgent.Core/Contracts/PluginSettingCatalog.cs` 与 `src/BotAgent.Headless/Adapters/Persistence/BotConfig.cs`。

---

## 四、改这一页的规矩

1. **加 ZBA 路由** → 先改 `ZbaRoutes.cs` 与 `ZbaOpenApi.cs`，再补上表一行；`ZbaProbe` 会同时校验两边。
2. **加旧 `/api/*` 路由** → 不要加（Stage 6B 已彻底退役旧 `/api/*` 控制面，全部管理控制面统一走 ZBA v1）。
3. **删路由** → 同步删上表对应行，否则 `ArchitectureProbe` 的覆盖断言会红（这是故意的）。
4. **不要**把 OpenAPI 的 schema 抄进这一页 —— 抄一次就开始腐烂，权威版永远是 `/zba/v1/openapi.json`。
