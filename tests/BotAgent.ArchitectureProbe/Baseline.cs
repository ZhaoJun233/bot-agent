namespace BotAgent.ArchitectureProbe;

/// <summary>
/// 棘轮基线：**只允许往下调，不允许往上抬**（往上抬 = 放宽架构约束，等于把护栏拆了）。
/// 每次重构变小了，跑 <c>--print</c> 拿到实测值，把这里的数字改小（探针会在“可下调”里提示）。
/// 基线日期：2026-09-22（architecture-optimization.md 批次 0 建立）。
/// </summary>
internal static class Baseline
{
    // R3-source-guard-v1：当前必需工程；未来工程只有实际出现后才检查，不把缺席写成已完成。
    public static readonly IReadOnlyList<string> RequiredProjects = new[]
        { "BotAgent.Core", "BotAgent.Storage", "BotAgent.Platforms", "BotAgent.Model", "BotAgent.Engine", "BotAgent.Mcp", "BotAgent.Panel", "BotAgent.Headless" };
    public static readonly IReadOnlyDictionary<string, string[]> AllowedProjectReferences = new Dictionary<string, string[]>
    {
        ["BotAgent.Core"] = new[]
        {
            "BotAgent.Plugin.Contracts", "BotAgent.Quota.Contracts", "BotAgent.Media.Contracts",
            "BotAgent.Profiles.Contracts", "BotAgent.Agent.Contracts", "BotAgent.Conversation.Contracts",
            "BotAgent.Platforms.Contracts",
        },
        ["BotAgent.Plugin.Contracts"] = Array.Empty<string>(),
        ["BotAgent.Quota.Contracts"] = new[] { "BotAgent.Plugin.Contracts" },
        ["BotAgent.Media.Contracts"] = new[] { "BotAgent.Plugin.Contracts" },
        ["BotAgent.Profiles.Contracts"] = new[] { "BotAgent.Plugin.Contracts" },
        ["BotAgent.Agent.Contracts"] = new[] { "BotAgent.Plugin.Contracts" },
        ["BotAgent.Conversation.Contracts"] = new[] { "BotAgent.Plugin.Contracts" },
        ["BotAgent.Platforms.Contracts"] = new[] { "BotAgent.Plugin.Contracts" },
        ["BotAgent.Storage"] = new[] { "BotAgent.Core" },
        ["BotAgent.Platforms"] = new[] { "BotAgent.Core" },
        ["BotAgent.Model"] = new[] { "BotAgent.Core" },
        ["BotAgent.Engine"] = new[] { "BotAgent.Core" },
        ["BotAgent.Mcp"] = new[] { "BotAgent.Core" },
        ["BotAgent.Panel"] = new[] { "BotAgent.Core" },
        ["BotAgent.Package.HealthReporting"] = new[] { "BotAgent.Core" },
        ["BotAgent.Package.ModelServices"] = new[] { "BotAgent.Core" },
        ["BotAgent.Package.Agent"] = new[] { "BotAgent.Core" },
        ["BotAgent.Package.McpTools"] = new[] { "BotAgent.Core" },
        ["BotAgent.Package.Conversation"] = new[] { "BotAgent.Core" },
        ["BotAgent.Package.PlatformQqPrivate"] = new[] { "BotAgent.Core" },
        ["BotAgent.Package.PlatformQqOfficial"] = new[] { "BotAgent.Core" },
        ["BotAgent.Package.PlatformFeishu"] = new[] { "BotAgent.Core" },
        ["BotAgent.Package.PlatformLocal"] = new[] { "BotAgent.Core" },
        ["BotAgent.PluginBundle"] = new[] { "BotAgent.Core" },
        ["BotAgent.TestKit"] = new[] { "BotAgent.Core" },
        ["BotAgent.Headless"] = new[] { "BotAgent.Core", "BotAgent.Storage", "BotAgent.Platforms", "BotAgent.Model", "BotAgent.Engine", "BotAgent.Mcp", "BotAgent.Panel" },
    };

