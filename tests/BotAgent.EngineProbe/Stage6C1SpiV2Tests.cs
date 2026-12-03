using BotAgent.Domain.Conversation;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Permissions;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Plugins;
using BotAgent.Domain.Qq;
using BotAgent.Services.Conversations;
using BotAgent.Services.OneBot;
using BotAgent.Services.Plugins;
using BotAgent.Services.Reply;
using BotAgent.Services.Stickers;
using BotAgent.Services.Voice;

namespace BotAgent.EngineProbe;

internal static class Stage6C1SpiV2Tests
{
    private static void Ensure(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static async Task RunAsync()
    {
        ContractConsolidationAndIdentityTests();
        ToolCategory20ApprovalAndBoundaryTests();
        await CommandContributionBridgeTestsAsync();
        await EventHandlerDispatcherPrivacyAndIsolationTestsAsync();
        await ConversationLifecycleContributionTestsAsync();
    }

    private static void ContractConsolidationAndIdentityTests()
    {
        var sdk = typeof(IPluginContribution).Assembly;
        Ensure(sdk.GetName().Name == "BotAgent.Plugin.Contracts", "SDK name mismatch");
        Ensure(sdk.GetName().Version == new Version(2, 0, 0, 0), $"Expected SDK v2, got {sdk.GetName().Version}");
        Ensure(!sdk.GetReferencedAssemblies().Any(a => a.Name!.StartsWith("BotAgent.", StringComparison.Ordinal)),
            "BotAgent.Plugin.Contracts must not reference host assemblies");

        Ensure(typeof(ToolCategory).Assembly == sdk, "ToolCategory must live in BotAgent.Plugin.Contracts");
        Ensure(typeof(ICommandContribution).Assembly == sdk, "ICommandContribution must live in BotAgent.Plugin.Contracts");
        Ensure(typeof(IEventHandlerContribution).Assembly == sdk, "IEventHandlerContribution must live in BotAgent.Plugin.Contracts");
        Ensure(typeof(ITurnContextContributor).Assembly == sdk, "ITurnContextContributor must live in BotAgent.Plugin.Contracts");
        Ensure(typeof(IConversationLifecycleContribution).Assembly == sdk, "IConversationLifecycleContribution must live in BotAgent.Plugin.Contracts");

        var media = typeof(IVoiceRuntimeContribution).Assembly;
        Ensure(media.GetName().Name == "BotAgent.Media.Contracts" && media.GetName().Version == new Version(2, 0, 0, 0),
            $"Expected BotAgent.Media.Contracts v2, got {media.GetName().FullName}");
        Ensure(typeof(IStickerRuntimeContribution).Assembly == media, "Voice and Stickers must share BotAgent.Media.Contracts");

        Ensure(Type.GetType(typeof(ToolCategory).FullName + ", BotAgent.Core", true) == typeof(ToolCategory),
            "BotAgent.Core must type-forward ToolCategory to Plugin.Contracts");
        Ensure(Type.GetType(typeof(ITurnContextContributor).FullName + ", BotAgent.Conversation.Contracts", true) == typeof(ITurnContextContributor),
            "BotAgent.Conversation.Contracts must type-forward ITurnContextContributor to Plugin.Contracts");
    }

    private static void ToolCategory20ApprovalAndBoundaryTests()
    {
        var t0 = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        ToolCategory[] writeCategories = [ToolCategory.KnowledgeWrite, ToolCategory.SchedulerWrite, ToolCategory.TodoWrite];

        foreach (var category in writeCategories)
        {
            Ensure(!ToolDescriptor.AlwaysDenied(category), $"{category} must not be AlwaysDenied");
        }

        var registry = new ToolRegistry()
            .Register(new ToolDescriptor("kb.save", ToolCategory.KnowledgeWrite, "Save knowledge", ReadOnly: false))
            .Register(new ToolDescriptor("reminder.create", ToolCategory.SchedulerWrite, "Create reminder", ReadOnly: false))
            .Register(new ToolDescriptor("todo.add", ToolCategory.TodoWrite, "Add todo", ReadOnly: false));

        // Null ApprovalRequiredCategories must default to requiring approval for SPI 2.0 write categories.
        var defaultPolicy = new ToolPolicy(
            new HashSet<string>(registry.Ids, StringComparer.Ordinal),
            MaxCallsPerRun: 5,
            ApprovableCategories: new HashSet<ToolCategory>(writeCategories),
            ApprovalRequiredCategories: null);

        foreach (var id in registry.Ids)
        {
            Ensure(registry.TryGet(id, out var descriptor), $"Missing descriptor {id}");
            Ensure(defaultPolicy.RequiresApproval(descriptor), $"Expected default RequiresApproval=true for {id}");

            var deniedNoTicket = ToolGate.Evaluate(registry, defaultPolicy, new ToolRequest(id, "group:10001"));
            Ensure(!deniedNoTicket.Allow && deniedNoTicket.ReasonCode == "approval_required",
                $"Expected approval_required for {id}, got {deniedNoTicket.Describe()}");

            var deniedCrossConv = ToolGate.Evaluate(registry, defaultPolicy,
                new ToolRequest(id, "group:10001", TargetConversationKey: "group:10002"));
            Ensure(!deniedCrossConv.Allow && deniedCrossConv.ReasonCode == "cross_conversation",
                $"Expected cross_conversation for {id}, got {deniedCrossConv.Describe()}");

            var store = new ApprovalStore();
            var created = store.Create($"req-{id}", id, "write check", "group:10001", "20001", new HashSet<string>(StringComparer.Ordinal) { "admin:20002" }, t0);
            var decided = store.Decide(created.RequestId, "admin:20002", "group:10001", approve: true, t0.AddSeconds(1));
            var (consume, ticket) = store.Consume(created.RequestId, "group:10001", t0.AddSeconds(2));
            Ensure(decided.Ok && consume.Ok && ticket is not null, $"Approval flow failed for {id}");

            var allowed = ToolGate.Evaluate(registry, defaultPolicy, new ToolRequest(id, "group:10001"), ticket);
            Ensure(allowed.Allow && allowed.ReasonCode == "allowed", $"Expected allowed with ticket for {id}, got {allowed.Describe()}");
        }
    }

    private static async Task CommandContributionBridgeTestsAsync()
    {
        var logs = new List<string>();
        var manager = new PluginManager(logs.Add);
        var replies = new List<string>();
        var trace = new List<string>();

        var throwing = new StubCommandPlugin("community.cmd.broken", [new CommandDescriptor("//broken", Priority: 10, Reserved: true)], _ => throw new InvalidOperationException("boom"));
        var primary = new StubCommandPlugin("community.cmd.ping",
            [new CommandDescriptor("//ping", Priority: 20, RequiresAllowCommands: true, IgnoreAsideOnly: false, Reserved: true)],
            inv =>
            {
                trace.Add($"primary:{inv.ConversationKey}:{inv.SenderId}:{inv.IsAdmin}");
                return new CommandDispatchResult(true, "pong:10001");
            });
        var fallback = new StubCommandPlugin("community.cmd.late",
            [new CommandDescriptor("//ping", Priority: 50, Reserved: false)],
            _ => { trace.Add("fallback"); return new CommandDispatchResult(true, "late"); });

        await manager.ReplaceAsync(throwing, true, CancellationToken.None);
        await manager.ReplaceAsync(primary, true, CancellationToken.None);
        await manager.ReplaceAsync(fallback, true, CancellationToken.None);
        try
        {
            var bridge = new PluginCommandBridge(manager, (_, text) => replies.Add(text), logs.Add);
            var dispatcher = new InboundCommandDispatcher([bridge]);

            var blockedCmd = new QqChatMessage(1, true, 20001, 10001, "群友A", "//broken test", new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero), false)
            {
                AllowsCommands = false,
                SenderRole = "admin"
            };
            Ensure(dispatcher.IsBlockedReserved(new InboundCommandContext(blockedCmd, "//broken test", false)),
                "Reserved plugin command with AllowsCommands=false must fail closed");
            Ensure(dispatcher.IsBlockedReserved(new InboundCommandContext(blockedCmd with { AllowsCommands = true }, "//ping hi", AsideOnly: true)),
                "Reserved plugin command with AsideOnly=true must fail closed");

            var allowedCmd = blockedCmd with { AllowsCommands = true, Text = "//ping hello" };
            Ensure(dispatcher.TryDispatch(InboundCommandStage.PreConversation, new InboundCommandContext(allowedCmd, "//ping hello", false)),
                "PluginCommandBridge should dispatch matching plugin command");
            Ensure(trace.SequenceEqual(["primary:group:10001:20001:True"]), "Higher priority command must run first and short-circuit");
            Ensure(replies.SequenceEqual(["pong:10001"]), "PluginCommandBridge must forward non-empty ReplyText");

            // Broken plugin throws on //broken, must be isolated without crashing host dispatch.
            var brokenMsg = blockedCmd with { AllowsCommands = true, Text = "//broken" };
            Ensure(!dispatcher.TryDispatch(InboundCommandStage.PreConversation, new InboundCommandContext(brokenMsg, "//broken", false)),
                "Throwing plugin command must be isolated and return unhandled");
        }
        finally
        {
            await manager.StopAllAsync(CancellationToken.None);
        }
    }

