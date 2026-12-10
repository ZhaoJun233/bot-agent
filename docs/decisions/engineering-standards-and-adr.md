# 工程规范与架构决策记录（ADR）索引

简体中文 | [English](engineering-standards-and-adr.en.md)

本文整理 Bot Agent 仓库的工程结构、编码规范与自动化门禁、Git 协作/发版流程、核心技术选型依据，以及全部架构决策记录（ADR）总览；文档总目录见 [文档总目录](../index.md)。

---

## 1. 代码仓目录结构总览（对应 `BotAgent.slnx`）

```text
.
├── BotAgent.slnx                   # .NET 10 解决方案（Core/Engine/Platforms/Model/Storage/Mcp/Panel/Headless + 7 契约 + 9 系统包 + TestKit + 测试工程）
├── Directory.Build.props           # 全仓唯一构建基线与宿主版本真源（Nullable/LangVersion/NuGetAudit/Version）
├── Dockerfile.app                  # 面向 1 GB 低内存主机的纯产物运行时镜像（解压 app.tar.gz）
├── docker-compose.yml              # 全容器编排模板（botagent + napcat）
├── start.sh / stop.sh / status.sh  # Linux 原生运维控制脚本
├── contracts/                      # 7 个 SPI 2.0 契约工程（纯 DTO/接口）+ 共享前端呈现/配额声明
├── packages/                       # 9 个宿主内置系统/平台驱动包（C# 后端 + distribution.json 模板；13 个功能插件已迁至官方市场）
├── src/
│   ├── BotAgent.Core/              # 领域模型、纯状态机、策略/Profile 解析、契约与纯规则验证（不碰持久化/网络）
│   ├── BotAgent.Engine/            # 对话编排、回复节奏调度器、审批用例、任务运行时与协调器
│   ├── BotAgent.Platforms/         # OneBot v11、QQ 官方、飞书（WS/Webhook/加解密）与本地演练场驱动（仅依赖 Core）
│   ├── BotAgent.Model/             # OpenAI / Anthropic / Gemini 兼容 LLM 客户端、提示词组装与流式解析
│   ├── BotAgent.Storage/           # SQLite 数据库（AppDatabase）、WAL 迁移、BM25 知识库与隔离 JSON 账本
│   ├── BotAgent.Mcp/               # MCP Streamable HTTP 协议客户端与连接/调用生命周期管理
│   ├── BotAgent.Panel/             # ZBA v1 HTTP 契约模型、路由表、OpenAPI 生成器与适配边界（仅依赖 Core）
│   ├── BotAgent.Headless/          # 无界面运行宿主、CompositionRoot 分域装配与 Kestrel 入站路由
│   ├── BotAgent.TestKit/           # 随 plugin-sdk 分发的插件离线测试工具包（TestKitHarness / FakeClock 等）
│   └── web/                        # Vue 3 + TypeScript + Vite 管理控制台与沙箱 iframe 桥接（完全静态化部署）
├── tools/
│   ├── BotAgent.PluginBundle/      # 插件产物打包工具
│   ├── BotAgent.OfficialIdentityMigration/  # QQ 官方身份兼容迁移工具
│   ├── BotAgent.ExecutionNode/     # Phase E 远端 .NET 10 NativeAOT Execution Node Worker
│   ├── mask-cjk.py                 # 排障日志中文遮蔽脱敏脚本
│   └── gencert.sh                  # 本地调试用自签 TLS 证书生成脚本
├── tests/
│   ├── BotAgent.ArchitectureProbe/ # 毫秒级结构/依赖/大文件/版本/CI/文档链接棘轮门禁
│   ├── BotAgent.IntegrationHarness/# 进程级端到端合成测试套件（99 个独立场景标签 / 101 项注册，S1–S178 矩阵）
│   └── *Probe/                     # 41 个专项白盒探针与评测工程（含 ArchitectureProbe、ExecutionNodeProbe、PipelineEval 与 Python ServerFilesProbe）
└── docs/
    ├── index.md / index.en.md      # 统一文档中心总目录
    ├── glossary.md                 # 全仓领域术语与安全不变量词汇表
    ├── domain/                     # 核心业务规则与领域说明（含 .en.md 镜像）
    ├── storage/                    # 数据库表结构与持久化设计（含 .en.md 镜像）
    ├── architecture/               # 模块边界、平台解析、前端设计系统与插件契约文档
    ├── decisions/                  # ADR 0001–0017 与本文档（含 .en.md 镜像）
    └── operations/                 # 部署、CI 门禁、迁移、恢复演练、回滚与运维手册（含 .en.md 镜像）
```