    // ── 规模 ──
    // ⚠ 批次 2（配置快照）如实登记：引入 SettingsBox 后 BotAgentHost 长了 25 行、+1 个字段、+1 个方法、
    //    面板 +1 处调用。这是机制成本，**批次 4（用例层拆分）必须还回去**，不许当成新常态。
    // 2026-09-23 批次 6：OpenAiClient 从 2686 行降到 ~1450（prompt/transport/parse 三段搬出去），
    // 新的最大文件是 ReplyPipeline（2313 行）—— 它是回复主链，本轮没动，棘轮如实跟着实测走。
    /// <summary>
    /// 2026-09-23 R9 收口如实登记：ReplyPipeline 2313 → **2316**（+3 = 三条 `using`：
    /// `Domain.Ports` / `Domain.Stickers` / `Services.Ports` —— 依赖倒置那一刀把具体类型换成端口带来的）。
    /// 2026-09-24 落位收口：2316 → **2314**（ReplyPipeline 少了一行 `using BotAgent.Models;` ——
    /// 那批数据类型（ChatMessage / MessageRole / ConversationKind / MessageMarkers）下沉进
    /// `Domain/Conversation/`，而它本来就 import 了 `Domain.Conversation`，于是与 `Domain.Ports` 合并）。
    /// 这一格只许往下调；下次谁把它拆小，记得同步这里。
    /// </summary>
    /// <summary>
    /// 2026-09-24（通用 Agent 平台 · 批次 C 决策轨迹）：2314 → **2328**（+14）。
    /// 明细：五个埋点调用（Begin / Context / Model / Outbound / Complete）、轨迹字段与构造参数、两条 using。
    /// 这是**机制成本**，如实登记（同批次 2 的先例）——**批次 E（聊天侧有限步进循环）必须还回去**：
    /// 那一批本来就要重构回复主链，届时把这些行收进循环骨架里。
    /// </summary>
    /// <summary>
    /// 2026-09-24（批次 E 有限步进循环）：2328 → **2320** —— 上面登记的债**当场还了一部分**：
    /// 模型调用（20 行具名实参 + 轨迹埋点）搬进 `AgentTurnLoop.cs`，
    /// “当场做掉只读工具”搬进 `InlineTurnTools.cs`。
    /// 2026-11-24（Phase 5 收口后下调）：实测最大文件回落到 `src/BotAgent.Storage/ConfigurationStore.cs`（1591 行），
    /// 2026-12-03（Stage 6B-2 收紧）：`ConfigurationStore.cs`（851 行）与 `SettingsStore.cs`（750 行）均压降至 ≤ 1000 行，
    /// 依 ADR-0011 §2 不机械切分既有未改动的大文件，全 `src` 实测最大源文件回落至 `src/BotAgent.Model/OpenAiClient.cs`（1355 行），
    /// 棘轮随实测下调至 1355（只许往下调，不许往回抬）。
    /// </summary>
    public const int MaxFileLines = 1355;
    public const string BotAgentHostPath = "src/BotAgent.Headless/Services/BotAgentHost.cs";
    // 2026-09-23 批次 5 第 3 步达成 DoD：面板直连组件 + 删掉 façade 转发之后，
    // 807 → 242 行 / 43 → 10 字段 / 48 → 10 方法（同时把"启动自述"搬去 Services/Ops/BootReport.cs）。
    /// <summary>
    /// 2026-09-23 R9 收口如实登记：242 → **243**（+1 = `using BotAgent.Domain.Ports;`，
    /// 它现在吃的是 <c>IModelClient</c> 而不是具体的 `OpenAiClient`）。DoD：≤ 400 ✅
    /// </summary>
    public const int BotAgentHostLines = 172;                  // Stage 5A 收紧：241 → 172（只降不升）
    // ⚠ 2026-09-23 口径修正：字段类型里以前不许有括号，于是 `ConcurrentDictionary<string, (long A, DateTimeOffset B)>`
    //    这种**元组状态**在计数里凭空消失（本文件当时漏数 3 条）。修正后 HEAD 实测 96，本批（戳一戳用例）95。
    public const int BotAgentHostFields = 10;                  // 只数实例字段；DoD：≤ 10 ✅
    public const int BotAgentHostMethods = 9;                  // Stage 5A 收紧：10 → 9（只降不升）
    public const int LongestMethodLines = 26;                  // Stage 5A 收紧：30 → 26（RefreshSelfIdAsync）

