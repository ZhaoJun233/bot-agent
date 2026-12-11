extern alias StorageModule;

using BotAgent.Domain.Configuration;
using System.Collections.Immutable;
using StorageSecrets = StorageModule::BotAgent.Adapters.Persistence.SecretsStore;
using ConfigurationModule = StorageModule::BotAgent.Storage;
using ConfigurationBridge = StorageModule::BotAgent.Storage.ConfigurationStorageBridge;
using BotAgent.Adapters.Persistence;
using BotAgent.Adapters.Panel;
using BotAgent.Adapters.Panel.Zba;
using BotAgent.Adapters.Model;
using BotAgent.Adapters.Platforms;
using BotAgent.Adapters.Platforms.Feishu;
using BotAgent.Domain.Qq;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Model;
using BotAgent.Services.Platforms;
using BotAgent.Services.Resilience;
using BotAgent.Services;
using BotAgent.Services.Agent;
using BotAgent.Services.NapCat;
using BotAgent.Services.Official;
using BotAgent.Services.OneBot;
using BotAgent.Services.Ops;
using BotAgent.Services.Qq;
using BotAgent.Services.Stickers;
using BotAgent.Services.Voice;
using BotAgent.Services.Links;
using BotAgent.Services.Local;
using BotAgent.Services.Music;
using BotAgent.Services.Net;
using BotAgent.Services.Reply;
using BotAgent.Services.Conversations;
using BotAgent.Services.Poke;
using BotAgent.Services.Permissions;
using BotAgent.Services.Participation;
using BotAgent.Services.Panel;
using BotAgent.Services.Settings;
using BotAgent.Services.Plugins;
using BotAgent.Services.Evaluation;
using BotAgent.Services.Mcp;
namespace BotAgent.Host;