    private static async Task EventHandlerDispatcherPrivacyAndIsolationTestsAsync()
    {
        var logs = new List<string>();
        var manager = new PluginManager(logs.Add);
        var seenViews = new List<(string Id, PluginEventView View)>();
        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

        var broken = new StubEventPlugin("community.ev.broken", [PluginEventKind.MessageReceived], 5,
            _ => throw new InvalidOperationException("event-boom"));
        var restricted = new StubEventPlugin("community.ev.restricted", [PluginEventKind.MessageReceived, PluginEventKind.PokeNotice], 10,
            ev => { seenViews.Add(("restricted", ev)); return new PluginEventOutcome(true, "ack-restricted", SuppressDefaultReply: false); });
        var privileged = new StubEventPlugin("community.ev.privileged", [PluginEventKind.MessageReceived], 20,
            ev => { seenViews.Add(("privileged", ev)); return new PluginEventOutcome(true, "ack-privileged", SuppressDefaultReply: true); });

        await manager.ReplaceAsync(broken, true, CancellationToken.None);
        await manager.ReplaceAsync(restricted, true, CancellationToken.None);
        await manager.ReplaceAsync(privileged, true, CancellationToken.None);
        try
        {
            var dispatcher = new PluginEventDispatcher(
                manager,
                allowsMessageText: id => id == "community.ev.privileged",
                log: logs.Add);

            var origin = new PlatformContext(PlatformId.QqPrivate, AccountScope.Legacy, string.Empty);
            var conv = new ConversationId(PlatformId.QqPrivate, AccountScope.Legacy, ConversationKind.GroupChat, "10001");
            var msg = new InboundMessage(new MessageRef(conv, "m1"), new ParticipantId(PlatformId.QqPrivate, AccountScope.Legacy, "20001"),
                "群友A", "sensitive group body 10001", now, IsMentioned: true);
            var res = dispatcher.Dispatch(new MessageReceivedEvent(origin, now, msg));

            Ensure(res.Handled && res.SuppressDefaultReply, "Expected handled + suppressed default reply");
            Ensure(res.Replies.SequenceEqual(["ack-restricted", "ack-privileged"]), "Both non-throwing subscribers should run in priority order");
            Ensure(seenViews.Count == 2, "Expected 2 recorded views");
            Ensure(seenViews[0].Id == "restricted" && seenViews[0].View.MessageText is null && seenViews[0].View.ConversationKey == "group:10001",
                "Unauthorized plugin must receive MessageText=null (Fail-Closed privacy)");
            Ensure(seenViews[1].Id == "privileged" && seenViews[1].View.MessageText == "sensitive group body 10001",
                "Authorized plugin receives MessageText");

            seenViews.Clear();
            var poke = new PokeNoticeEvent(origin, now, conv,
                new ParticipantId(PlatformId.QqPrivate, AccountScope.Legacy, "20001"),
                new ParticipantId(PlatformId.QqPrivate, AccountScope.Legacy, "10000"),
                TargetsSelf: true);
            var pokeRes = dispatcher.Dispatch(poke);
            Ensure(pokeRes.Handled && !pokeRes.SuppressDefaultReply && seenViews.Count == 1 && seenViews[0].Id == "restricted",
                "Subscription filter must deliver PokeNotice only to subscribed plugin");
        }
        finally
        {
            await manager.StopAllAsync(CancellationToken.None);
        }
    }