    /// <summary>
    /// **全 src** 最长方法（DoD §8.3：≤ 200 行）。只钉 BotAgentHost 是不够的 —— 那些大方法
    /// 2026-11-24（Phase 5 收口后下调）：全 src 实测最长成员块已降至 193 行（`ReplyDelivery.cs:SendAsync`），
    /// 基线随实测下调 198 → 193（仍按只降不升原则锁死，超出即拦截）。
    /// 诊断用 <c>--longest</c> 看当前最长的若干个（拆的时候从上往下走）。
    /// </summary>
    public const int LongestMethodAnywhere = 193;

    // ── 易变细节 ──
    /// <summary>
    /// 读系统时间（<c>DateTime(Offset).Now/UtcNow</c>）**只允许出现在这一个文件里** ——
    /// 它是 <c>IClock</c> 的唯一实现（<c>Adapters/Time/SystemClock.cs</c>）。
    /// 别处一律走 <c>Clock.Now</c> / 注入的 <c>IClock</c>（见 architecture-optimization.md §6.3）。
    /// </summary>
    public const string ClockAllowedPath = "src/BotAgent.Headless/Adapters/Time/SystemClock.cs";

    /// <summary>
    /// 读系统时间总处数（只数 <see cref="ClockAllowedPath" /> 里的；其余任何文件出现一处就违规）。
    /// 2026-09-23 批次 4 收尾：131 → 3（SystemClock 的 Now / UtcNow / LocalDateTime 三个属性）。
    /// </summary>
    public const int ClockReads = 3;
    /// <summary>
    /// <c>new HttpClient</c> 只允许出现在出网端口的实现里（socket 的唯一构造点），
    /// 外加三个具名例外（都是"本地/运维"性质的出网，不在业务链路上）：
    ///   · <c>Host/Program.cs</c> —— 启动自检（进程起来前，装配点还没建）；
    ///   · <c>Adapters/Panel/PanelDeploy.cs</c> —— 部署产物下载（部署自己的事，同 R3 的例外）；
    ///   · <c>Services/OneBot/HttpTransport.cs</c> —— 协议端 HTTP 传输（发 QQ 消息，不是"抓网"）。
    /// </summary>
    public static readonly IReadOnlyList<string> HttpClientAllowedFiles = new[]
    {
        "src/BotAgent.Headless/Adapters/Net/HttpFetcher.cs",
        "src/BotAgent.Headless/Host/Program.cs",
        "src/BotAgent.Headless/Adapters/Panel/PanelDeploy.cs",
        "src/BotAgent.Platforms/OneBot/HttpTransport.cs", // 原 Headless/Services/OneBot/HttpTransport.cs 的同一协议实现
    };

    /// <summary>出网客户端构造处数（棘轮：只许往下调）。2026-10-18 Wave5 实测 3（Program 唯一构造点改为共享 helper）。</summary>
    public const int HttpClientNews = 3;
    /// <summary>
    /// 面板主文件里直接调 <c>_agent.</c> 的次数（棘轮口径只数 <c>WebUiServer.cs</c> 这一个文件）。
    /// 2026-09-23 批次 5 第 3 步：**归零** —— 面板不再经过 BotAgentHost 这层 façade 够组件，
    /// 要什么就注什么（配置 / 事件 / 会话 / 表情包 / 心情 / 语音 / 音乐 / 搜索 / agent 命令都直连）。
    /// 整个 <c>Adapters/Panel/</c> 目录也只剩一处：代发（<c>SendAsBotAsync</c>，它真要会话 + 协议端 + 记账 + 存档）。
    /// </summary>
    public const int PanelAgentCalls = 0;
    public const int ConcreteIoNews = 0;                   // 用例层 new 具体 IO 组件（DoD：0 —— 2026-09-23 装配全收进 CompositionRoot）
    public const int SettingsAssignments = 0;              // 就地改设置（批次 2 归零：只在副本上改，改完原子换引用）