---

## 2. 编码规范与自动化架构护栏

仓库通过 [`Directory.Build.props`](../../Directory.Build.props) 与 [`BotAgent.ArchitectureProbe`](../../tests/BotAgent.ArchitectureProbe/Program.cs) 将关键约束固化为不可绕过的自动门禁：

### 2.1 编译与依赖门禁（`Directory.Build.props`）

- **全仓统一 C# 特性**：`<LangVersion>latest</LangVersion>`、`<Nullable>enable</Nullable>`、`<ImplicitUsings>enable</ImplicitUsings>`、`<Deterministic>true</Deterministic>`。
- **传递性 NuGet 高危漏洞即错误**：`<NuGetAudit>true</NuGetAudit>`、`<NuGetAuditMode>all</NuGetAuditMode>`、`<NuGetAuditLevel>high</NuGetAuditLevel>`，且将 `NU1903`、`NU1904` 设为编译错误。
- **禁止污染构建基线**：不得在 `Directory.Build.props` 写入 `Import`、`Compile`、`ProjectReference` 或 `Condition`；全仓宿主版本以该文件单一 `<Version>` 为准（仅 `build/release-projects.json` 精确登记的独立契约/包可自带版本，如已登记）。

### 2.2 架构与代码尺度棘轮（`ArchitectureProbe`）

| 护栏项 | 强制规则 | 相关参考 |
| :--- | :--- | :--- |
| **工程依赖拓扑** | 严格遵循无环单向依赖（例如 `BotAgent.Panel` 仅引用 `Core`、`BotAgent.Platforms` 仅引用 `Core`），禁止宿主兼容入口重新复制 SQL/文件 IO | [组合根拆分 ADR](0001-composition-root-assembly-split.md) |
| **方法长度棘轮** | `src/` 下单个方法长度严格受棘轮上限约束（当前基线 ≤ 193 行，全仓最大源文件 `MaxFileLines` ≤ 1355 行），新增复杂分支必须提炼辅助方法 | `BotAgent.ArchitectureProbe` |
| **大文件管控** | 超过 1000 行的源文件禁止为凑数做机械切分；改动前需做边界审查 | [`Baseline.cs`](../../tests/BotAgent.ArchitectureProbe/Baseline.cs) |
| **文档与接口同步** | ① Git 跟踪及新增 `.md` 文件内所有仓库相对链接必须真实存在；② 3 对核心文档（`README`/`CONTRIBUTING`/`SECURITY`）必须中英成对；③ `PanelRoutes.cs` 与 ZBA 路由声明必须 100% 收录于 [接口地图](../api-surface.md) | [接口地图](../api-surface.md) |
| **镜像可复现性** | 除本仓产物标签外，所有 `Dockerfile` / `docker-compose.yml` 基础镜像必须带 `@sha256:` digest | [`Dockerfile.app`](../../Dockerfile.app) |
| **前端与沙箱规范** | Vue 3.5 + TypeScript 6 + Vite 8：`npm run typecheck && npm run test:unit` 必过；Bearer 令牌仅存内存；沙箱 iframe 必须兼容 `origin === "null"` 并在卸载时清理监听 | [`src/web/README.md`](../../src/web/README.md) |
| **隐私与脱敏守卫** | 测试只允许使用合成数据；公开镜像同步前必过黑名单扫描、按类别正则审计及远端克回复检两道闸门 | [贡献指南](../../CONTRIBUTING.md) |