/// <summary>
/// 整个进程的**唯一装配点**：谁依赖谁、谁先谁后，只有这一处说了算。
///
/// 为什么要把这段从 <c>Program.Main</c> 里搬出来：
///   • 顺序是**语义**（"先建库再读配置""先起官方再起私域"），散在启动脚本里没人守得住；
///   • 以前还有第二个装配点 —— <c>BotAgentHost</c> 构造函数自己 <c>new</c> 了十几种具体实现，
///     想知道"谁真正拥有音乐服务"得读两个文件；
///   • 测试要替身时没有插口：现在只改这里就能换实现（见 architecture-optimization.md §6.1）。
/// Program 只剩：参数、启停、优雅退出。
/// </summary>
internal sealed record AppGraph(
    AppSettings Settings,
    SettingsBox SettingsBox,
    IChatChannelSource Source,
    OpenAiClient Brain,
    BotAgentHost Agent,
    BootReport BootReport,
    LoginQrService LoginQr,
    HealthReportService HealthReports,
    DatabaseBackupService Backups,
    WebUiServer Web,
    PluginRuntime PluginRuntime,
    BackgroundEvaluatorQueue Background,
    PlatformDriverOperations DriverOperations,
    ManagedCapabilityBinding Management,
    McpRuntime? Mcp,
    ZbaRuntime? Zba,
    BotAgent.Engine.Runtime.AgentTaskRuntime? TaskRuntime = null,
    McpToolUseCase? McpUseCase = null,
    BotAgent.Engine.Scheduler.ScheduledJobRunner? ScheduledJobs = null) : IAsyncDisposable
{
    internal PluginManager Plugins => PluginRuntime.Registry;
    internal bool OwnsPluginRuntime { get; init; } = true;
    internal IReadOnlyList<IDisposable> OwnedTransports { get; init; } = Array.Empty<IDisposable>();
    internal ConversationRegistry? Registry { get; init; }
    internal TurnTraceStore? Traces { get; init; }
    internal StorageModule.BotAgent.Adapters.Persistence.AgentSessionRepository? SessionRepository { get; init; }
    internal BotAgent.Engine.Agent.AgentSessionCoordinator? SessionCoordinator { get; init; }
    internal BotAgent.Domain.Ports.IAgentLiveStreamHub? LiveStreamHub { get; init; }
    internal BotAgent.Headless.Adapters.Execution.ExecutionNodeHub? ExecutionNodeHub { get; init; }
    private readonly object _disposeGate = new();
    private Task? _disposeTask;
    public ValueTask DisposeAsync()
    {
        lock (_disposeGate) return new(_disposeTask ??= DisposeCoreAsync());
    }
    private Task DisposeCoreAsync()
        => HostedShutdownCoordinator.StopAllAsync(BuildShutdownComponents(), "host_shutdown_incomplete");

    private IEnumerable<IHostedComponent> BuildShutdownComponents()
    {
        yield return DelegateHostedComponent.Async("web-surface", HostedShutdownOrder.WebSurface, ct => Web.StopAsync(ct));
        yield return DelegateHostedComponent.Async("management-stop", HostedShutdownOrder.InboundIngress, _ => Management.StopAsync());
        yield return DelegateHostedComponent.Async("platform-drivers-drain", HostedShutdownOrder.InboundIngress, ct => DriverOperations.StopAllAsync(ct));
        yield return new DelegateHostedComponent("management-dispose", HostedShutdownOrder.InboundIngress, _ => Management.DisposeAsync());
        yield return DelegateHostedComponent.Async("background-evaluator", HostedShutdownOrder.BackgroundWorkers, _ => Background.StopAsync());
        if (ScheduledJobs is not null)
            yield return new DelegateHostedComponent("scheduled-jobs", HostedShutdownOrder.BackgroundWorkers, _ => ScheduledJobs.DisposeAsync());
        if (ExecutionNodeHub is not null)
            yield return new DelegateHostedComponent("execution-node-hub", HostedShutdownOrder.BackgroundWorkers, _ => ExecutionNodeHub.DisposeAsync());
        if (Zba is not null)
            yield return new DelegateHostedComponent("zba-runtime", HostedShutdownOrder.BackgroundWorkers, _ => Zba.DisposeAsync());
        if (TaskRuntime is not null)
            yield return new DelegateHostedComponent("agent-task-runtime", HostedShutdownOrder.BackgroundWorkers, _ => TaskRuntime.DisposeAsync());
        yield return DelegateHostedComponent.Sync("health-reports", HostedShutdownOrder.BackgroundWorkers, () => HealthReports.Dispose());
        yield return DelegateHostedComponent.Sync("database-backups", HostedShutdownOrder.BackgroundWorkers, () => Backups.Dispose());
        yield return DelegateHostedComponent.Sync("bot-agent-host", HostedShutdownOrder.AgentAndPlugins, () => Agent.Dispose());
        yield return OwnsPluginRuntime
            ? new DelegateHostedComponent("plugin-runtime-dispose", HostedShutdownOrder.AgentAndPlugins, _ => PluginRuntime.DisposeAsync())
            : DelegateHostedComponent.Async("plugin-runtime-quiesce", HostedShutdownOrder.AgentAndPlugins, _ => PluginRuntime.QuiesceAsync());
        if (Source is IDisposable disposableSource)
            yield return DelegateHostedComponent.Sync("platform-source", HostedShutdownOrder.AgentAndPlugins, () => disposableSource.Dispose());
        if (Mcp is not null)
            yield return new DelegateHostedComponent("mcp-runtime", HostedShutdownOrder.AgentAndPlugins, _ => Mcp.DisposeAsync());
        for (var i = 0; i < OwnedTransports.Count; i++)
        {
            var transport = OwnedTransports[i];
            yield return DelegateHostedComponent.Sync($"owned-transport-{i}", HostedShutdownOrder.AgentAndPlugins, () => transport.Dispose());
        }
        if (Registry is not null)
            yield return DelegateHostedComponent.Async("conversation-registry-flush", HostedShutdownOrder.PersistenceFlush, ct => Registry.FlushAsync(ct));
        if (Traces is not null)
            yield return DelegateHostedComponent.Async("turn-trace-flush", HostedShutdownOrder.PersistenceFlush, ct => Traces.FlushAsync(ct));
        yield return DelegateHostedComponent.Sync("sqlite-wal-truncate", HostedShutdownOrder.DatabaseShutdown, () => AppDatabase.CheckpointWal(truncate: true));
        yield return DelegateHostedComponent.Sync("sqlite-clear-pools", HostedShutdownOrder.DatabaseShutdown, () => Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools());
        yield return DelegateHostedComponent.Async("file-log-flush", HostedShutdownOrder.DatabaseShutdown, ct => FileLog.FlushAsync(ct));
    }
}