    // ── R5：面板里不许出现的三件事（SQL / 直接文件 IO / 直读系统时间）──
    // 粒度（§13.3 要求先想清楚）：**面板的"编排"部分**必须干净 —— 那正是重构想修的地方
    // （面板曾经自己写 JSON、自己存文件、自己读时钟）。例外只有一条且与 R3 同一个理由：
    /// <summary>
    /// R5 的唯一例外：部署产物的状态文件 / 日志是**部署自己的事**（与 R3 的具名例外同一条，
    /// 见 §3.4 R3 与 §7 批次 3 的偏差说明）。它的读写不经过任何仓储，也没有别的持有者。
    /// </summary>
    public static readonly IReadOnlyList<string> PanelExemptFiles = new[]
    {
        "src/BotAgent.Headless/Adapters/Panel/PanelDeploy.cs",
    };

    /// <summary>R5：面板（除例外文件外）的 SQL 字面量处数 —— 恒为 0，别让它长出来。</summary>
    public const int PanelSqlLiterals = 0;

    /// <summary>R5：面板（除例外文件外）的直接文件 IO 处数 —— 恒为 0。</summary>
    public const int PanelFileIo = 0;

    /// <summary>R5：面板（除例外文件外）直读系统时间的处数 —— 恒为 0（走 Clock / 注入的 IClock）。</summary>
    public const int PanelClockReads = 0;

    /// <summary>
    /// 例外文件自己的文件 IO 处数（棘轮，只许往下调）：PanelDeploy 13 + 静态资源交付 1。
    /// Wave5 把发布状态的两次 <c>File.Exists</c> 合并成一次 <c>FileInfo</c>，腾出静态资源读取这一处。
    /// </summary>
    public const int PanelExemptFileIo = 13;

    /// <summary>唯一允许持有配置实例的类（发布点）；别处都只持有 SettingsBox。</summary>
    public const string SettingsOwnerPath = "src/BotAgent.Headless/Services/SettingsBox.cs";

    // ── 目标布局的常量 ──
    // Domain 单文件行数：**目标 300 已达成**。批次 1 只挪位置，五个搬进来的文件本身就超了（最大 467），
    // 当时按实测立了棘轮；这一批（2026-09-23）按职责把它们拆开 —— **只搬位置、一个字没改**：
    //   ApprovalStore 467 → 台账 204 / 决策 152 / 策略 90 / 词汇 61
    //   ToolGate 352      → 词汇 87 / 策略 84 / 闸门 148 / 预设 58
    //   TextRules 342     → 括号与文本 203 / 分句 154
    //   ModelOutputDeclaration 379 → 声明 132 / 回复与目标 117 / 媒体与联网 157
    //   ApprovalFlow 311  → 编号与文案 129 / 模型提议 111 / 人回话 76 / 命令词汇 32
    // 现在它是**硬规则**（跟 R1 一样直接 Check，不再是棘轮）：再来一个超 300 行的 Domain 文件就红。
    public const int DomainFileTargetLines = 300;
    public const int DomainTypeMaxFields = 10;
    public const int DomainTypeMaxMethods = 25;

    // ── R9：依赖方向（§3.2 图上的 `db → service`）──
    // §3.2 要求"仓储实现 service 想要的端口"，也就是 service 不认识 db 的实现类型。
    // 2026-09-23（本轮）**已达成**：用例层不再 `using BotAgent.Adapters.*`，
    // 全部改吃端口（Domain/Ports + Services/Ports，见 architecture-optimization.md §13.9）。
    // 现在它是**硬规则**（与 R1/R2/R3/R6 同类）：再来一个引用适配层的 Services 文件就红。

    // ── R2：SQL 只允许出现在这一层（批次 3 达成，别让它再散出去）──
    public const string SqlAllowedPrefix = "src/BotAgent.Headless/Adapters/Persistence/";

