using BotAgent.Domain.Messaging;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Plugins;
using BotAgent.Domain.Reply;
using BotAgent.TestKit;

namespace BotAgent.EngineProbe;

internal static class Stage6C2TestKitTests
{
    public static async Task RunAsync()
    {
        await FakeClockTestsAsync();
        await FakePlatformAndEventBusTestsAsync();
        await FakeModelClientTestsAsync();
        Spi2AndOutboundDslTests();
    }

    private static async Task FakeClockTestsAsync()
    {
        var clock = new FakeClock();
        Check(clock.UtcNow == FakeClock.DefaultEpoch, "FakeClock initializes to fixed epoch");
        var t0 = clock.UtcNow;
        var tick0 = clock.TickCount;

        clock.Advance(TimeSpan.FromSeconds(15));
        Check(clock.UtcNow == t0.AddSeconds(15), "FakeClock.Advance moves UTC clock forward");
        Check(clock.TickCount == tick0 + 15_000, "FakeClock.Advance moves monotonic TickCount forward");

        await clock.Delay(250, CancellationToken.None);
        Check(clock.TickCount == tick0 + 15_250, "FakeClock.Delay advances virtual clock without waiting");
        Check(clock.RecordedDelays.Count == 1 && clock.RecordedDelays[0] == TimeSpan.FromMilliseconds(250),
            "FakeClock records delayed durations");

        var backwardsThrew = false;
        try { clock.Advance(TimeSpan.FromSeconds(-1)); }
        catch (ArgumentOutOfRangeException) { backwardsThrew = true; }
        Check(backwardsThrew, "FakeClock.Advance throws ArgumentOutOfRangeException on negative delta");
    }

    private static async Task FakePlatformAndEventBusTestsAsync()
    {
        var clock = new FakeClock();
        var adapter = new FakePlatformAdapter(
            new PlatformContext(PlatformId.Feishu, AccountScope.Default, "feishu-1"),
            PlatformCapabilities.Feishu,
            displayName: "Fake Feishu",
            tag: "feishu",
            clock: clock);
        var bus = new FakePlatformEventBus(adapter);

        var receivedEvents = new List<PlatformEvent>();
        bus.EventReceived += ev => receivedEvents.Add(ev);

        var group = TestKitHarness.SyntheticGroup("10001", PlatformId.Feishu);
        var msgRef = new MessageRef(group, "om-100");
        adapter.SeedQuotedMessage(msgRef, "quoted text", "10002");

        var inbound = TestKitHarness.SyntheticInboundMessage(group, "hello testkit", clock.UtcNow, isMentioned: true);
        adapter.EmitInbound(inbound);
        Check(receivedEvents.Count == 1 && receivedEvents[0] is MessageReceivedEvent,
            "FakePlatformEventBus forwards MessageReceivedEvent");

        var resolved = bus.ResolveMessenger(group);
        Check(ReferenceEquals(resolved, adapter), "FakePlatformEventBus resolves matching messenger");

        var quoted = await resolved!.GetQuotedMessageAsync(msgRef);
        Check(quoted.Text == "quoted text" && quoted.SenderId == "10002", "FakePlatformAdapter returns seeded quote");

        var outbound = new OutboundMessage(group, "reply body", ReplyToMessageId: "om-100")
        {
            Segments = [new ReplyRefSegment("om-100"), new TextSegment("reply body")]
        };
        var delivery = await resolved.SendAsync(adapter.Context, outbound);
        Check(delivery.IsSuccess, "FakePlatformAdapter returns successful delivery by default");

        adapter.AssertOutbound()
            .HasCount(1)
            .LastTargetIs(group)
            .LastReplyTo("om-100")
            .LastTextContains("reply")
            .LastHasSegment<ReplyRefSegment>(s => s.NativeMessageId == "om-100")
            .LastHasNoSegment<ImageSegment>()
            .LastSegmentTypesEqual(typeof(ReplyRefSegment), typeof(TextSegment));

        var mismatchCountThrew = false;
        try { adapter.AssertOutbound().HasCount(2); }
        catch (InvalidOperationException) { mismatchCountThrew = true; }
        Check(mismatchCountThrew, "OutboundAssertionScope throws when expected message count differs");

        var mismatchSegThrew = false;
        try { adapter.AssertOutbound().LastHasSegment<ImageSegment>(); }
        catch (InvalidOperationException) { mismatchSegThrew = true; }
        Check(mismatchSegThrew, "OutboundAssertionScope throws when expected segment type is missing");

        adapter.SetConnected(false, "network_down");
        Check(!adapter.IsConnected && bus.GetSnapshots().Single().LastErrorCode == "network_down",
            "FakePlatformAdapter connection transition updates snapshot and emits ConnectionStateEvent");
        Check(receivedEvents.Count == 2 && receivedEvents[1] is ConnectionStateEvent { IsConnected: false },
            "FakePlatformEventBus observes ConnectionStateEvent");
    }