internal static partial class CompositionRoot
{
    /// <summary>
    /// 阶段一：数据层 → 配置 → 日志。
    /// ⚠ 顺序很重要：<see cref="BotConfig.Load" /> 会从 settings 表读配置，之前必须先把库准备好。
    /// </summary>
    public static AppSettings BootstrapSettings()
    {
        BotAgent.Adapters.Time.ClockBindings.InitializePlatforms();
        BotAgent.Adapters.Time.ClockBindings.InitializeEngine();
        BotAgent.Adapters.Time.ClockBindings.InitializeModel();
        BotAgent.Adapters.Time.ClockBindings.InitializeStorage();
        AppDatabase.Initialize();
        // 启动计数（#121 水位）：容器重启了几次看得出来；写在 meta 表里，重启后接着上次的数往上加。
        RecordStartup();
        LegacyJsonImporter.ImportIfNeeded();

        var settings = BotConfig.Load();
        FileLog.Verbose = settings.VerboseLog;
        FileLog.WriteToFile = EnvironmentSelector.FirstNonEmpty("BOTAGENT_LOG_FILE") != "0";

        // 面板日志页的首屏历史：从日志文件尾部回填一段（刷新页面 / 重启进程之后也不是空的）。
        // 回填要放在往文件里写第一行之前，否则会把"本次启动"的那几行再攒一遍（虽只是重复，没必要）。
        FileLog.PreloadRecent();
        return settings;
    }

    /// <summary>
    /// 阶段二：按依赖顺序把服务接起来。
    /// 顺序：协议端（必要时两条 → 聚合器）→ 模型客户端 → 仓储 → host 用例 → 面板。
    /// </summary>
    /// <summary>
    /// 装配前置：固定时钟绑定并声明平台目录。必须落在任何组件读时间/平台之前，
    /// 所以集中成 Build 的最前面一行，避免以后有人在中间插入组件时把顺序打乱。
    /// </summary>
    private static void InitializeAssemblyPrerequisites(AppSettings settings)
    {
            BotAgent.Adapters.Time.ClockBindings.InitializePlatforms();
            BotAgent.Adapters.Time.ClockBindings.InitializeEngine();
            BotAgent.Adapters.Time.ClockBindings.InitializeModel();
            BotAgent.Adapters.Time.ClockBindings.InitializeStorage();
            DeclarePlatformCatalog(settings);
    }

    public static AppGraph Build(AppSettings settings, BotAgent.Domain.Management.IManagedAuthorization? managedAuthorization = null)
    {
        InitializeAssemblyPrerequisites(settings);
        // 装配顺序就是契约：每个 AssembleXxx 只往同一个容器里写自己那一段，
        // 顺序被调换或漏掉一段都会由 Assembly.Complete() 在返回图之前立刻发现。
        var assembly = new Assembly(settings);
        AssembleCore(assembly);
        AssembleChannels(assembly);
        AssembleModel(assembly);
        AssembleStores(assembly);
        AssembleTools(assembly);
        AssembleReply(assembly);
        AssembleSurface(assembly, managedAuthorization);
        return assembly.Complete();
    }