    /// <summary>
    /// SQL 字面量总数（默认只许往下调；新增版本化 schema 必须在 Adapters/Persistence 里并在这里如实登记）。
    /// 批次 3：89 → 95（+5 = 新的 own_messages 台账三条语句；+1 = 库里新建 own_messages 表）。
    /// v5/v6 Provider 注册表：98 → 106（Provider DDL、迁移和元数据/状态读写）。
    /// Jargon 圈子黑话/俚语表（MaiBot 启发）：106 → 114（Jargons DDL 与 CRUD 读写）。
    /// Episodes 记忆切片表（MaiBot A-Memorix 启发）：114 → 120（Episodes DDL 与时序检索）。
    /// MemberProfile 双层覆盖与证据链（MaiBot 启发）：120 → 127（Override 与 Evidence 读写 + 迁移补列）。
    /// PromptTemplate 版本快照与出厂回滚（MaiBot 启发）：127 → 137（Prompt DDL 与版本切换激活）。
    /// v11 配置字段号上限迁移（#133）：137 → 138（configuration_field_modes 宽表重建 + 表存在性内省）。
    /// v12 任务台账（#116）：138 → 141（agent_tasks 建表语句 + 迁移分支；DAO 三条语句在 Adapters/Persistence）。
    /// v13 轨迹归档缓存用量（#135）：141 → 145（trace_archive DDL 从 CreateSchema 抽成独立方法 + 三条 ALTER 补列）。
    /// 功能插件迁出：TokenQuota 包外迁后全 src 实测 SQL 字面量从 141 降至 140。
    /// Stage 4 Batch 4C 收紧：全 src 实测 SQL 字面量已降至 139，同步下调基线（只降不升）。
    /// Phase A / ADR-0012（v16）：agent_sessions / agent_rollout_entries / agent_input_queue / agent_model_attempts
    /// 增量表迁移（host.agent.15-16.up.sql = 1）与三份精确登记仓储（合计 37），全 src 实测 SQL 字面量合计 177。
    /// Phase B / ADR-0013（v17）：agent_tool_suspensions / agent_env_snapshots 增量表迁移（host.agent.16-17.up.sql = 1）
    /// 与两份精确登记仓储（AgentToolSuspensionStore=8、AgentEnvSnapshotStore=3），全 src 实测 SQL 字面量合计 189。
    /// Phase C / ADR-0014（v18）：agent_subagents 增量表迁移（host.agent.17-18.up.sql = 1）
    /// 与 AgentSubagentStore=8，全 src 实测 SQL 字面量合计 198。
    /// Phase D / ADR-0015（v19）：agent_wake_endpoints / agent_wake_batches 增量表迁移（host.agent.18-19.up.sql = 1）
    /// 与 AgentWakeStore=13，全 src 实测 SQL 字面量合计 212。
    /// ADR-0017 Phase 1（v20）：凭据引用原地迁为 env:BOTAGENT_API_KEY（host.naming.19-20.up.sql = 1），
    /// 全 src 实测 SQL 字面量合计 213。
    /// </summary>
    public const int SqlLiteralTotal = 213;

    // ── R3：直接文件 IO 只允许出现在 Adapters/** 与下列具名例外 ──
    public const string FileIoAllowedPrefix = "src/BotAgent.Headless/Adapters/";

    /// <summary>
    /// 具名例外必须说明为什么该职责直接持有文件 IO。
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> FileIoAllowedFiles = new Dictionary<string, string>
    {
        ["tools/BotAgent.PluginBundle/Program.cs"] = "发行打包工具：只读取明确的构建输入并写出 ZIP/索引，不进入宿主运行时依赖",
        ["src/BotAgent.Headless/Services/FileLog.cs"] = "日志本体：它就是「写文件」这件事，没有别的持有者",
        ["src/BotAgent.Headless/Adapters/Panel/PanelDeploy.cs"] = "部署产物的状态文件（部署自己的事，见 §3.4 R3）",
    };