    private static async Task FakeModelClientTestsAsync()
    {
        var model = new FakeModelClient();
        model.EnqueueCompletion(new CompletionResult(92, "scripted reply", "raw", Action: ReplyAction.Reply, ReasonCode: "ok"));
        model.EnqueueChat("scripted chat");

        var c1 = await model.CompleteAsync(Array.Empty<BotAgent.Domain.Conversation.ChatMessage>());
        var c2 = await model.CompleteAsync(Array.Empty<BotAgent.Domain.Conversation.ChatMessage>());
        var chat = await model.CompleteChatAsync("gpt-test", "sys", new[] { ("user", "ping") }, 64, 0.2);

        Check(c1.Reply == "scripted reply" && model.CompletionCalls.Count == 2, "FakeModelClient replays scripted completions");
        Check(c2.Action == ReplyAction.Silent, "FakeModelClient falls back to DefaultCompletion when queue empties");
        Check(chat == "scripted chat" && model.ChatCalls.Single().Model == "gpt-test",
            "FakeModelClient records and replays CompleteChatAsync");
    }

    private static void Spi2AndOutboundDslTests()
    {
        var clock = new FakeClock();
        var cmdPlugin = new TestCommandContrib();
        var invocation = TestKitHarness.SyntheticCommandInvocation("/ping world", clock.UtcNow);
        var handled = TestKitHarness.InvokeCommand(cmdPlugin, invocation);
        Check(handled.Handled && handled.ReplyText == "pong:world", "TestKitHarness invokes ICommandContribution");

        var blocked = TestKitHarness.InvokeCommand(cmdPlugin, invocation with { AllowsCommands = false });
        Check(!blocked.Handled, "TestKitHarness enforces RequiresAllowCommands Fail-Closed");

        var eventPlugin = new TestEventContrib();
        var rawView = new PluginEventView(
            PluginEventKind.MessageReceived,
            PlatformId.Local,
            AccountScope.Default,
            "local:group:10001",
            "10002",
            null,
            "m-1",
            "synthetic secret body",
            IsGroup: true,
            MentionedBot: false,
            Timestamp: clock.UtcNow);

        var redacted = TestKitHarness.DispatchEvent(eventPlugin, rawView);
        Check(redacted.Handled && eventPlugin.LastObservedText is null,
            "TestKitHarness redacts MessageText Fail-Closed when allowsMessageText is false");

        var unredacted = TestKitHarness.DispatchEvent(eventPlugin, rawView, allowsMessageText: true);
        Check(unredacted.Handled && eventPlugin.LastObservedText == "synthetic secret body",
            "TestKitHarness passes MessageText only when explicitly permitted");

        var lifecyclePlugin = new TestLifecycleContrib();
        TestKitHarness.NotifyConversationDeleted(lifecyclePlugin, "group:10001");
        Check(lifecyclePlugin.DeletedKey == "group:10001", "TestKitHarness notifies IConversationLifecycleContribution");

        var blankCmd = TestKitHarness.InvokeCommand(new WhitespacePrefixCommandContrib(), invocation);
        Check(!blankCmd.Handled, "TestKitHarness skips null/whitespace command prefixes");
    }

    private sealed class WhitespacePrefixCommandContrib : ICommandContribution
    {
        public CommandDescriptor[] DescribeCommands() => [new("   ", Priority: 1)];
        public CommandDispatchResult TryExecute(CommandInvocation invocation) => new(true, "should_not_run");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Stage6C2TestKitTests failed: " + message);
    }

    private sealed class TestCommandContrib : ICommandContribution
    {
        public CommandDescriptor[] DescribeCommands() => [new("/ping", Priority: 10)];
        public CommandDispatchResult TryExecute(CommandInvocation invocation)
            => new(true, "pong:" + invocation.StrippedText["/ping".Length..].Trim());
    }

    private sealed class TestEventContrib : IEventHandlerContribution
    {
        public string? LastObservedText { get; private set; }
        public PluginEventSubscription DescribeSubscription() => new([PluginEventKind.MessageReceived]);
        public PluginEventOutcome Handle(PluginEventView ev)
        {
            LastObservedText = ev.MessageText;
            return new PluginEventOutcome(true, AuditCode: "observed");
        }
    }

    private sealed class TestLifecycleContrib : IConversationLifecycleContribution
    {
        public string? DeletedKey { get; private set; }
        public void OnConversationDeleted(string sourceKey) => DeletedKey = sourceKey;
    }
}