    /// <summary>
    /// 上行通道层：私域协议端 →（配齐了 appid/secret 且开关打开时）官方通道 → 聚合器。
    /// 两条路交给**同一个** Agent，隔离靠会话 key 的通道前缀（见 Channels.Key）。顺序与日志措辞逐字搬来。
    /// </summary>
    internal static void DeclarePlatformCatalog(AppSettings settings)
    {
        settings.DeclaredPlatformDrivers = ImmutableArray.Create(
            new DriverKey(PlatformId.QqPrivate, AccountScope.Legacy, string.Empty),
            new DriverKey(PlatformId.QqOfficial, AccountScope.Legacy, string.Empty),
            new DriverKey(PlatformId.Local, AccountScope.Legacy, string.Empty),
            new DriverKey(PlatformId.Feishu, AccountScope.Default, "feishu-main"));
        settings.DeclaredPlatformActions = QqActionCatalog.All.Select(spec => new ActionId(spec.Name)).ToImmutableArray();
    }

    /// <summary>
    /// 装配容器：**只由 <see cref="Build"/> 内部使用**，进程里不会有第二个实例。
    ///
    /// 规则只有三条（见 docs/decisions/0001-composition-root-assembly-split.md）：
    /// ① 每个成员只有一个阶段写入（写入点 grep 得到）；
    /// ② 阶段只读自己声明的上游成员 —— 顺序写在 <see cref="Build"/> 的八行里；
    /// ③ <see cref="Complete"/> 按依赖顺序判空，漏写立刻抛 <c>assembly_incomplete:&lt;阶段&gt;.&lt;成员&gt;</c>，
    ///    而不是让某个下游组件在几百毫秒之后才炸。
    ///
    /// 这里存的是**已经造好的实例**，不是延迟工厂：构造期的副作用（订阅 Changed、载入心情、注册平台目录）
    /// 仍然发生在 <see cref="Build"/> 返回之前，与拆分前完全一致。
    /// </summary>
    internal sealed class Assembly(AppSettings settings)
    {
        public AppSettings Settings { get; set; } = settings;
        public ZbaControlPlane? ControlPlane { get; set; }
        public List<IDisposable> OwnedTransports { get; } = [];

        // ① AssembleCore：配置发布点与全进程共用的无状态服务
        public SettingsBox Box { get; set; } = null!;
        public StorageSecrets Secrets { get; set; } = null!;
        public SettingsStore SettingsStore { get; set; } = null!;
        public ModelProviderStore ProviderStore { get; set; } = null!;
        public SettingsHotReload.ConfigurationRequestAuthorization Authorization { get; set; } = null!;
        public ModelProviderRegistry ModelRegistry { get; set; } = null!;
        public PanelNotifier Ui { get; set; } = null!;
        public IQuotaOperations Quotas { get; set; } = null!;
        public ITokenUsageRecorder Usage { get; set; } = null!;
        public PluginRuntime PluginRuntime { get; set; } = null!;
        public Func<Microsoft.Data.Sqlite.SqliteConnection, ConfigurationReadKind, RegisteredConfigurationView> ReadRegistered { get; set; } = null!;
        public SettingsStore.ConfigurationParticipant Participant { get; set; } = null!;
        public ConfigurationModule.ConfigurationStore Configuration { get; set; } = null!;
        public ProtocolRiskBackoff RiskBackoff { get; set; } = null!;
        public FeishuWebhookDedupStore InboundDedup { get; set; } = null!;

        // ② AssembleChannels：统一平台驱动绑定与策略（零具体网关字段）
        public IChatChannelSource Source { get; set; } = null!;
        public IPlatformEventBus EventBus { get; set; } = null!;
        public IPlatformDriverConfigSource PlatformConfigSource { get; set; } = null!;
        public IPlatformRuntimeFactory PlatformFactory { get; set; } = null!;
        public IReadOnlyList<IPlatformDriverBinding> PlatformBindings { get; set; } = Array.Empty<IPlatformDriverBinding>();
        public IPlatformRegistry PlatformRegistry { get; set; } = null!;
        public PlatformDriverOperations DriverOperations { get; set; } = null!;
        public PlatformPolicyResolver PlatformPolicies { get; set; } = null!;