### 2.3 棘轮演进路线与外部插件签名治理

1. **架构棘轮演进与大文件拆分计划**：`Baseline.cs` 严格遵循“只降不升”原则，现已随实测将 `MaxFileLines` 从 1643 收紧至 **1355**（`OpenAiClient.cs`；`ConfigurationStore.cs` 降至 851、`SettingsStore.cs` 降至 750）、`LongestMethodAnywhere` 从 198 收紧至 **193**（`ReplyDelivery.cs:SendAsync`）；`v2.x` 演进目标将 `LongestMethodAnywhere` 进一步收紧至 **≤ 180** 行。超大文件（`ConfigurationStore.cs`、`SettingsStore.cs`、`OpenAiClient.cs` 等）只做职责隔离重构并附同组 `IntegrationHarness` 等价证据，严禁机械切分 `partial class`。
2. **社区/外部插件签名密钥与准入治理流程**：内置受信任包强制核对宿主嵌入的 SHA-256 摘要（`HostPluginBundle`）；外部/社区包安装前须通过清单 + SHA-256 摘要校验、显式 `TrustAcknowledged` 确认与最小权限/流出面声明审查，进入精选目录前由维护者执行离线签发校验与代码安全审计（签名与发布密钥离线保管并按年轮换）。一旦发现私钥泄漏或恶意包，经受控治理清单 `governance.json` 标记 `status: "revoked"`（支持精确 `(id, version, sha256)` 或全哈希拦截），由 `PluginGovernanceService` 粘性持久保留并执行 Fail-Closed 拦截（`409 plugin_governance_revoked`）。

---

## 3. Git 协作与发版变更流程

私有开发工作树与公开镜像（`dev` → `main`）严格分离，严禁将未脱敏源码分支直接 `git push` 至公开仓库。

```mermaid
flowchart LR
    A["从 dev 切短命特性分支<br/>feat/* · fix/* · docs/*"] --> B["编码 + 本地验证<br/>探针 / Harness / 前端单测 & E2E"]
    B --> C["规范提交本地 commit<br/>Conventional Commits"]
    C --> D["运行公开脱敏发布脚本<br/>push-desensitized.py --branch dev"]
    D --> E["公开 dev 跑满 13 项 CI<br/>Build & Probes / Web / E2E / IT / Win"]
    E --> F["PR：dev → main<br/>评审合入（禁止强推 main）"]
    F --> G["在已验证 main 提交打版本 Tag<br/>vX.Y.Z == Directory.Build.props"]
    G --> H["Tag CI 产出 Linux x64 产物包<br/>Release + 留存双份回滚点部署"]
```

- **提交规范**：遵循 Conventional Commits（`feat(scope): ...`、`fix(scope): ...`、`docs(scope): ...`），单提交聚焦单一问题。
- **重构 PR 纪律**：必须附带重构前后同一组 `IntegrationHarness` 场景（ID、通过数、差异项）输出对比，且**禁止在重构 PR 内顺带修改断言**。
- **13 个 CI 执行 Job（`cd.yml` 校验其中 10 项必需汇总门禁）**：`Build and synthetic probes`、`Official delivery recovery on Windows`、`Web build and browser tests`、Playwright 浏览器矩阵（Chromium/Firefox/WebKit 3 shard + summary）与 3 组集成场景矩阵必须全绿（见 [`.github/workflows/ci.yml`](../../.github/workflows/ci.yml) 与 [`CONTRIBUTING.md`](../../CONTRIBUTING.md)）。

---

## 4. 关键技术选型依据