    private static async Task ConversationLifecycleContributionTestsAsync()
    {
        var manager = new PluginManager(_ => { });
        var cleaned = new List<string>();

        var good = new StubLifecyclePlugin("community.lifecycle.good", key => cleaned.Add("good:" + key));
        var broken = new StubLifecyclePlugin("community.lifecycle.broken", _ => throw new InvalidOperationException("cleanup-boom"));

        await manager.ReplaceAsync(good, true, CancellationToken.None);
        await manager.ReplaceAsync(broken, true, CancellationToken.None);
        try
        {
            var listener = new PluginConversationDeletionListener(manager);
            listener.OnConversationDeleted("group:10001");
            Ensure(cleaned.SequenceEqual(["good:group:10001"]), "IConversationLifecycleContribution must dispatch dynamically and isolate failures");
        }
        finally
        {
            await manager.StopAllAsync(CancellationToken.None);
        }
    }

    private sealed class StubCommandPlugin(string id, CommandDescriptor[] commands, Func<CommandInvocation, CommandDispatchResult> exec)
        : IBotPlugin, IPluginContributionSource, ICommandContribution
    {
        public string Id => id;
        public string Name => id;
        public string Version => "2.0.0";
        public string Description => "synthetic command plugin";
        public PluginCategory Category => PluginCategory.Feature;
        public Task InitializeAsync(PluginContext context, CancellationToken ct) => Task.CompletedTask;
        public Task ShutdownAsync(CancellationToken ct) => Task.CompletedTask;
        public object? GetContribution(Type contract) => contract == typeof(ICommandContribution) ? this : null;
        public CommandDescriptor[] DescribeCommands() => commands;
        public CommandDispatchResult TryExecute(CommandInvocation invocation) => exec(invocation);
    }