    /// <summary>
    /// 直接文件 IO 总处数（棘轮：只许往下调；新加的请落在 Adapters/**）。
    /// 批次 3：61 → 62（+1 = TtsConfFile 的写入；其余是搬迁，总数几乎没动）。
    /// N1 命名兼容：62 → 59（LegacyJsonImporter 的重复前置检查收敛；数据库路径解析落在持久化适配器）。
    /// Wave5：工作树起点 59；PanelDeploy 合并一次 File.Exists（-1）+ PanelAssets 静态资源读取（+1）净 -1 → 58。
    /// W5-G1：事件序号高水位持久化（读、临时写、move）净 +3 → 61；只存一个整数，不存事件内容。
    /// HEAD 的 62 是未含 Wave1–4 迁移的基线，不能与工作树 61 当成同一 diff。
    /// S6：删除旧面板静态资源（wwwroot + PanelAssets 的 File.ReadAllBytes）→ 61 降为 60。
    /// Phase B / ADR-0013：ServerAgentRunner 文件 IO 迁入 LocalContainerExecutionTarget 后移除例外并收紧至 55。
    /// ADR-0017 Phase 2：AppDatabase.ResolveDatabasePath 移除旧库回退及其两处 File.Exists 后收紧至 53。
    /// ADR-0017 复审：运行目录在拒启守卫之后才创建，移除写入/删除探测，收紧至 51。
    /// </summary>
    public const int FileIoTotal = 51;

    // 逐文件迁移角色映射，不是新工程目录白名单。旧副本仍扫描、仍计入全局总数。
    // 持久层项原位于 Headless/Adapters/Persistence；已退役配额实现不再占用迁移例外。
    public static readonly IReadOnlyDictionary<string, string> MigratedPersistencePaths = new Dictionary<string, string>
    {
        ["src/BotAgent.Storage/AgentImageStore.cs"] = "src/BotAgent.Headless/Adapters/Persistence/AgentImageStore.cs",
        ["src/BotAgent.Storage/AgentSessionStore.cs"] = "src/BotAgent.Headless/Adapters/Persistence/AgentSessionStore.cs",
        ["src/BotAgent.Storage/AppDatabase.cs"] = "src/BotAgent.Headless/Adapters/Persistence/AppDatabase.cs",
        ["src/BotAgent.Storage/AuditLogStore.cs"] = "src/BotAgent.Headless/Adapters/Persistence/AuditLogStore.cs",
        ["src/BotAgent.Storage/AudioCache.cs"] = "src/BotAgent.Headless/Adapters/Persistence/AudioCache.cs",
        ["src/BotAgent.Storage/ConversationStore.cs"] = "src/BotAgent.Headless/Adapters/Persistence/ConversationStore.cs",
        ["src/BotAgent.Storage/EpisodeStore.cs"] = "src/BotAgent.Headless/Adapters/Persistence/EpisodeStore.cs",
        ["src/BotAgent.Storage/HostMetrics.cs"] = "src/BotAgent.Headless/Adapters/Persistence/HostMetrics.cs",
        ["src/BotAgent.Storage/JargonStore.cs"] = "src/BotAgent.Headless/Adapters/Persistence/JargonStore.cs",
        ["src/BotAgent.Storage/LegacyJsonImporter.cs"] = "src/BotAgent.Headless/Adapters/Persistence/LegacyJsonImporter.cs",
        ["src/BotAgent.Storage/MemberProfileStore.cs"] = "src/BotAgent.Headless/Adapters/Persistence/MemberProfileStore.cs",
        ["src/BotAgent.Storage/MemberRoleStore.cs"] = "src/BotAgent.Headless/Adapters/Persistence/MemberRoleStore.cs",
        ["src/BotAgent.Storage/MoodStore.cs"] = "src/BotAgent.Headless/Adapters/Persistence/MoodStore.cs",
        ["src/BotAgent.Storage/MusicStore.cs"] = "src/BotAgent.Headless/Adapters/Persistence/MusicStore.cs",
        ["src/BotAgent.Storage/OwnMessageStore.cs"] = "src/BotAgent.Headless/Adapters/Persistence/OwnMessageStore.cs",
        ["src/BotAgent.Storage/PanelPasswordStore.cs"] = "src/BotAgent.Headless/Adapters/Persistence/PanelPasswordStore.cs",
        ["src/BotAgent.Storage/PromptTemplateStore.cs"] = "src/BotAgent.Headless/Adapters/Persistence/PromptTemplateStore.cs",
        ["src/BotAgent.Storage/SecretFiles.cs"] = "src/BotAgent.Headless/Adapters/Persistence/SecretFiles.cs",
        ["src/BotAgent.Storage/SecretsStore.cs"] = "src/BotAgent.Headless/Adapters/Persistence/SecretsStore.cs",
        ["src/BotAgent.Storage/StickerStore.cs"] = "src/BotAgent.Headless/Adapters/Persistence/StickerStore.cs",
        ["src/BotAgent.Storage/TtsConfFile.cs"] = "src/BotAgent.Headless/Adapters/Persistence/TtsConfFile.cs",
        ["src/BotAgent.Storage/TextSnapshotFile.cs"] = "src/BotAgent.Headless/Adapters/Persistence/TextSnapshotFile.cs",
        ["src/BotAgent.Platforms/Common/OfficialIdMap.cs"] = "src/BotAgent.Headless/Adapters/Persistence/OfficialIdMap.cs",
    };