| 领域 | 当前技术选型 | 核心选型依据与边界取舍 |
| :--- | :--- | :--- |
| **后端运行时** | .NET 10 无界面模块化单体（`BotAgent.Headless`） | 编译期确定性、AOT/低 RSS 友好的服务模式，避免在 1 GB 服务器上运维微服务网格，同时用 `contracts/` + `src/` 工程引用维持清晰边界 |
| **持久化存储** | SQLite（WAL） + Schema v19 增量表与 `meta` JSON 账本 | 零外部数据库进程，单文件 `VACUUM INTO` 热备易回滚；v16–v19 新增持久 Agent Session 内核、环境快照、工具级审批挂起、1 层异步子代理与受控 Wake 端点表，扩展配置状态继续使用 CAS `meta` JSON 账本 |
| **控制面板与协议** | Vue 3 独立静态 SPA（`/web/`）+ ZBA v1 Bearer HTTP 契约 | 宿主不再内嵌 HTML 减少二进制耦合；`/zba/v1/openapi.json` 由统一路由表生成保证契约单一真源；无令牌默认 `503` Fail-Closed |
| **插件体系** | 7 契约（SPI 2.0）+ 9 内置 `system.*` 包 + 13 官方市场功能插件 + 沙箱 iframe（`origin === "null"`） | 宿主只内置 `system.*` 核心与平台驱动；13 个 `preset.feature.*` 插件由 `ZhaoJun233/bot-agent-plugins` 按需分发并经 `OfficialPresetPolicy` 收口权限与兼容旧状态；扩展 UI 沙箱隔离宿主 DOM 与令牌 |
| **容器发布形态** | 开发机发布 `app.tar.gz` + [`Dockerfile.app`](../../Dockerfile.app) | 规避 1 GB 机器运行 `dotnet publish` 挤爆 Swap 的线上事故，把构建资源消耗留在开发机/CI |

---

## 5. 架构决策记录（ADR）总表