    private sealed class StubEventPlugin(string id, PluginEventKind[] kinds, int priority, Func<PluginEventView, PluginEventOutcome> handle)
        : IBotPlugin, IPluginContributionSource, IEventHandlerContribution
    {
        public string Id => id;
        public string Name => id;
        public string Version => "2.0.0";
        public string Description => "synthetic event plugin";
        public PluginCategory Category => PluginCategory.Feature;
        public Task InitializeAsync(PluginContext context, CancellationToken ct) => Task.CompletedTask;
        public Task ShutdownAsync(CancellationToken ct) => Task.CompletedTask;
        public object? GetContribution(Type contract) => contract == typeof(IEventHandlerContribution) ? this : null;
        public PluginEventSubscription DescribeSubscription() => new(kinds, priority);
        public PluginEventOutcome Handle(PluginEventView ev) => handle(ev);
    }

    private sealed class StubLifecyclePlugin(string id, Action<string> onDeleted)
        : IBotPlugin, IPluginContributionSource, IConversationLifecycleContribution
    {
        public string Id => id;
        public string Name => id;
        public string Version => "2.0.0";
        public string Description => "synthetic lifecycle plugin";
        public PluginCategory Category => PluginCategory.Feature;
        public Task InitializeAsync(PluginContext context, CancellationToken ct) => Task.CompletedTask;
        public Task ShutdownAsync(CancellationToken ct) => Task.CompletedTask;
        public object? GetContribution(Type contract) => contract == typeof(IConversationLifecycleContribution) ? this : null;
        public void OnConversationDeleted(string sourceKey) => onDeleted(sourceKey);
    }
}