    // New configuration persistence ownership, not fictitious equivalent legacy migrations.
    public static readonly IReadOnlyDictionary<string, string> ConfigurationSqlPaths = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["src/BotAgent.Storage/ConfigurationStore.cs"] = "C3 configuration transaction, CAS, governance and recovery ledger",
        ["src/BotAgent.Storage/ConfigurationStorageBridge.cs"] = "Private same-connection configuration field provenance projection",
    };

    // Split from the quota ledger and AppDatabase; exact metering ownership, no directory exemption.
    public static readonly IReadOnlyDictionary<string, string> TokenUsageSqlPaths = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["src/BotAgent.Storage/TokenUsageStore.cs"] = "Independent UTC token metering, available without quota state",
    };

    // Phase A (v16), Phase B (v17), Phase C (v18) & Phase D (v19): persistent SQLite repositories in Storage.
    public static readonly IReadOnlyDictionary<string, string> AgentSessionSqlPaths = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["src/BotAgent.Storage/AgentSessionRepository.cs"] = "v16 persistent agent_sessions repository",
        ["src/BotAgent.Storage/AgentRolloutRepository.cs"] = "v16 persistent agent_rollout_entries, compaction, fork and search",
        ["src/BotAgent.Storage/AgentInputQueueRepository.cs"] = "v16 persistent agent_input_queue and agent_model_attempts",
        ["src/BotAgent.Storage/AgentToolSuspensionStore.cs"] = "v17 persistent agent_tool_suspensions repository",
        ["src/BotAgent.Storage/AgentEnvSnapshotStore.cs"] = "v17 persistent agent_env_snapshots repository",
        ["src/BotAgent.Storage/AgentSubagentStore.cs"] = "v18 persistent agent_subagents repository",
        ["src/BotAgent.Storage/AgentWakeStore.cs"] = "v19 persistent agent_wake_endpoints and agent_wake_batches repository",
    };

    // Exact SQL inputs, scanned once at their source owner even when retained by Storage.
    public static readonly IReadOnlyDictionary<string, string> SchemaSqlOwners = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["src/BotAgent.Storage/Schema/host.token-usage.14-15.up.sql"] = "src/BotAgent.Storage/BotAgent.Storage.csproj",
        ["src/BotAgent.Storage/Schema/host.token-usage.14-15.down.sql"] = "src/BotAgent.Storage/BotAgent.Storage.csproj",
        ["src/BotAgent.Storage/Schema/preset.token-quota.14-15.up.sql"] = "src/BotAgent.Storage/BotAgent.Storage.csproj",
        ["src/BotAgent.Storage/Schema/preset.token-quota.14-15.down.sql"] = "src/BotAgent.Storage/BotAgent.Storage.csproj",
        ["src/BotAgent.Storage/Schema/host.agent.15-16.up.sql"] = "src/BotAgent.Storage/BotAgent.Storage.csproj",
        ["src/BotAgent.Storage/Schema/host.agent.16-17.up.sql"] = "src/BotAgent.Storage/BotAgent.Storage.csproj",
        ["src/BotAgent.Storage/Schema/host.agent.17-18.up.sql"] = "src/BotAgent.Storage/BotAgent.Storage.csproj",
        ["src/BotAgent.Storage/Schema/host.agent.18-19.up.sql"] = "src/BotAgent.Storage/BotAgent.Storage.csproj",
        ["src/BotAgent.Storage/Schema/host.naming.19-20.up.sql"] = "src/BotAgent.Storage/BotAgent.Storage.csproj",
    };

    public const string AgentProject = "packages/agent/backend/BotAgent.Package.Agent.csproj";
    public const string PluginContractsProject = "contracts/plugin/BotAgent.Plugin.Contracts.csproj";
    public const string QuotaContractsProject = "contracts/quota/BotAgent.Quota.Contracts.csproj";
    public const string MediaContractsProject = "contracts/media/BotAgent.Media.Contracts.csproj";
    public const string BundleProject = "tools/BotAgent.PluginBundle/BotAgent.PluginBundle.csproj";
    public const string ConversationProject = "packages/conversation/backend/BotAgent.Package.Conversation.csproj";

    public static readonly IReadOnlyDictionary<string, string> RegisteredContractProjects = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [PluginContractsProject] = "BotAgent.Plugin.Contracts",
        [QuotaContractsProject] = "BotAgent.Quota.Contracts",
        [MediaContractsProject] = "BotAgent.Media.Contracts",
        ["contracts/profiles/BotAgent.Profiles.Contracts.csproj"] = "BotAgent.Profiles.Contracts",
        ["contracts/agent/BotAgent.Agent.Contracts.csproj"] = "BotAgent.Agent.Contracts",
        ["contracts/conversation/BotAgent.Conversation.Contracts.csproj"] = "BotAgent.Conversation.Contracts",
        ["contracts/platforms/BotAgent.Platforms.Contracts.csproj"] = "BotAgent.Platforms.Contracts",
    };

    public static readonly IReadOnlyDictionary<string, string?> RegisteredPackageContracts = new Dictionary<string, string?>(StringComparer.Ordinal)
    {
        ["packages/health-reporting/backend/BotAgent.Package.HealthReporting.csproj"] = null,
        ["packages/model-services/backend/BotAgent.Package.ModelServices.csproj"] = null,
        [AgentProject] = "BotAgent.Agent.Contracts",
        ["packages/mcp-tools/backend/BotAgent.Package.McpTools.csproj"] = "BotAgent.Agent.Contracts",
        [ConversationProject] = "BotAgent.Conversation.Contracts",
        ["packages/platform-qq-private/backend/BotAgent.Package.PlatformQqPrivate.csproj"] = "BotAgent.Platforms.Contracts",
        ["packages/platform-qq-official/backend/BotAgent.Package.PlatformQqOfficial.csproj"] = "BotAgent.Platforms.Contracts",
        ["packages/platform-feishu/backend/BotAgent.Package.PlatformFeishu.csproj"] = "BotAgent.Platforms.Contracts",
        ["packages/platform-local/backend/BotAgent.Package.PlatformLocal.csproj"] = "BotAgent.Platforms.Contracts",
    };
    public static readonly IReadOnlyDictionary<string, string> CompatibilitySourceLinks = new Dictionary<string, string>
    {
        [BundleProject] = "src/BotAgent.Headless/Adapters/Plugins/PluginPackageFiles.cs",
    };

    public static bool AllowsSql(string path) => path.StartsWith(SqlAllowedPrefix, StringComparison.OrdinalIgnoreCase)
        || ConfigurationSqlPaths.ContainsKey(path)
        || TokenUsageSqlPaths.ContainsKey(path)
        || AgentSessionSqlPaths.ContainsKey(path)
        || SchemaSqlOwners.ContainsKey(path)
        || (MigratedPersistencePaths.TryGetValue(path, out var old) && old.StartsWith(SqlAllowedPrefix, StringComparison.OrdinalIgnoreCase));

    public static bool AllowsFileIo(string path) => path.StartsWith(FileIoAllowedPrefix, StringComparison.OrdinalIgnoreCase)
        || FileIoAllowedFiles.ContainsKey(path)
        || (MigratedPersistencePaths.TryGetValue(path, out var old)
            && (old.StartsWith(FileIoAllowedPrefix, StringComparison.OrdinalIgnoreCase) || FileIoAllowedFiles.ContainsKey(old)));
}