        // ③ AssembleModel：模型客户端与媒体件
        public ToolCircuitBreaker TtsBreaker { get; set; } = null!;
        public ToolCircuitBreaker SttBreaker { get; set; } = null!;
        public ToolCircuitBreaker SearchBreaker { get; set; } = null!;
        public OpenAiClient Brain { get; set; } = null!;
        public IAgentModelClient AgentModel { get; set; } = null!;
        public ConversationStore Store { get; set; } = null!;
        public MemberProfileStore Profiles { get; set; } = null!;
        public IUnifiedMemory UnifiedMemory { get; set; } = null!;
        public bool MemoryAdminConfigured { get; set; }
        public BotAgent.Services.Memory.UnifiedMemoryCommandService MemoryCommands { get; set; } = null!;
        public StickerService Stickers { get; set; } = null!;
        public VoiceUseCase Voice { get; set; } = null!;
        public MusicUseCase Music { get; set; } = null!;
        public ILinkPreviewer Links { get; set; } = null!;
        public ResearchUseCase Research { get; set; } = null!;
        public ResearchPluginServices PluginServices { get; set; } = null!;

        // ④ AssembleStores：用例层共享状态与各域用例
        public BotIdentity Identity { get; set; } = null!;
        public BotLifetime Lifetime { get; set; } = null!;
        public WhitelistGate Whitelist { get; set; } = null!;
        public ConversationRegistry Registry { get; set; } = null!;
        public OwnMessageLedger OwnLedger { get; set; } = null!;
        public MoodStore Mood { get; set; } = null!;
        public ThrottledLog Throttled { get; set; } = null!;
        public TurnTraceStore Traces { get; set; } = null!;
        public AuditLogStore Audit { get; set; } = null!;
        public StorageModule.BotAgent.Storage.McpServerStore McpStore { get; set; } = null!;
        public McpManagedWiring? McpManaged { get; set; }
        public McpWiring Mcp { get; set; } = null!;
        public PlainSender Plain { get; set; } = null!;
        public VibeTracker Vibes { get; set; } = null!;
        public MemberRoleUseCase Roles { get; set; } = null!;
        public ParticipationUseCase Participation { get; set; } = null!;
        public PokeUseCase Poke { get; set; } = null!;
        public SessionPolicyLedger SessionPolicies { get; set; } = null!;
        public StorageModule.BotAgent.Storage.AccessRoleStore AccessRoleStore { get; set; } = null!;
        public AccessRoleResolver AccessRoles { get; set; } = null!;
        public ApprovalUseCase Approvals { get; set; } = null!;