| ADR | 标题与状态 | 核心决策与不变量摘要 | 文档链接 |
| :--- | :--- | :--- | :--- |
| **ADR-0001** | 装配根按能力域拆分（#110） | 将 `CompositionRoot` 按生命周期阶段（基础存储 → 服务图 → 平台入站 → 控制面 → 启动收尾）显式拆分为分部文件，禁止反向依赖与隐式初始化顺序漂移 | [0001-composition-root-assembly-split.md](0001-composition-root-assembly-split.md) |
| **ADR-0002** | 任务与执行状态模型（#114） | 在领域层确立 `AgentTaskState`（9 状态、5 终态不可逆）与纯函数转移表 `AgentTaskTransitions`；`TimedOut` 对 ZBA 投影为 `Failed(errorCode=timeout)` | [0002-agent-task-runtime.md](0002-agent-task-runtime.md) |
| **ADR-0003** | 任务台账持久化与重启恢复（#116） | 新增 `agent_tasks` 仅记录形状与计数（不存正文），Schema 11→12；重启时通过 `boot_seq` 将在途任务收口为 `Unknown`，**严禁自动重放** | [0003-agent-task-persistence.md](0003-agent-task-persistence.md) |
| **ADR-0004** | 统一记忆的内置核心与逐事实授权（#153） | 复用事实而非合并聊天历史；记忆由内置核心强制执行“本人、逐事实、逐版本、逐目标会话”授权，停用/撤销/遗忘三态不可混用 | [0004-unified-memory-authorization.md](0004-unified-memory-authorization.md) |
| **ADR-0005** | 记忆敏感度分级与工具流出面共存矩阵 | 取代粗粒度布尔禁用锁，按 `MemorySensitivityTier`（`None`/`SameScopeProfile`/`StylePreference`/`PersonalFact`/`LegacyProfile`）× `ToolEgressClass`（0–4）执行二维 Fail-Closed 裁决；同源本会话画像按 L1 保守只读放行，L2 严禁外网检索，L3 全拒 | [0005-memory-tool-coexistence-taint-tiers.md](0005-memory-tool-coexistence-taint-tiers.md) |
| **ADR-0006** | 可选的显式跨平台本人身份关联边界 | 默认关闭；禁止昵称/ID 推测合并；仅限两端可信私聊经 120s 内存 HMAC 挑战绑定 `CanonicalPersonId`；绝不共享聊天记录、RBAC、审批或管理员权 | [0006-optional-cross-platform-identity-linking.md](0006-optional-cross-platform-identity-linking.md) |
| **ADR-0007** | 写工具审批闭环、社区插件能力开关与 Stage 2 ABI 兼容策略 | `knowledge` 写工具入 `realApprovableIds`、防伪造 `reply` 确认与低适合度误杀、建单前冻结参数校验；放行插件自定义非保留 `FeatureKey`；保持 `ToolCategory` 7 值及 19 契约 ABI SHA-256 不变（推迟 `KnowledgeWrite` 至 Stage 6） | [0007-write-tool-approval-and-plugin-capability-policy.md](0007-write-tool-approval-and-plugin-capability-policy.md) |
| **ADR-0008** | SQLite 增量持久化、IO 隔离抗压、显式轮次上下文与逆序停机 | 登记 `AppDatabase.cs` 7 组职责清单；引入 `IConversationBatchRepository` 增量写与 WAL 上限/checkpoint、OneBot `Channel(512, DropOldest)` 与 `echo` 直通、轨迹 256 异步队与 SSE 32/64/5s 背压、不可变 `TurnExecutionContext` 及 `IHostedComponent` 6 阶段逆序停机；零改 `SharedContracts` 与既有断言 | [0008-incremental-persistence-io-isolation-and-turn-context.md](0008-incremental-persistence-io-isolation-and-turn-context.md) |
| **ADR-0009** | 平台主干反转、`PlatformEvent` 树、出站拦截链与结构化 `MessageSegment` | 主干反转至 `IPlatformAdapter`/`IPlatformMessenger`/`IPlatformEventBus`，确立不可变 `PlatformEvent` 树消灭假消息，升级多实例 `IPlatformDriverContribution` 与 4 平台包真实工厂，建立 4 层出站装饰器链与聚合 `/readyz`，并锁定 Stage 5B `MessageSegment` 与平滑增量 SQLite 演进 | [0009-platform-trunk-inversion-and-message-segments.md](0009-platform-trunk-inversion-and-message-segments.md) |
| **ADR-0010** | 统一入站传输驱动与精简 Kestrel 准入裁决 | 固化 Stage 4 Q3 Linux x86_64 实测裁决（`PASS_ADMIT_KESTREL`：`+8.26 MiB` RSS / `+47.5 ms` 冷启动），锁定 Stage 5C `IInboundHttpServer`/`IPlatformWebhookRegistry`、零 MVC 精简 `KestrelServer` 及 `Dockerfile.app` `aspnet:10.0` digest 切换约束 | [0010-unified-inbound-transport-driver.md](0010-unified-inbound-transport-driver.md) |
| **ADR-0011** | 分层插件 SPI 2.0、旧控制面分步退役、配置瘦身与 `BotAgent.TestKit` | 登记全仓 9 个 `> 1000` 行源文件职责边界，锁定 Stage 6 三批次演进（6A Harness 迁 `/zba/v1/*`、6B 旧 `/api/*` 退役与 `ConfigurationStore`/`SettingsStore <= 1000`、`MaxFileLines 1591 -> 1355`、6C 19→7 契约 `2.0.0` 与 `BotAgent.TestKit` 随 SDK 分发），坚守 Q8–Q11 与 Fail-Closed 边界 | [0011-plugin-spi-v2-legacy-retirement-and-testkit.md](0011-plugin-spi-v2-legacy-retirement-and-testkit.md) |
| **ADR-0012** | 持久 Agent Session 内核、输入队列与 SQLite Schema v16 增量演化 | 清理已退役 `pi`/`Device` 死代码、拆分 `AgentCommandService`/`ServerAgentRunner`，确立 SQLite `v16` 四张持久会话表、一次性只读导入、`AgentSessionCoordinator` 5 类队列原语、Compact/Fork 与 Q8 分级留存 | [0012-persistent-agent-session-kernel-and-input-queue.md](0012-persistent-agent-session-kernel-and-input-queue.md) |
| **ADR-0013** | `IExecutionTarget` 抽象、环境快照、原生 Tool Calling 与工具级审批（v17） | 抽象 `LocalContainerExecutionTarget`（`edit_file` / 有界异步 `write_stdin`）并将 `ServerAgentRunner` 移出 `FileIoAllowedFiles`；确立确定性 `EnvironmentSnapshot` 与 Q6 `SKILL.md`/`AGENTS.md` 边界、`AgentExecutionLoop` + `AgentModelClient`（原生工具调用与可观测 JSON 回退）及 Schema `v17` 工具级挂起/恢复审批 | [0013-execution-target-env-snapshot-native-tools-and-tool-approval.md](0013-execution-target-env-snapshot-native-tools-and-tool-approval.md) |
| **ADR-0014** | 1 层持久异步子代理、受权历史检索与 WorkConsole 统一会话（v18） | 新增 `agent_subagents` 与禁套娃触发器 `trg_agent_subagents_no_nesting`，锁定 Q7 仅限根 Owner 派生、只读默认+禁 IM `send_message`、允许模型白名单校验与终态幂等唤醒；开放仅限 `workspace:owner` 的 `/zba/v1/agent/sessions*` 19 条控制面路由，并统一 `WorkspaceService` 历史 | [0014-single-layer-subagents-authorized-search-and-workconsole-transcript.md](0014-single-layer-subagents-authorized-search-and-workconsole-transcript.md) |
| **ADR-0015** | 定时任务来源/执行/投递解耦与受控 Wake 端点（v19） | 扩展 `ScheduledJobRecord` 来源/执行/投递三元解耦与 QQ 官方投递边界守卫；新增 `agent_wake_endpoints`/`agent_wake_batches`、`trg_agent_wake_no_subagent`、默认关闭与独立高熵 Secret 鉴权（严禁混用 ZBA 令牌）、防洪限流、跨重启幂等与归档级联停用 | [0015-scheduler-decoupling-and-controlled-wake-endpoints.md](0015-scheduler-decoupling-and-controlled-wake-endpoints.md) |
| **ADR-0016** | POC 门控的远端 `.NET 10 NativeAOT` Execution Node（v2.4） | 默认关闭 `BOTAGENT_EXECUTION_NODES_ENABLED`，新增零反射单文件 NativeAOT Worker（出站 WS + Server Pin + 一次性配对口令 + WorkRoot containment）、32 字节命令级内存 Bearer Token（完成/断连/关停/kill 即时作废）、`switch_target` 句柄亲和及 POC 内存门禁（禁用 `<= 5 MiB`、在线 `<= 15 MiB`） | [0016-remote-nativeaot-execution-node.md](0016-remote-nativeaot-execution-node.md) |
| **ADR-0017** | 彻底清理兼容旧名、启动期 Fail-Closed 守卫与归零重发 `v0.1.0` | 补齐 108 项 `BOTAGENT_*`、切除 149 项旧前缀变量 与 4 项死变量并设启动 Fail-Closed 拒启；Schema `v19 → v20` 将旧凭据引用迁为 `env:BOTAGENT_API_KEY`；日志/热备切 `botagent.*`；双仓删旧 Release/Tag/GHCR 并重发 `v0.1.0`（SPI `2.0.0` / Tier B 兼容层与 既有协议端容器 不动） | [0017-legacy-naming-retirement.md](0017-legacy-naming-retirement.md) |

### 新增 ADR 约定

1. 涉及跨模块数据流、状态机变更、持久化格式升级或安全模型调整时，必须在改动落入 `main` 前新建 `docs/decisions/000N-<slug>.md`。
2. 至少包含：**状态与关联组件**、**背景与问题**、**决策摘要与不变量**、**不可破坏的语义（及守护它的探针/场景）**、**明确不做的事项**，并同步更新本索引表。
