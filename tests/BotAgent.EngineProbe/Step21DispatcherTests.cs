using BotAgent.Domain.Configuration;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Plugins;
using BotAgent.Services.Conversations;
using BotAgent.Services.OneBot;
using BotAgent.Services.Plugins;
using BotAgent.Services.Reply;

namespace BotAgent.EngineProbe;

internal static class Step21DispatcherTests
{
    private static void Ensure(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static async Task RunAsync()
    {
        PriorityAndStageDispatchTests();
        FailClosedReservedCommandTests();
        await ConversationDeletionIsolationAndPluginTestsAsync();
        ReplyPipelineCtorBudgetTests();
    }

    private static InboundChatMessage Msg(string text, bool allowsCommands = true, string? envelopeText = null)
    {
        PlatformInboundEnvelope? env = null;
        if (envelopeText is not null)
        {
            var conv = new ConversationId(PlatformId.QqPrivate, AccountScope.Legacy, ConversationKind.GroupChat, "10001");
            var msgRef = new MessageRef(conv, "m1");
            var sender = new ParticipantId(PlatformId.QqPrivate, AccountScope.Legacy, "20001");
            var driver = new DriverKey(PlatformId.QqPrivate, AccountScope.Legacy, string.Empty);
            env = new PlatformInboundEnvelope(
                new PlatformMessageOrigin(driver, msgRef),
                new InboundMessage(msgRef, sender, "群友A", envelopeText, DateTimeOffset.UtcNow));
        }
        return new InboundChatMessage(100, true, 20001, 10001, "群友A", text, DateTimeOffset.UtcNow, false)
        {
            AllowsCommands = allowsCommands,
            Envelope = env,
        };
    }

    private static void PriorityAndStageDispatchTests()
    {
        var trace = new List<string>();
        var dispatcher = new InboundCommandDispatcher(
        [
            new DelegateInboundCommandHandler(220, _ => { trace.Add("h220"); return false; }),
            new DelegateInboundCommandHandler(200, _ => { trace.Add("h200"); return true; }),
            new DelegateInboundCommandHandler(210, _ => { trace.Add("h210"); return true; }),
            new DelegateInboundCommandHandler(100, _ => { trace.Add("pre-aside"); return true; }, InboundCommandStage.PreAside),
            new DelegateInboundCommandHandler(300, _ => { trace.Add("post"); return true; }, InboundCommandStage.PostConversation, ignoreAsideOnly: true),
        ]);

        Ensure(dispatcher.TryDispatch(InboundCommandStage.PreAside, new InboundCommandContext(Msg("ok"), "ok", false)),
            "PreAside handler should dispatch");
        Ensure(dispatcher.TryDispatch(InboundCommandStage.PreConversation, new InboundCommandContext(Msg("//kb help"), "//kb help", false)),
            "PreConversation lower priority number should run first and short-circuit");
        Ensure(string.Join(",", trace) == "pre-aside,h200",
            $"Expected trace 'pre-aside,h200' but got '{string.Join(",", trace)}'");

        trace.Clear();
        Ensure(!dispatcher.TryDispatch(InboundCommandStage.PostConversation, new InboundCommandContext(Msg("//status"), "//status", AsideOnly: true)),
            "IgnoreAsideOnly=true handler must skip when AsideOnly is true");
        Ensure(!dispatcher.TryDispatch(InboundCommandStage.PostConversation, new InboundCommandContext(Msg("//status", allowsCommands: false), "//status", AsideOnly: false)),
            "RequiresAllowCommands=true handler must skip when AllowsCommands is false");
        Ensure(dispatcher.TryDispatch(InboundCommandStage.PostConversation, new InboundCommandContext(Msg("//status", allowsCommands: true), "//status", AsideOnly: false)),
            "PostConversation handler should run when allowed and not asideOnly");
    }

    private static void FailClosedReservedCommandTests()
    {
        var dispatcher = new InboundCommandDispatcher();
        foreach (var raw in new[] { "//memory list", "//kb list", "//remind 10m ping", "//todo add task", "//identity whoami", "@10001 //kb list" })
        {
            var stripped = InboundCommandDispatcher.StripLeadingAtMentions(raw);
            Ensure(dispatcher.IsBlockedReserved(new InboundCommandContext(Msg(raw, allowsCommands: false), stripped, false)),
                $"Reserved command '{raw}' with AllowsCommands=false must block Fail-Closed");
            Ensure(dispatcher.IsBlockedReserved(new InboundCommandContext(Msg(raw, allowsCommands: true), stripped, true)),
                $"Reserved command '{raw}' with AsideOnly=true must block Fail-Closed");
            Ensure(!dispatcher.IsBlockedReserved(new InboundCommandContext(Msg(raw, allowsCommands: true), stripped, false)),
                $"Reserved command '{raw}' when allowed and not asideOnly must proceed to handler");
        }

        var envMsg = Msg("hello", allowsCommands: false, envelopeText: "  //memory status");
        Ensure(dispatcher.IsBlockedReserved(new InboundCommandContext(envMsg, "hello", false)),
            "Envelope //memory prefix must trigger Fail-Closed reserved blocking");

        Ensure(!dispatcher.IsBlockedReserved(new InboundCommandContext(Msg("//status", allowsCommands: false), "//status", false)),
            "Non-reserved //status with AllowsCommands=false must NOT be blocked as reserved");
    }

    private static async Task ConversationDeletionIsolationAndPluginTestsAsync()
    {
        var calls = new List<string>();
        var plugins = new PluginManager(_ => { });
        var vibesPlugin = new FakeVibesPlugin();
        plugins.Register(vibesPlugin);
        await plugins.StartAllAsync(CancellationToken.None);

        var listeners = new IConversationDeletionListener[]
        {
            new DelegateConversationDeletionListener(_ => { calls.Add("first"); throw new InvalidOperationException("synthetic failure"); }),
            new DelegateConversationDeletionListener(key => calls.Add("second:" + key)),
            new PluginConversationDeletionListener(plugins),
        };
        var dispatcher = new ConversationDeletionDispatcher(listeners, plugins);
        dispatcher.Dispatch("group:10001");

        Ensure(calls.SequenceEqual(["first", "second:group:10001"]),
            $"Exception in first listener must be isolated; got '{string.Join(",", calls)}'");
        Ensure(vibesPlugin.ClearedKeys.SequenceEqual(["group:10001"]),
            "PluginConversationDeletionListener must dispatch ClearConversation dynamically via PluginManager");

        await plugins.StopAllAsync(CancellationToken.None);
    }

    private static void ReplyPipelineCtorBudgetTests()
    {
        var ctor = typeof(ReplyPipeline).GetConstructors().Single();
        var paramCount = ctor.GetParameters().Length;
        Ensure(paramCount <= 35, $"ReplyPipeline ctor parameter count {paramCount} exceeds budget 35");
    }

    private sealed class FakeVibesPlugin : IBotPlugin, IVibesContribution
    {
        public string Id => "preset.feature.vibes";
        public string Version => "1.1.0";
        public string Name => "synthetic vibes";
        public string Description => "synthetic deletion probe";
        public PluginCategory Category => PluginCategory.Feature;
        public List<string> ClearedKeys { get; } = [];

        public Task InitializeAsync(CancellationToken ct) => Task.CompletedTask;
        public Task ShutdownAsync(CancellationToken ct) => Task.CompletedTask;
        public void Remember(string sourceKey, string? vibe, string? note, DateTimeOffset now) { }
        public string Current(string sourceKey, DateTimeOffset now) => "neutral";
        public string? Hint(string sourceKey, DateTimeOffset now) => null;
        public bool IsSober(string sourceKey, DateTimeOffset now) => false;
        public void ClearConversation(string sourceKey) => ClearedKeys.Add(sourceKey);
    }
}