        // ⑤ AssembleTools：插件门禁、agent 命令、后台评估队列
        public PluginManager Plugins { get; set; } = null!;
        public PluginGate PluginGate { get; set; } = null!;
        public Services.Documents.DocumentHostPortsAdapter DocumentPorts { get; set; } = null!;
        public Services.Knowledge.KnowledgeHostPortsAdapter KnowledgePorts { get; set; } = null!;
        public Services.Knowledge.KnowledgeCommandService KnowledgeCommands { get; set; } = null!;
        public StorageModule.BotAgent.Storage.IdentityLinkStore IdentityLinkStore { get; set; } = null!;
        public BotAgent.Engine.Identity.IdentityLinkService IdentityLinks { get; set; } = null!;
        public Services.Identity.IdentityCommandService IdentityCommands { get; set; } = null!;
        public StorageModule.BotAgent.Storage.ScheduledJobStore ScheduledJobStore { get; set; } = null!;
        public Services.Scheduler.SchedulerHostPortsAdapter SchedulerPorts { get; set; } = null!;
        public Services.Scheduler.SchedulerCommandService SchedulerCommands { get; set; } = null!;
        public StorageModule.BotAgent.Storage.PersonalTodoStore PersonalTodoStore { get; set; } = null!;
        public Services.Todo.PersonalTodoHostPortsAdapter TodoPorts { get; set; } = null!;
        public Services.Todo.PersonalTodoCommandService TodoCommands { get; set; } = null!;
        public StorageModule.BotAgent.Storage.WorkspaceConversationStore WorkspaceStore { get; set; } = null!;
        public BotAgent.Engine.Scheduler.ScheduledJobRunner? ScheduledJobs { get; set; }
        public Action? NotifyWorkspaceAppended { get; set; }
        public Services.Memory.ScopedCommunityMemoryService CommunityMemory { get; set; } = null!;
        public Services.Profiles.AttestedProfileProvenanceRegistry ProfileProvenance { get; set; } = null!;
        public StorageModule.BotAgent.Adapters.Persistence.AgentSessionRepository? SessionRepository { get; set; }
        public StorageModule.BotAgent.Adapters.Persistence.AgentSubagentStore? SubagentStore { get; set; }
        public StorageModule.BotAgent.Adapters.Persistence.AgentWakeStore? WakeStore { get; set; }
        public BotAgent.Engine.Agent.WakeEventDispatcher? WakeDispatcher { get; set; }
        public BotAgent.Headless.Adapters.Execution.LocalContainerExecutionTarget? ExecutionTarget { get; set; }
        public BotAgent.Headless.Adapters.Execution.ExecutionTargetRegistry? ExecutionTargets { get; set; }
        public BotAgent.Engine.Agent.ProcessHandleAffinityMap? ProcessHandleAffinity { get; set; }
        public BotAgent.Headless.Adapters.Execution.ExecutionNodeHub? ExecutionNodeHub { get; set; }
        public BotAgent.Engine.Agent.ToolApprovalCoordinator? ToolApprovals { get; set; }
        public BotAgent.Engine.Agent.AgentExecutionLoop? ExecutionLoop { get; set; }
        public Action<BotAgent.Domain.Agent.ToolSuspensionState>? OnToolApprovalWaiting { get; set; }
        public Action<string, string, string?, string?>? OnAgentSessionEvent { get; set; }
        public BotAgent.Engine.Agent.AgentSessionCoordinator? SessionCoordinator { get; set; }
        public BotAgent.Domain.Ports.IAgentLiveStreamHub? LiveStreamHub { get; set; }
        public BotAgent.Engine.Agent.ISubagentOrchestrator? SubagentOrchestrator { get; set; }
        public AgentSessionStore Sessions { get; set; } = null!;
        public ServerAgentRunner ServerAgent { get; set; } = null!;
        public AgentCommandService AgentCmds { get; set; } = null!;
        public BotAgent.Engine.Runtime.AgentTaskRuntime? TaskRuntime { get; set; }
        public Func<BotAgent.Domain.Agent.AgentTaskRequest, BotAgent.Domain.Agent.AgentTaskRequest>? TaskPrepare { get; set; }
        public BackgroundEvaluatorQueue Background { get; set; } = null!;

        // ⑥ AssembleReply：回复主链、调度、热更新扇出、宿主
        public ReplyPipeline Reply { get; set; } = null!;
        public BotScheduler Scheduler { get; set; } = null!;
        public SettingsHotReload HotReload { get; set; } = null!;
        public BotAgentHost Agent { get; set; } = null!;
        public BootReport BootReport { get; set; } = null!;

        // ⑦ AssembleSurface：面板与 ZBA（最后暴露出去的那一层）
        public LoginQrService LoginQr { get; set; } = null!;
        public DatabaseBackupService Backups { get; set; } = null!;
        public HostMetrics HostFacts { get; set; } = null!;
        public HealthReportService HealthReports { get; set; } = null!;
        public Func<IReadOnlyList<Domain.Ops.CircuitStatusSnapshot>> CircuitStatus { get; set; } = null!;
        public WebUiServer Web { get; set; } = null!;
        public ManagedCapabilityBinding Management { get; set; } = null!;
        public ZbaRuntime? Zba { get; set; }

