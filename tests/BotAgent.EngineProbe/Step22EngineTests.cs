using System.Reflection;
using System.Text.Json.Nodes;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Memory;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Permissions;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Plugins;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Profiles;
using BotAgent.Domain.Qq;
using BotAgent.Domain.Reply;
using BotAgent.Domain.Stickers;
using BotAgent.Domain.Tools;
using BotAgent.Engine.Runtime;
using BotAgent.Services;
using BotAgent.Services.Agent;
using BotAgent.Services.Conversations;
using BotAgent.Services.Evaluation;
using BotAgent.Services.Memory;
using BotAgent.Services.Music;
using BotAgent.Services.Net;
using BotAgent.Services.OneBot;
using BotAgent.Services.Ops;
using BotAgent.Services.Panel;
using BotAgent.Services.Participation;
using BotAgent.Services.Permissions;
using BotAgent.Services.Platforms;
using BotAgent.Services.Plugins;
using BotAgent.Services.Poke;
using BotAgent.Services.Qq;
using BotAgent.Services.Reply;
using BotAgent.Services.Stickers;
using BotAgent.Services.Tools;
using BotAgent.Services.Voice;

namespace BotAgent.EngineProbe;

internal static class Step22EngineTests
{
    private static void Ensure(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static async Task RunAsync()
    {
        ChatCapabilitiesAndCustomFeatureTests();
        ModelOutputDeclarationPokeBackTests();
        ApprovalPreFreezeValidationTests();
        await ReplyPipelineAntiFakeConfirmAndSuitabilityTestsAsync();
        await SameScopeMusicAndPluginDetailAndDedupTestsAsync();
    }

    private static void ChatCapabilitiesAndCustomFeatureTests()
    {
        var kbSaveSpec = new ToolSpec("kb.save", ToolCategory.ConversationRead, "Save knowledge", false, "plugin:knowledge", "title, content", ToolDefaultPolicy.FollowSwitch, FeatureKey: ToolFeature.Knowledge, Origin: ToolOrigin.Plugin);
        var docReadSpec = new ToolSpec("doc.read", ToolCategory.ConversationRead, "Read document", true, "plugin:documents", "url", ToolDefaultPolicy.FollowSwitch, FeatureKey: ToolFeature.Documents, Origin: ToolOrigin.Plugin);
        var weatherSpec = new ToolSpec("community.weather", ToolCategory.WebRead, "Weather", true, "plugin:weather", "city", ToolDefaultPolicy.FollowSwitch, FeatureKey: "weather_custom", Origin: ToolOrigin.Plugin);
        var badBuiltinSpec = new ToolSpec("bad.builtin", ToolCategory.WebRead, "Bad", true, "builtin:bad", "x", ToolDefaultPolicy.FollowSwitch, FeatureKey: "unknown_feature");
        var emptyFeaturePluginSpec = new ToolSpec("community.empty", ToolCategory.WebRead, "Empty", true, "plugin:empty", "x", ToolDefaultPolicy.FollowSwitch, FeatureKey: "", Origin: ToolOrigin.Plugin);

        var catalog = new ChatToolCatalog(
        [
            new StaticToolBinding(kbSaveSpec),
            new StaticToolBinding(docReadSpec),
            new StaticToolBinding(weatherSpec),
            new StaticToolBinding(badBuiltinSpec),
            new StaticToolBinding(emptyFeaturePluginSpec),
        ]);

        var approvedCaps = ChatCapabilitySet.FromSwitches(
            enableWebSearch: true, enableMusic: false, enableVoice: false, enableStickers: false, enablePoke: false,
            scenario: null, approvalsEnabled: true, questionsEnabled: false, catalog: catalog,
            enableDocuments: true, enableKnowledge: true);
        Ensure(approvedCaps.Policy.ApprovalRequiredTools!.Contains("kb.save")
            && approvedCaps.Policy.ApprovableTools!.Contains("kb.save"),
            "kb.save must enter ApprovalRequiredTools and ApprovableTools when EnableApprovals=true and Knowledge=true");

        var unapprovedCaps = ChatCapabilitySet.FromSwitches(
            enableWebSearch: true, enableMusic: false, enableVoice: false, enableStickers: false, enablePoke: false,
            scenario: null, approvalsEnabled: false, questionsEnabled: false, catalog: catalog,
            enableDocuments: true, enableKnowledge: true);
        Ensure(unapprovedCaps.Policy.ApprovalRequiredTools is null
            && unapprovedCaps.Policy.ApprovableTools is null,
            "kb.save must remain Fail-Closed when EnableApprovals=false");

        var researchCaps = ChatCapabilitySet.FromSwitches(
            enableWebSearch: true, enableMusic: true, enableVoice: false, enableStickers: false, enablePoke: false,
            scenario: "research", approvalsEnabled: false, questionsEnabled: false, catalog: catalog,
            enableDocuments: true, enableKnowledge: true);
        Ensure(researchCaps.Policy.AllowedTools.Contains("doc.read"),
            "ScenarioPresets.Research must retain read-only plugin tools such as doc.read");

        var switchState = new ToolSwitchState(true, false, false, false, false, false, false);
        Ensure(ToolSwitches.Enabled(weatherSpec, switchState),
            "Plugin tool with custom non-empty non-reserved FeatureKey should be enabled");
        Ensure(!ToolSwitches.Enabled(badBuiltinSpec, switchState),
            "Builtin tool with unknown FeatureKey must fail closed");
        Ensure(!ToolSwitches.Enabled(emptyFeaturePluginSpec, switchState),
            "Empty FeatureKey on FollowSwitch must fail closed");

        var visibility = new ToolVisibility();
        var snap = new AppSettings { EnableWebSearch = true };
        Ensure(visibility.Allows(snap, null, "community.weather", catalog),
            "ToolVisibility should allow enabled community plugin custom FeatureKey when switches and platform allow");

        using (MemoryUseScope.Begin())
        {
            MemoryUseScope.Register(MemorySensitivityTier.LegacyProfile, _ => true);
            Ensure(!visibility.Allows(snap, null, "community.weather", catalog),
                "MemoryUseScope Fail-Closed taint boundary must still block custom plugin tool");
        }
    }

    private static void ModelOutputDeclarationPokeBackTests()
    {
        var parsePokeBack = ModelOutputParser.Parse("""{"action":"reply","reply":"hi","pokeBack":true}""", questionsEnabled: false);
        Ensure(parsePokeBack.Result.PokeTargetId == 0,
            $"pokeBack=true must preserve PokeTargetId=0 (got {parsePokeBack.Result.PokeTargetId})");

        foreach (var target in new[] { "sender", "ME" })
        {
            var parsed = ModelOutputParser.Parse($$"""{"action":"reply","reply":"hi","poke":"{{target}}"}""", questionsEnabled: false);
            Ensure(parsed.Result.PokeTargetId == 0,
                $"poke='{target}' must preserve PokeTargetId=0 (got {parsed.Result.PokeTargetId})");
        }
    }

    private static void ApprovalPreFreezeValidationTests()
    {
        var previousClock = EngineClock.Current;
        EngineClock.Initialize(new Step22FixedClock());
        try
        {
            var kbSpec = new ToolSpec("kb.save", ToolCategory.ConversationRead, "Save KB", false, "plugin:knowledge", "title, content", ToolDefaultPolicy.FollowSwitch, FeatureKey: ToolFeature.Knowledge, Origin: ToolOrigin.Plugin);
            var mcpSpec = new ToolSpec("mcp.demo.create", ToolCategory.SendMessage, "MCP create", false, "mcp:demo", "count", ToolDefaultPolicy.FollowSwitch, FeatureKey: ToolFeature.Approval, Origin: ToolOrigin.Mcp);
            var catalog = new ChatToolCatalog([new StaticToolBinding(kbSpec), new StaticToolBinding(mcpSpec)]);

            var settings = new AppSettings { EnableApprovals = true, EnableWebSearch = true };
            var box = new Step22Box(settings);
            var source = new Step22Source();
            var traces = new TurnTraceStore();
            var approvals = new ApprovalUseCase(
                box,
                new ApprovalHooks(_ => { }, (_, _) => "ok", (_, t) => source.SendTextAsync(true, 10001, t), (_, _) => Task.CompletedTask),
                new SessionPolicyLedger(),
                traces,
                catalog: () => catalog,
                mcpSchemaLookup: _ => """{"type":"object","properties":{"count":{"type":"integer"}},"required":["count"],"additionalProperties":false}""");
            var caps = approvals.Capabilities;
            var conv = new BotConversation { SourceKey = "group:10001", Name = "群A" };

            var invalidPluginArgs = new Dictionary<string, JsonNode?> { ["title"] = JsonValue.Create("") };
            var okBadPlugin = approvals.OpenApprovalForRealToolAsync(conv, "kb.save", invalidPluginArgs, 1, caps).GetAwaiter().GetResult();
            Ensure(!okBadPlugin && source.SentTexts.Count == 0,
                "Empty required argument must reject OpenApprovalForRealToolAsync before creating/announcing approval ticket");

            var badMcpArgs = new Dictionary<string, JsonNode?> { ["count"] = JsonValue.Create("not-an-int") };
            var okBadMcp = approvals.OpenApprovalForRealToolAsync(conv, "mcp.demo.create", badMcpArgs, 1, caps).GetAwaiter().GetResult();
            Ensure(!okBadMcp && source.SentTexts.Count == 0,
                "Malformed MCP integer argument must reject OpenApprovalForRealToolAsync before creating/announcing approval ticket");

            var goodMcpArgs = new Dictionary<string, JsonNode?> { ["count"] = JsonValue.Create("42") };
            var okGoodMcp = approvals.OpenApprovalForRealToolAsync(conv, "mcp.demo.create", goodMcpArgs, 1, caps).GetAwaiter().GetResult();
            Ensure(okGoodMcp && source.SentTexts.Count == 1,
                "Valid coercible MCP argument must succeed OpenApprovalForRealToolAsync and announce ticket");
        }
        finally
        {
            EngineClock.Initialize(previousClock);
        }
    }

    private static async Task ReplyPipelineAntiFakeConfirmAndSuitabilityTestsAsync()
    {
        var previousClock = EngineClock.Current;
        EngineClock.Initialize(new Step22FixedClock());
        try
        {
            var explicitCallResult = new CompletionResult(null, null, null,
                Call: new InlineToolCall("kb.save", new Dictionary<string, string>()));
            var suppressed = ReplyPipeline.ShouldSuppressLowSuitability(null, 0, explicitCallResult);
            Ensure(!suppressed, "Explicit Call intent must not be suppressed by low suitability threshold");

            var kbSpec = new ToolSpec("kb.save", ToolCategory.ConversationRead, "Save KB", false, "plugin:knowledge", "title, content", ToolDefaultPolicy.FollowSwitch, FeatureKey: ToolFeature.Knowledge, Origin: ToolOrigin.Plugin);
            var kbSearchSpec = new ToolSpec("kb.search", ToolCategory.ConversationRead, "Search KB", true, "plugin:knowledge", "query", ToolDefaultPolicy.FollowSwitch, FeatureKey: ToolFeature.Knowledge, Origin: ToolOrigin.Plugin);
            var catalog = new ChatToolCatalog([new StaticToolBinding(kbSpec), new StaticToolBinding(kbSearchSpec)]);
            var traces = new TurnTraceStore();
            var settings = new AppSettings { EnableApprovals = false, WhitelistGroups = "10001" };
            var box = new Step22Box(settings);
            var source = new Step22Source();
            var policies = new FixedPlatformPolicies();
            var registry = new ConversationRegistry(new EmptyConversations(), box, source, _ => true, _ => { });
            var ledger = new OwnMessageLedger(NoopProxy.Create<IOwnMessageRepository>(), _ => { });
            var plain = new PlainSender(box, source, registry, new Step22Panel(), ledger, _ => { }, traces, platformPolicies: policies);
            var approvals = new ApprovalUseCase(
                box,
                new ApprovalHooks(_ => { }, (_, _) => "kb.save", (_, t) => source.SendTextAsync(true, 10001, t), (_, _) => Task.CompletedTask),
                new SessionPolicyLedger(),
                traces,
                catalog: () => catalog);
            var model = new Step22Model
            {
                Next = new CompletionResult(null, "我已经帮你记住啦", null,
                    Action: ReplyAction.Tool,
                    Call: new InlineToolCall("kb.save", new Dictionary<string, string> { ["title"] = "t1", ["content"] = "c1" }))
            };
            var pm = new PluginManager(_ => { });
            pm.Register(new SyntheticKbPlugin());
            await pm.StartAllAsync(CancellationToken.None);

            var poke = new PokeUseCase(box, new PokeHooks(() => 10001, (_, _) => true, registry.GetOrCreate, (_, _) => { }, (_, _) => { }, _ => { }, _ => { }));
            var stickers = new StickerService(NoopProxy.Create<IStickerRepository>(), model, source, box, _ => { });
            var roles = new MemberRoleUseCase(source, NoopProxy.Create<IMemberRoleRepository>(), _ => { });

            var pipeline = new ReplyPipeline(
                box, source, model, new EmptyProfiles(), registry, new Step22Panel(), new WhitelistGate(box, policies), approvals,
                new ParticipationUseCase(box, _ => { }), poke, new VibeTracker(), roles,
                ledger, NoopProxy.Create<IAgentCommandService>(), plain, stickers, NoopProxy.Create<IVoiceUseCase>(),
                NoopProxy.Create<IMusicUseCase>(), new NoopResearch(), null, NoopProxy.Create<IMoodRepository>(),
                new ReplyHooks(_ => { }, () => 10001, () => false), traces, platformPolicies: policies, plugins: new PluginGate(pm));

            var conv = registry.GetOrCreate(new InboundChatMessage(1, true, 20001, 10001, "群友A", "@10001 记住", EngineClock.Now, true))!;
            conv.HistoryLoaded = true;
            conv.Append(new ChatMessage
            {
                QqMessageId = 1,
                Role = MessageRole.Peer,
                SenderId = 20001,
                SenderName = "群友A",
                Text = "记住",
                MentionedBot = true,
                DirectToBot = true,
                Timestamp = EngineClock.Now,
            });
            var genMethod = typeof(ReplyPipeline).GetMethod("GenerateReplyAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            traces.Begin(conv.SourceKey);
            try { await (Task)genMethod.Invoke(pipeline, [conv, 1L, false, CancellationToken.None, null])!; }
            finally { traces.Complete(conv.SourceKey, "done"); }
            Ensure(source.SentTexts.Count == 0,
                $"Fake confirmation reply must NEVER be sent when EnableApprovals=false (sent={source.SentTexts.Count})");
            Ensure(traces.Recent().Any(t => t.Nodes.Any(n => n.ReasonCode == "approval_disabled")),
                "Blocked write-tool fake confirmation must record Gate:denied approval_disabled trace");

            box.Current = new AppSettings { EnableApprovals = true, WhitelistGroups = "10001" };
            traces.Begin(conv.SourceKey);
            try { await (Task)genMethod.Invoke(pipeline, [conv, 1L, false, CancellationToken.None, null])!; }
            finally { traces.Complete(conv.SourceKey, "done"); }
            Ensure(!source.SentTexts.Any(t => t.Contains("我已经帮你记住啦", StringComparison.Ordinal))
                && source.SentTexts.Any(t => t.Contains("同意", StringComparison.Ordinal)),
                "When EnableApprovals=true, unauthorized fake confirmation reply must be suppressed and replaced by approval announcement");
            await pm.StopAllAsync(CancellationToken.None);
        }
        finally
        {
            EngineClock.Initialize(previousClock);
        }
    }

    private static async Task SameScopeMusicAndPluginDetailAndDedupTestsAsync()
    {
        var previousClock = EngineClock.Current;
        EngineClock.Initialize(new Step22FixedClock());
        try
        {
            var genAsmMethod = typeof(ReplyPipeline).GetMethod("ApplyMemoryTaintCaps", BindingFlags.Static | BindingFlags.NonPublic)!;
            var spec = new ToolSpec("web.search", ToolCategory.WebRead, "Search", true, "plugin:web", "query", ToolDefaultPolicy.FollowSwitch);
            var catalog = new ChatToolCatalog([new StaticToolBinding(spec)]);
            var baseCaps = ChatCapabilitySet.FromSwitches(true, true, false, false, false, scenario: null, catalog: catalog);
            var musicSettings = new AppSettings { EnableMusic = true, MaxAgentSteps = 1 };
            var policy = EnabledPolicy();
            var effective = ConversationProfileResolver.Resolve(musicSettings, policy, "group:10001");
            var dummyTurn = new TurnInputs(
                EngineClock.LocalDateTime, musicSettings, baseCaps, policy, Array.Empty<ChatMessage>(),
                [], 0, [], 0, null, null, "中性", false, null, null, null, null, null);

            using (MemoryUseScope.Begin())
            {
                MemoryUseScope.Register(MemorySensitivityTier.SameScopeProfile, _ => true);
                var resultTuple = ((ChatCapabilitySet Caps, TurnInputs Turn))genAsmMethod.Invoke(null, [baseCaps, dummyTurn, effective, true])!;
                Ensure(resultTuple.Caps.Policy.AllowedTools.Contains("music.listen"),
                    "SameScopeProfile must preserve music.listen capability when conversation permits music");
            }

            var pm = new PluginManager(_ => { });
            pm.Register(new EchoToolPlugin());
            await pm.StartAllAsync(CancellationToken.None);
            var binding = pm.GetToolCatalog().FindBinding("plugin.test.write")!;
            var outcome = await binding.ExecuteAsync("group:10001", new ToolCall("plugin.test.write", new JsonObject()), CancellationToken.None);
            Ensure(!outcome.Ok && outcome.ModelText == "" && !string.IsNullOrWhiteSpace(outcome.AuditDetail),
                "PluginManager.Tools must keep ModelText empty and preserve sanitized verdict.Detail in AuditDetail on argument rejection");

            var dedupKeys = new List<string>();
            var queue = new BackgroundEvaluatorQueue(new BackgroundEvaluatorOptions());
            var box = new Step22Box(new AppSettings { EnableWebSearch = true });
            var traces = new TurnTraceStore();
            var policies = new FixedPlatformPolicies();
            var approvals = new ApprovalUseCase(
                box,
                new ApprovalHooks(_ => { }, (_, _) => "k", (_, _) => Task.CompletedTask, (_, _) => Task.CompletedTask),
                new SessionPolicyLedger(),
                traces,
                catalog: () => pm.GetToolCatalog());
            var toolsAvail = new ReplyToolAvailability(new PluginGate(pm), policies, () => false, () => true, () => pm.GetToolCatalog());
            var actionsType = typeof(ReplyPipeline).Assembly.GetType("BotAgent.Services.Reply.ReplyTurnActions", throwOnError: true)!;
            var actions = Activator.CreateInstance(
                actionsType,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                null,
                [
                    box,
                    new ReplyHooks(_ => { }, () => 10001, () => false),
                    toolsAvail,
                    new NoopResearch(),
                    null!,
                    null!,
                    new VibeTracker(),
                    approvals,
                    new ParticipationUseCase(box, _ => { }),
                    policies,
                    null!,
                    null!,
                    (Func<string, bool>)(_ => true),
                    (Func<string, string, Func<CancellationToken, Task>, bool>)((_, dedupKey, _) => { dedupKeys.Add(dedupKey); return true; }),
                    (Action<BotConversation, AppSettings>)((_, _) => { }),
                    Activator.CreateInstance(typeof(ReplyPipeline).Assembly.GetType("BotAgent.Services.Reply.PluginToolNotes", throwOnError: true)!, true)!,
                ],
                null)!;
            var pluginCaps = ChatCapabilitySet.FromSwitches(true, false, false, false, false, scenario: null, catalog: pm.GetToolCatalog());
            var conv = new BotConversation { SourceKey = "group:10001", Name = "群A" };
            var queueCallMethod = actionsType.GetMethod("TryQueuePluginCallAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)queueCallMethod.Invoke(actions, [conv, new InlineToolCall("plugin.test.write", new Dictionary<string, string> { ["title"] = "alpha" }), box.Current, pluginCaps, effective])!;
            await (Task)queueCallMethod.Invoke(actions, [conv, new InlineToolCall("plugin.test.write", new Dictionary<string, string> { ["title"] = "beta" }), box.Current, pluginCaps, effective])!;
            Ensure(dedupKeys.Count == 2 && dedupKeys[0] != dedupKeys[1],
                "ReplyTurnActions background plugin dedup key must differentiate distinct argument digests");
            await queue.StopAsync();
            await pm.StopAllAsync(CancellationToken.None);
        }
        finally
        {
            EngineClock.Initialize(previousClock);
        }
    }

    private static EffectivePlatformPolicy EnabledPolicy() => new(
        new PlatformContext("qq", "legacy", "default"),
        Registered: true, Connected: true, Enabled: true, ChatEnabled: true,
        new PlatformCapabilities(true, true, true, true, true, true, true, true, true, true, true),
        new HashSet<string>(StringComparer.Ordinal),
        new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase),
        Array.Empty<string>());

    private sealed class Step22Box(AppSettings initial) : ISettingsBox
    {
        public AppSettings Current { get; set; } = initial;
    }

    private class NoopProxy : DispatchProxy
    {
        public static T Create<T>() where T : class => Create<T, NoopProxy>();
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is not null && args is not null)
            {
                var parameters = targetMethod.GetParameters();
                for (var i = 0; i < parameters.Length && i < args.Length; i++)
                {
                    if (parameters[i].IsOut && parameters[i].ParameterType.GetElementType() is { } elem)
                        args[i] = CreateDefault(elem);
                }
            }
            return targetMethod?.ReturnType is { } rt ? CreateDefault(rt) : null;
        }

        private static object? CreateDefault(Type type)
        {
            if (type == typeof(void)) return null;
            if (type == typeof(Task)) return Task.CompletedTask;
            if (type == typeof(string)) return string.Empty;
            if (type == typeof(bool)) return false;
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var inner = type.GetGenericArguments()[0];
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner).Invoke(null, [CreateDefault(inner)]);
            }
            return type.IsValueType ? Activator.CreateInstance(type) : null;
        }
    }

    private sealed class Step22FixedClock : IClock
    {
        public DateTimeOffset Now { get; set; } = new(2030, 1, 1, 12, 0, 0, TimeSpan.FromHours(8));
        public DateTimeOffset UtcNow => Now.ToUniversalTime();
        public DateTime LocalDateTime => Now.LocalDateTime;
        public long TickCount => 1000;
        public Task Delay(TimeSpan delay, CancellationToken ct = default) => Task.CompletedTask;
        public Task Delay(int millisecondsDelay, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StaticToolBinding(ToolSpec spec) : IToolBinding
    {
        public string ProviderId => "synthetic.provider";
        public string Generation => "gen-1";
        public ToolDefinition Definition { get; } = new(spec, [new ArgField("title", true, MaxLength: 64), new ArgField("content", true, MaxLength: 200)]);
        public bool IsReady => true;
        public Task<ToolOutcome> ExecuteAsync(string sourceKey, ToolCall call, CancellationToken ct = default)
            => Task.FromResult(ToolOutcome.Success(string.Empty));
        public T GetContribution<T>() where T : class, IPluginContribution
            => throw new NotSupportedException();
    }

    private sealed class SyntheticKbPlugin : IBotPlugin
    {
        public string Id => "preset.feature.knowledge";
        public string Name => Id;
        public string Version => "1.1.1";
        public string Description => "kb";
        public PluginCategory Category => PluginCategory.Feature;
        public Task InitializeAsync(CancellationToken ct) => Task.CompletedTask;
        public Task ShutdownAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class EchoToolPlugin : IBotPlugin, IToolContribution
    {
        public string Id => "plugin.test";
        public string Name => Id;
        public string Version => "1.0.0";
        public string Description => "echo";
        public PluginCategory Category => PluginCategory.Feature;
        public Task InitializeAsync(CancellationToken ct) => Task.CompletedTask;
        public Task ShutdownAsync(CancellationToken ct) => Task.CompletedTask;
        public ToolDefinition[] DescribeTools() =>
        [
            new(
                new ToolSpec("plugin.test.write", ToolCategory.ConversationRead, "Write", true, Id, "title", ToolDefaultPolicy.AllOnWhenEmpty, FeatureKey: "custom_echo"),
                [new ArgField("title", true, MaxLength: 32)])
        ];
        public Task<ToolOutcome> ExecuteAsync(string sourceKey, ToolCall call, CancellationToken ct)
            => Task.FromResult(ToolOutcome.Success("ok"));
    }

    private sealed class FixedPlatformPolicies : IPlatformPolicyResolver
    {
        public EffectivePlatformPolicy Resolve(PlatformContext context) => EnabledPolicy();
        public EffectivePlatformPolicy ResolveForChannel(string? channel) => EnabledPolicy();
        public bool IsChatEnabled(string? channel) => true;
    }

    private sealed class Step22Source : IChatChannelSource
    {
        public readonly List<string> SentTexts = [];
        public event Action<InboundChatMessage>? MessageReceived { add { } remove { } }
        public event Action<ChannelPokeEvent>? Poked { add { } remove { } }
        public event Action<ChannelRecallEvent>? MessageRecalled { add { } remove { } }
        public event Action<bool>? ConnectionChanged { add { } remove { } }
        public bool IsConnected => true;
        public Task<SendResult> SendTextAsync(bool isGroup, long targetId, string text, CancellationToken ct = default, long? replyToMessageId = null, bool directAddress = false)
        { SentTexts.Add(text); return Task.FromResult(new SendResult(true, SentTexts.Count)); }
        public Task<bool> SendImageAsync(bool isGroup, long targetId, byte[] imageBytes, CancellationToken ct = default, long? replyToMessageId = null) => Task.FromResult(false);
        public Task<(string? Text, long SenderId)> GetMessageInfoAsync(long messageId, CancellationToken ct = default) => Task.FromResult<(string?, long)>((null, 0));
        public Task<string?> GetGroupNameAsync(long groupId, CancellationToken ct = default) => Task.FromResult<string?>(null);
    }

    private sealed class Step22Model : IModelClient
    {
        public CompletionResult Next = new(null, null, null);
        public string? BotIdentity { get; set; }
        public string? BotPersona { get; set; }
        public int SuitabilityThreshold { get; set; }
        public int MaxContextMessages { get; set; }
        public TimeSpan ChatTimeout => TimeSpan.FromSeconds(1);
        public Task<CompletionResult> CompleteAsync(IReadOnlyList<ChatMessage> context, string? profilesText = null, CancellationToken ct = default, IReadOnlyList<StickerChoice>? stickers = null, bool pokeContext = false, string? moodText = null, string? musicText = null, string? linkText = null, bool enableListen = false, bool enableVoice = false, string? recallText = null, bool enableWebSearch = false, string? searchText = null, string? groupRolesText = null, string? vibeHint = null, bool proactive = false, bool enableAsk = false, bool enableToolRequest = false, string? toolList = null, SamplingProfile? sampling = null, string? promptCacheScope = null, bool isPrivateConversation = false, BotAgent.Domain.Model.ConversationPromptOverrides? promptOverrides = null) => Task.FromResult(Next);
        public Task<string?> CompleteChatAsync(string model, string systemPrompt, IReadOnlyList<(string Role, string Text)> messages, int maxTokens, double temperature, CancellationToken ct = default, string? baseUrlOverride = null, string? apiKeyOverride = null) => Task.FromResult<string?>(null);
        public Task<(byte[] Data, string Mime, string Ext)?> DownloadImageAsync(string url, CancellationToken ct = default, long? messageId = null) => Task.FromResult<(byte[], string, string)?>(null);
        public Task<(List<string> Delete, string? Reason)> CurateStickersAsync(string table, int maxDelete, CancellationToken ct = default) => Task.FromResult((new List<string>(), (string?)null));
        public Task<(string? Desc, List<string>? Tags, bool? IsSticker)> DescribeStickerAsync(byte[] image, string mime, CancellationToken ct = default) => Task.FromResult(((string?)null, (List<string>?)null, (bool?)null));
        public Task<string?> SummarizeSessionTitleAsync(string digest, string? title, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> SummarizePersonaAsync(string name, string? summary, IReadOnlyList<string> messages, int maxChars, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> DescribeAudioAsync(byte[] audio, string format, string title, string? artist, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class EmptyConversations : IConversationRepository
    {
        public List<ConversationRecord> LoadAsync() => [];
        public void RequestSave(IEnumerable<ConversationRecord> records) { }
        public void DeleteConversation(string key) { }
        public void AppendArchive(string key, IReadOnlyList<ChatMessage> evicted) { }
        public List<ArchivedMessage> ReadArchive(string key, int limit) => [];
        public long ArchiveCount(string key) => 0;
        public void DeleteMessages(string key) { }
    }

    private sealed class EmptyProfiles : IProfileRepository
    {
        public List<SummaryCandidate> FindSummarizable(int minNewMessages, int maxCandidates) => [];
        public void ApplySummary(string uid, string scope, string text, long throughSeq, int foldedCount) { }
        public void Append(string uid, string name, string text, DateTimeOffset time, string? groupName, long groupId = 0, long seq = 0) { }
        public string GetProfileSummary(string uid, long scopeGroupId = 0, int limit = 12, long beforeSeq = long.MaxValue, long beforeUnix = long.MaxValue, bool allScopes = false) => string.Empty;
        public void SetProfileOverride(string uid, string scope, string? overrideText) { }
        public void SetEvidence(string uid, string scope, string evidenceJson) { }
        public (string AutoSummary, string OverrideText, string EvidenceJson) GetDetailedSummary(string uid, string scope) => ("", "", "[]");
    }

    private sealed class Step22Panel : IPanelNotifier
    {
        public void EmitLog(string text) { }
        public void SetThinking(BotConversation conversation, bool thinking) { }
        public void NotifyMessageAdded(string key, ChatMessage message) { }
        public void NotifyConversationsChanged() { }
        public void NotifyStateChanged() { }
    }

    private sealed class NoopResearch : IResearchUseCase
    {
        public bool IsReady => true;
        public bool TryBeginSearch(string sourceKey, int cooldownSeconds, out string reason) { reason = ""; return false; }
        public Task<WebSearchResult?> SearchAsync(string sourceKey, string query, CancellationToken ct = default) => Task.FromResult<WebSearchResult?>(null);
        public Task<string?> ReadPageAsync(string sourceKey, string url, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public void AddNote(string sourceKey, string note) { }
        public void KeepNote(string sourceKey, string? note, string reason) { }
        public string? TakeNote(string sourceKey) => null;
    }
}