        public AppGraph Complete()
        {
            Require(Settings, "Core.Settings");
            Require(Box, "Core.SettingsBox");
            Require(Secrets, "Core.Secrets");
            Require(SettingsStore, "Core.SettingsStore");
            Require(ProviderStore, "Core.ProviderStore");
            Require(Authorization, "Core.Authorization");
            Require(ModelRegistry, "Core.ModelRegistry");
            Require(Ui, "Core.Ui");
            Require(Quotas, "Core.Quotas");
            Require(Usage, "Core.Usage");
            Require(PluginRuntime, "Core.PluginRuntime");
            Require(ReadRegistered, "Core.ReadRegistered");
            Require(Participant, "Core.Participant");
            Require(Configuration, "Core.Configuration");
            Require(RiskBackoff, "Core.RiskBackoff");
            Require(InboundDedup, "Core.InboundDedup");
            Require(Source, "Channels.Source");
            Require(EventBus, "Channels.EventBus");
            Require(PlatformRegistry, "Channels.PlatformRegistry");
            Require(DriverOperations, "Channels.DriverOperations");
            Require(PlatformPolicies, "Channels.PlatformPolicies");
            Require(TtsBreaker, "Model.TtsBreaker");
            Require(SttBreaker, "Model.SttBreaker");
            Require(SearchBreaker, "Model.SearchBreaker");
            Require(Brain, "Model.Brain");
            Require(Store, "Model.Store");
            Require(Profiles, "Model.Profiles");
            Require(Stickers, "Model.Stickers");
            Require(Voice, "Model.Voice");
            Require(Music, "Model.Music");
            Require(Links, "Model.Links");
            Require(Research, "Model.Research");
            Require(Identity, "Stores.Identity");
            Require(Lifetime, "Stores.Lifetime");
            Require(Whitelist, "Stores.Whitelist");
            Require(Registry, "Stores.Registry");
            Require(OwnLedger, "Stores.OwnLedger");
            Require(Mood, "Stores.Mood");
            Require(Throttled, "Stores.Throttled");
            Require(Traces, "Stores.Traces");
            Require(Audit, "Stores.Audit");
            Require(Mcp, "Stores.Mcp");
            Require(Plain, "Stores.Plain");
            Require(Vibes, "Stores.Vibes");
            Require(Roles, "Stores.Roles");
            Require(Participation, "Stores.Participation");
            Require(Poke, "Stores.Poke");
            Require(SessionPolicies, "Stores.SessionPolicies");
            Require(AccessRoles, "Stores.AccessRoles");
            Require(Approvals, "Stores.Approvals");
            Require(Plugins, "Tools.Plugins");
            Require(PluginGate, "Tools.PluginGate");
            Require(Sessions, "Tools.Sessions");
            Require(ServerAgent, "Tools.ServerAgent");
            Require(AgentCmds, "Tools.AgentCmds");
            Require(Background, "Tools.Background");
            Require(Reply, "Reply.Reply");
            Require(Scheduler, "Reply.Scheduler");
            Require(HotReload, "Reply.HotReload");
            Require(Agent, "Reply.Agent");
            Require(BootReport, "Reply.BootReport");
            Require(LoginQr, "Surface.LoginQr");
            Require(Backups, "Surface.Backups");
            Require(HostFacts, "Surface.HostFacts");
            Require(HealthReports, "Surface.HealthReports");
            Require(CircuitStatus, "Surface.CircuitStatus");
            Require(Web, "Surface.Web");
            Require(Management, "Surface.Management");
            return new AppGraph(Settings, Box, Source, Brain, Agent, BootReport, LoginQr,
                HealthReports, Backups, Web, PluginRuntime, Background, DriverOperations, Management, Mcp.Runtime, Zba, TaskRuntime, Mcp.UseCase, ScheduledJobs)
            {
                OwnedTransports = OwnedTransports.ToArray(),
                Registry = Registry,
                Traces = Traces,
                SessionRepository = SessionRepository,
                SessionCoordinator = SessionCoordinator,
                LiveStreamHub = LiveStreamHub,
                ExecutionNodeHub = ExecutionNodeHub
            };
        }

        private static void Require(object? value, string member)
        {
            if (value is null) throw new InvalidOperationException("assembly_incomplete:" + member);
        }
    }
}
