extern alias StorageModule;

using System.Collections.Immutable;
using System.Net;
using System.Reflection;
using System.Text.Json.Nodes;
using BotAgent.Adapters.Panel;
using BotAgent.Adapters.Persistence;
using BotAgent.Adapters.Platforms;
using BotAgent.Adapters.Time;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Qq;
using BotAgent.Engine.Platforms;
using BotAgent.Services;
using BotAgent.Services.Conversations;
using BotAgent.Services.OneBot;
using BotAgent.Services.Ops;
using BotAgent.Services.Panel;
using BotAgent.Services.Platforms;
using BotAgent.Services.Plugins;
using BotAgent.Services.Poke;
using BotAgent.Services.Qq;
using BotAgent.Services.Reply;
using BotAgent.Services.Resilience;
using BotAgent.Services.Stickers;
using BotAgent.Services.Voice;
using Microsoft.Data.Sqlite;

namespace BotAgent.ReviewRemediationProbe;

internal static class Stage5APlatformTrunkTests
{
    private const string ChildArgument = "--stage5a-packages";
    private const string SuccessMarker = "STAGE5A_PACKAGES failed=0";

    internal static async Task<int?> TryRunChildAsync(string[] args)
        => args is [ChildArgument] ? await RunPackagesChildAsync() : null;

    public static async Task RunAsync(Action<bool, string> check)
    {
        await VerifyPlatformEventHierarchyAsync(check);
        await VerifyOutboundDecoratorPipelineAsync(check);
        await VerifyReadyzAndHostInversionAsync(check);
        await ManagedCapabilityContractTests.RunIsolatedAsync(
            ChildArgument,
            SuccessMarker,
            check,
            "Stage 5A real platform driver packages support multi-instance resolve and fail-closed creation");
    }

    private static async Task VerifyPlatformEventHierarchyAsync(Action<bool, string> check)
    {
        var box = new SettingsBox(new AppSettings());
        var transport = new FakeOneBotTransport();
        using var gateway = new OneBotGateway(box, transportFactory: _ => transport);
        var origin = new PlatformContext(PlatformId.QqPrivate, AccountScope.Legacy);
        using var adapter = new QqChatSourcePlatformAdapter(gateway, origin, PlatformCapabilities.QqOneBot, "QQ私域", "私域");

        var legacyMessages = new List<QqChatMessage>();
        var platformEvents = new List<PlatformEvent>();
        gateway.MessageReceived += msg => legacyMessages.Add(msg);
        adapter.EventReceived += evt => { lock (platformEvents) platformEvents.Add(evt); };

        await gateway.StartAsync();
        await adapter.StartAsync();

        var groupUploadJson = new JsonObject
        {
            ["post_type"] = "notice",
            ["notice_type"] = "group_upload",
            ["self_id"] = 10009L,
            ["group_id"] = 10001L,
            ["user_id"] = 20001L,
            ["time"] = 1_700_000_000L,
            ["file"] = new JsonObject
            {
                ["id"] = "file_10001",
                ["name"] = "spec.docx",
                ["size"] = 256L,
                ["busid"] = 102
            }
        }.ToJsonString();

        var offlineFileJson = new JsonObject
        {
            ["post_type"] = "notice",
            ["notice_type"] = "offline_file",
            ["self_id"] = 10009L,
            ["user_id"] = 20002L,
            ["time"] = 1_700_000_010L,
            ["file"] = new JsonObject
            {
                ["id"] = "file_10002",
                ["name"] = "notes.txt",
                ["size"] = 128L,
                ["url"] = "https://example.com/notes.txt",
            }
        }.ToJsonString();

        transport.EmitText(groupUploadJson);
        transport.EmitText(offlineFileJson);

        for (var i = 0; i < 60; i++)
        {
            lock (platformEvents)
            {
                if (platformEvents.OfType<FileUploadedNoticeEvent>().Count() >= 2) break;
            }
            await Task.Delay(25);
        }

        List<PlatformEvent> captured;
        lock (platformEvents) captured = [.. platformEvents];

        await gateway.StopAsync();

        var fileEvents = captured.OfType<FileUploadedNoticeEvent>().ToList();
        check(legacyMessages.Count == 0 && fileEvents.Count == 2,
            $"OneBot file upload notices emit only typed PlatformEvent without fabricating QqChatMessage (legacy={legacyMessages.Count}, files={fileEvents.Count}, total={captured.Count})");
        var gEvt = fileEvents.FirstOrDefault(e => e.SuppressAutoReply);
        var pEvt = fileEvents.FirstOrDefault(e => !e.SuppressAutoReply);
        check(gEvt is not null && gEvt.Conversation.Kind == ConversationKind.GroupChat && gEvt.File.FileName == "spec.docx",
            "OneBot group_upload maps to passive FileUploadedNoticeEvent");
        check(pEvt is not null && pEvt.Conversation.Kind == ConversationKind.PrivateChat && pEvt.File.FileName == "notes.txt",
            "OneBot offline_file maps to non-passive FileUploadedNoticeEvent");

        var conv = new ConversationId(PlatformId.QqPrivate, AccountScope.Legacy, ConversationKind.GroupChat, "10001");
        var participant = new ParticipantId(PlatformId.QqPrivate, AccountScope.Legacy, "20001");
        var interaction = new InteractionEvent(origin, DateTimeOffset.UnixEpoch, conv, participant, "act-1", "confirm");
        var poke = new PokeNoticeEvent(origin, DateTimeOffset.UnixEpoch, conv, participant, participant, TargetsSelf: true);
        var conn = new ConnectionStateEvent(origin, DateTimeOffset.UnixEpoch, true);
        check(interaction.Kind == PlatformEventKind.Interaction
            && poke.Kind == PlatformEventKind.PokeNotice
            && conn.Kind == PlatformEventKind.ConnectionState,
            "PlatformEvent subclasses expose strongly typed kinds and metadata");

        // Verify ReplyPipeline.HandlePlatformEvent handles FileUploadedNoticeEvent (no LLM call) & MessageRecalledNoticeEvent.
        var source = new SyntheticEventSource();
        var policy = new FixedPolicyResolver(new EffectivePlatformPolicy(
            origin, Registered: true, Connected: true, Enabled: true, ChatEnabled: true,
            PlatformCapabilities.QqOneBot, ImmutableHashSet<string>.Empty, ImmutableDictionary<string, bool>.Empty, Array.Empty<string>()));
        var whitelist = new WhitelistGate(box, policy);
        var registry = new ConversationRegistry(null!, box, source, whitelist.AllowsKey, _ => { });
        var ui = new PanelNotifier();
        var traces = new TurnTraceStore();
        var participation = new BotAgent.Services.Participation.ParticipationUseCase(box, _ => { });
        var model = DispatchProxy.Create<IModelClient, CountingModelProxy>();
        var modelCalls = (CountingModelProxy)(object)model;
        var pipeline = new ReplyPipeline(
            box, source, model, null!, registry, ui, whitelist,
            approvals: null!, participation: participation, poke: null!, vibes: null!, roles: null!,
            ownLedger: new OwnMessageLedger(new FakeOwnRepo(), _ => { }), agentCmds: null!, plain: null!,
            stickers: null!, voice: null!, music: null!, research: null!, links: null!, mood: null!,
            hooks: new ReplyHooks(_ => { }, () => 10009, () => false),
            traces: traces,
            platformPolicies: policy);

        var historyField = (System.Collections.Concurrent.ConcurrentDictionary<string, byte>)typeof(ReplyPipeline)
            .GetField("_historyRequested", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(pipeline)!;
        historyField.TryAdd("group:10001", 0);

        if (gEvt is not null) pipeline.HandlePlatformEvent(gEvt);
        var conversation = registry.Find("group:10001");
        check(conversation is not null && conversation.Messages.Count == 1
            && conversation.Messages[0].Text == "[文件:spec.docx]"
            && !conversation.HasPendingReply && modelCalls.Calls == 0,
            "HandlePlatformEvent ingests group FileUploadedNoticeEvent passively without triggering model");

        conversation!.Append(new ChatMessage
        {
            Role = MessageRole.Peer,
            SenderId = 20001,
            SenderName = "群友A",
            Text = "待撤回测试内容",
            Timestamp = DateTimeOffset.UnixEpoch.AddMinutes(1),
            QqMessageId = 778899
        });
        pipeline.HandlePlatformEvent(new MessageRecalledNoticeEvent(
            origin,
            DateTimeOffset.UnixEpoch.AddMinutes(2),
            conv,
            "778899",
            participant,
            participant));
        check(conversation.Messages.Any(m => m.QqMessageId == 778899 && m.Recalled),
            "HandlePlatformEvent handles MessageRecalledNoticeEvent cleanly by native ConversationId");
    }

    private static async Task VerifyOutboundDecoratorPipelineAsync(Action<bool, string> check)
    {
        var traceLog = new List<string>();
        var fixedNow = new DateTimeOffset(2026, 12, 2, 8, 0, 0, TimeSpan.Zero);
        var backoff = new ProtocolRiskBackoff(_ => { }, () => fixedNow, TimeSpan.FromMinutes(30));
        var audit = new RecordingAuditChain(traceLog);
        var ownRepo = new FakeOwnRepo();
        var ownLedger = new OwnMessageLedger(ownRepo, _ => { });
        var observer = new RecordingObserver(traceLog);
        var inner = new RecordingMessenger(traceLog);

        var wrapped = PlatformMessengerPipeline.Wrap(
            inner,
            () => backoff,
            () => audit,
            () => ownLedger,
            () => observer,
            key => key,
            () => fixedNow);

        var conv = new ConversationId(PlatformId.QqPrivate, AccountScope.Legacy, ConversationKind.GroupChat, "10001");
        var ctx = new PlatformContext(PlatformId.QqPrivate, AccountScope.Legacy);

        // 1. Positive delivery order: RiskBackoff -> AuditAndMask -> OwnMessageLedger -> TraceMetrics -> inner
        var okResult = await wrapped.SendAsync(ctx, new OutboundMessage(conv, "你好呀") { SourceKey = "group:10001" });
        check(okResult.IsSuccess && okResult.MessageId == "9001"
            && traceLog.SequenceEqual(["inner:你好呀", "observer:Success"])
            && ownLedger.TryGet("group:10001", 9001, out var saved) && saved.Text == "你好呀",
            "outbound decorator chain executes in exact order and records confirmed own message");

        // 2. Fail-Closed DLP block: blocks before inner and skips OwnMessageLedger
        traceLog.Clear();
        var dlpResult = await wrapped.SendAsync(ctx, new OutboundMessage(conv, "sk-example123456") { SourceKey = "group:10001" });
        check(!dlpResult.IsSuccess && dlpResult.ReasonCode == "dlp_blocked"
            && audit.Events.Count == 1 && audit.Events[0].EventType == "dlp_block"
            && !traceLog.Any(x => x.StartsWith("inner:", StringComparison.Ordinal))
            && !ownLedger.TryGet("group:10001", 9002, out _),
            "AuditAndMask decorator blocks DLP violation before inner delivery and skips ledger");

        // 3. Downstream transient failure must not enter OwnMessageLedger, and RiskBackoff observes wording
        traceLog.Clear();
        inner.NextResult = DeliveryResult.Transient("send_failed", wording: "消息发送频繁风控拦截");
        var failResult = await wrapped.SendAsync(ctx, new OutboundMessage(conv, "普通文本") { SourceKey = "group:10001" });
        check(!failResult.IsSuccess && ownRepo.Upserts == 1 && backoff.IsActive("group:10001"),
            "RiskBackoff observes risk failure wording and OwnMessageLedger skips failed send");

        // 4. RiskBackoff active short-circuits BEFORE AuditAndMask/DLP & inner
        traceLog.Clear();
        var backoffBlocked = await wrapped.SendAsync(ctx, new OutboundMessage(conv, "sk-example123456") { SourceKey = "group:10001" });
        check(!backoffBlocked.IsSuccess && backoffBlocked.ReasonCode == "risk_backoff"
            && audit.Events.Count == 1 && traceLog.Count == 0,
            "active RiskBackoff short-circuits before AuditAndMask, inner and observer");

        // 5. Observer exceptions must not override confirmed delivery
        backoff = new ProtocolRiskBackoff(_ => { }, () => fixedNow, TimeSpan.FromMinutes(30));
        inner.NextResult = null;
        observer.ThrowOnRecord = true;
        var isolated = await PlatformMessengerPipeline.Wrap(inner, () => backoff, () => audit, () => ownLedger, () => observer, null, () => fixedNow)
            .SendAsync(ctx, new OutboundMessage(conv, "正常回复") { SourceKey = "group:10001" });
        check(isolated.IsSuccess && isolated.MessageId == "9001",
            "TraceMetrics decorator isolates observer exceptions without failing delivery");
    }

    private static async Task VerifyReadyzAndHostInversionAsync(Action<bool, string> check)
    {
        var qqAdapter = new StubAdapter(new PlatformContext(PlatformId.QqPrivate, AccountScope.Legacy), connected: true);
        var feishuAdapter = new StubAdapter(new PlatformContext(PlatformId.Feishu, AccountScope.Default, "feishu-main"), connected: false);

        var (singleReady, singlePayload) = WebUiServer.BuildReadyzPayload(
            new PlatformRegistry([qqAdapter], [qqAdapter]));
        check(singleReady && singlePayload["ready"]!.GetValue<bool>()
            && singlePayload["onebot"]!.GetValue<string>() == "connected",
            "/readyz preserves single-platform backward-compatible ready & onebot status");

        var (partialReady, partialPayload) = WebUiServer.BuildReadyzPayload(
            new PlatformRegistry([qqAdapter, feishuAdapter], [qqAdapter, feishuAdapter]));
        check(!partialReady && !partialPayload["ready"]!.GetValue<bool>()
            && partialPayload["onebot"]!.GetValue<string>() == "connected"
            && partialPayload["platforms"]!["feishu"]!["connected"]!.GetValue<bool>() == false,
            "/readyz aggregates all enabled platforms and returns not-ready when one is disconnected");

        feishuAdapter.Connected = true;
        var (allReady, allPayload) = WebUiServer.BuildReadyzPayload(
            new PlatformRegistry([qqAdapter, feishuAdapter], [qqAdapter, feishuAdapter]));
        check(allReady && allPayload["ready"]!.GetValue<bool>()
            && allPayload["platforms"]!["feishu"]!["connected"]!.GetValue<bool>(),
            "/readyz turns 200 ready when all enabled platforms connect");

        var (emptyReady, emptyPayload) = WebUiServer.BuildReadyzPayload(
            new PlatformRegistry(Array.Empty<IPlatformAdapter>(), Array.Empty<IPlatformMessenger>()));
        check(!emptyReady && emptyPayload["onebot"]!.GetValue<string>() == "disabled",
            "/readyz reports not-ready and onebot=disabled when zero platforms are enabled");

        // Verify BotAgentHost.RefreshSelfIdAsync & SendAsBotAsync work via capability ports without OneBotGateway
        var box = new SettingsBox(new AppSettings());
        var bus = new StubEventBus();
        var identityAdapter = new IdentityCapableStubAdapter(
            new PlatformContext(PlatformId.QqPrivate, AccountScope.Legacy),
            selfId: 10088);
        bus.Adapters.Add(identityAdapter);
        bus.Messengers.Add(identityAdapter);

        var source = new SyntheticEventSource();
        var convRepo = new FakeConversationRepository();
        var registry = new ConversationRegistry(convRepo, box, source, _ => true, _ => { });
        registry.GetOrCreateByConversation(new ConversationId(PlatformId.QqPrivate, AccountScope.Legacy, ConversationKind.GroupChat, "10001"));
        var ui = new PanelNotifier();
        var brain = DispatchProxy.Create<IModelClient, CountingModelProxy>();
        var brainCalls = (CountingModelProxy)(object)brain;
        var traces = new TurnTraceStore();
        var pipeline = new ReplyPipeline(
            box, source, brain, null!, registry, ui, new WhitelistGate(box, new FixedPolicyResolver(new EffectivePlatformPolicy(
                identityAdapter.Context, true, true, true, true,
                PlatformCapabilities.QqOneBot, ImmutableHashSet<string>.Empty, ImmutableDictionary<string, bool>.Empty, Array.Empty<string>()))),
            null!, new BotAgent.Services.Participation.ParticipationUseCase(box, _ => { }),
            null!, null!, null!, new OwnMessageLedger(new FakeOwnRepo(), _ => { }),
            null!, null!, null!, null!, null!, null!, null!, null!,
            new ReplyHooks(_ => { }, () => 10088, () => false), traces);
        var identity = new BotIdentity();
        var lifetime = new BotLifetime();
        using var stickers = new StickerService(null!, brain, source, box, _ => { });
        var scheduler = new BotScheduler(box, source, null!, null!, pipeline, stickers, ui,
            new BotSchedulerHooks(_ => { }, () => false));
        var poke = new PokeUseCase(box, new PokeHooks(() => 10088, (_, _) => true, _ => null, (_, _) => { }, (_, _) => { }, _ => { }, _ => { }));
        using var host = new BotAgentHost(bus, brain, ui, registry, pipeline, scheduler, poke, stickers, identity, lifetime);

        host.Start();
        bus.Emit(new ConnectionStateEvent(identityAdapter.Context, Clock.UtcNow, true));
        for (var i = 0; i < 80 && identity.SelfId != 10088; i++)
            await Task.Delay(50);
        check(identity.SelfId == 10088 && brainCalls.BotIdentity == "10088",
            "BotAgentHost resolves self identity via IPlatformSelfIdentityProvider without OneBotGateway cast");

        var sent = await host.SendAsBotAsync("group:10001", "面板代发合成测试");
        check(sent && identityAdapter.SentTexts.Contains("面板代发合成测试"),
            "BotAgentHost.SendAsBotAsync routes through IPlatformEventBus and IPlatformMessenger");
    }

    private static async Task<int> RunPackagesChildAsync()
    {
        ClearInheritedEnvironment();
        var root = Path.Combine(Path.GetTempPath(), "botagent-stage5a-pkg-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("BOTAGENT_DATA_DIR", root);
        Environment.SetEnvironmentVariable("QQCHAT_DATA_DIR", root);
        Environment.SetEnvironmentVariable("BOTAGENT_FILE_LOG", "0");
        Environment.SetEnvironmentVariable("QQCHAT_FILE_LOG", "0");

        var passed = 0;
        void Check(bool cond, string label)
        {
            if (!cond) throw new InvalidOperationException("stage5a_packages:" + label);
            passed++;
            Console.WriteLine("PASS " + label);
        }

        IAsyncDisposable? control = null;
        IAsyncDisposable? graph = null;
        try
        {
            ClockBindings.InitializePlatforms();
            ClockBindings.InitializeEngine();
            ClockBindings.InitializeModel();
            ClockBindings.InitializeStorage();
            AppDatabase.Initialize();

            var settings = new AppSettings
            {
                ApiKey = "synthetic-model-key",
                ApiKeyOverride = "synthetic-model-key",
                Model = "example-model",
                ModelBaseUrl = "http://127.0.0.1:18999/v1",
                HealthPort = 0,
                HealthReportEnabled = false,
                EnableVoice = false,
                VerboseLog = false,
                LocalChannelIds = "10001",
                PlatformPolicies =
                [
                    new PlatformPolicySettings { PlatformId = PlatformId.Local, AccountScope = AccountScope.Legacy, Enabled = true, ChatEnabled = true, GroupWhitelist = "10001", PrivateWhitelist = "10001" }
                ],
                PlatformSwitchSchemaVersion = 1,
            };

            var rootAssembly = typeof(BotAgentHost).Assembly;
            var compositionRootType = rootAssembly.GetType("BotAgent.Host.CompositionRoot")!;
            var controlType = compositionRootType.GetNestedType("ControlGraph", BindingFlags.NonPublic)!;
            var buildControl = compositionRootType.GetMethod("BuildControl", BindingFlags.Static | BindingFlags.NonPublic)!;
            var buildBusiness = compositionRootType.GetMethod("BuildBusinessAsync", BindingFlags.Static | BindingFlags.NonPublic)!;

            var controlTaskOrObj = buildControl.Invoke(null, [settings, new AllowAllManagedAuthorization()]);
            control = (IAsyncDisposable)controlTaskOrObj!;
            var buildTask = (Task)buildBusiness.Invoke(null, [control])!;
            await buildTask;
            graph = (IAsyncDisposable)buildTask.GetType().GetProperty("Result")!.GetValue(buildTask)!;

            var assemblyProp = controlType.GetField("Assembly", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var assemblyObj = assemblyProp.GetValue(control)!;
            var pluginRuntime = (IAsyncDisposable)assemblyObj.GetType().GetProperty("PluginRuntime")!.GetValue(assemblyObj)!;
            var registry = (PluginManager)pluginRuntime.GetType().GetProperty("Registry", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pluginRuntime)!;
            var startMethod = pluginRuntime.GetType().GetMethod("StartAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)startMethod.Invoke(pluginRuntime, [CancellationToken.None])!;

            var pkgIds = new[] { "system.platform-qq-private", "system.platform-qq-official", "system.platform-feishu", "system.platform-local" };
            var contributions = new List<IPlatformDriverContribution>();
            foreach (var id in pkgIds)
            {
                Check(registry.TryGetContribution<IPlatformDriverContribution>(id, out var contrib) && contrib is not null,
                    $"adopted package {id} exposes IPlatformDriverContribution");
                Check(contrib!.SupportsMultiInstance && contrib.RequiresExclusiveConnection,
                    $"{id} declares SupportsMultiInstance & RequiresExclusiveConnection");
                contributions.Add(contrib);
            }

            // Multi-instance host builder check via real plugin contributions and custom IPlatformDriverConfigSource
            var localSettings = new AppSettings
            {
                LocalChannelIds = "10001",
                DeclaredPlatformDrivers = ImmutableArray.Create(
                    new DriverKey(PlatformId.QqPrivate, AccountScope.Legacy, ""),
                    new DriverKey(PlatformId.Local, AccountScope.Legacy, "local-a"),
                    new DriverKey(PlatformId.Local, AccountScope.Legacy, "local-b"),
                    new DriverKey(PlatformId.Feishu, AccountScope.Default, "feishu-no-cred")),
                RuntimePlatformPolicies = ImmutableArray.Create(
                    new PlatformPolicyEntry(new PolicyTarget.Instance(new DriverKey(PlatformId.Local, AccountScope.Legacy, "local-a")),
                        new(ToggleRule.Enabled, ToggleRule.Enabled, ListRule.Explicit("10001"), ListRule.Explicit("10001"),
                            new(ActionRuleKind.Explicit, ImmutableArray<ActionId>.Empty), ImmutableArray<FeatureOverride>.Empty)),
                    new PlatformPolicyEntry(new PolicyTarget.Instance(new DriverKey(PlatformId.Local, AccountScope.Legacy, "local-b")),
                        new(ToggleRule.Enabled, ToggleRule.Enabled, ListRule.Explicit("10002"), ListRule.Explicit("10002"),
                            new(ActionRuleKind.Explicit, ImmutableArray<ActionId>.Empty), ImmutableArray<FeatureOverride>.Empty)),
                    new PlatformPolicyEntry(new PolicyTarget.Instance(new DriverKey(PlatformId.Feishu, AccountScope.Default, "feishu-no-cred")),
                        new(ToggleRule.Enabled, ToggleRule.Enabled, ListRule.Explicit("10001"), ListRule.Explicit("10001"),
                            new(ActionRuleKind.Explicit, ImmutableArray<ActionId>.Empty), ImmutableArray<FeatureOverride>.Empty)))
            };
            var localBox = new SettingsBox(localSettings);
            var riskBackoff = new ProtocolRiskBackoff(_ => { });
            var multiFactory = new PlatformRuntimeFactory(
                localSettings,
                localBox,
                riskBackoff,
                inboundDedup: null,
                _ => throw new InvalidOperationException("no network needed"),
                _ => throw new InvalidOperationException("no snapshot needed"),
                _ => Array.Empty<string>(),
                _ => null,
                (_, _) => { },
                root);
            var services = new TwoServiceProvider(multiFactory, multiFactory);
            var hostBuild = PlatformDriverHostBuilder.Build(contributions, services);
            Check(hostBuild.Bindings.Count(b => b.PlatformId == PlatformId.Local) == 2
                && hostBuild.Registry.GetAdapter(new PlatformContext(PlatformId.Local, AccountScope.Legacy, "local-a")) is not null
                && hostBuild.Registry.GetAdapter(new PlatformContext(PlatformId.Local, AccountScope.Legacy, "local-b")) is not null,
                "PlatformDriverHostBuilder creates multiple distinct instances from real system.platform-local contribution");
            Check(hostBuild.Bindings.All(b => b.PlatformId != PlatformId.Feishu),
                "feishu package contribution fails closed when credentials are absent");
            var localContrib = contributions.Single(c => c.Descriptor.PlatformId == PlatformId.Local);
            Check(!localContrib.AllowsTarget("10001", new HashSet<string>()) && localContrib.AllowsTarget("10001", new HashSet<string> { "10001" }),
                "local driver AllowsTarget fails closed on empty allowlist");

            foreach (var b in hostBuild.Bindings)
                await b.DisposeAsync();

            Console.WriteLine($"{SuccessMarker} passed={passed}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"STAGE5A_PACKAGES failed=1 passed={passed} type={ex.GetType().Name} detail={ex.Message}");
            return 1;
        }
        finally
        {
            if (graph is not null)
                try { await graph.DisposeAsync(); } catch { }
            if (control is not null)
                try { await control.DisposeAsync(); } catch { }
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void ClearInheritedEnvironment()
    {
        foreach (var name in Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(name =>
            new[] { "BOTAGENT_", "QQCHAT_", "OPENAI_", "FEISHU_", "MINIMAX_", "TTS_" }
                .Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))).ToArray())
            Environment.SetEnvironmentVariable(name, null);
    }

    private sealed class AllowAllManagedAuthorization : BotAgent.Domain.Management.IManagedAuthorization
    {
        public ValueTask<bool> IsAllowedAsync(BotAgent.Domain.Management.ManagedAuthorizationRequest request, CancellationToken ct = default)
            => ValueTask.FromResult(true);
    }

    private sealed class TwoServiceProvider(IPlatformDriverConfigSource cfg, IPlatformRuntimeFactory factory) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(IPlatformDriverConfigSource) ? cfg
                : serviceType == typeof(IPlatformRuntimeFactory) ? factory
                : null;
    }

    private sealed class FixedPolicyResolver(EffectivePlatformPolicy policy) : IPlatformPolicyResolver
    {
        public EffectivePlatformPolicy Resolve(PlatformContext context) => policy;
        public EffectivePlatformPolicy ResolveForChannel(string? channel) => policy;
        public bool IsChatEnabled(string? channel) => policy.Enabled && policy.ChatEnabled;
    }

    private sealed class FakeConversationRepository : IConversationRepository
    {
        public List<ConversationRecord> LoadAsync() => [];
        public void RequestSave(IEnumerable<ConversationRecord> records) { }
        public void DeleteConversation(string sourceKey) { }
        public void AppendArchive(string sourceKey, IReadOnlyList<ChatMessage> evicted) { }
        public List<ArchivedMessage> ReadArchive(string sourceKey, int limit) => [];
        public long ArchiveCount(string sourceKey) => 0;
        public void DeleteMessages(string sourceKey) { }
    }

    private sealed class FakeOwnRepo : IOwnMessageRepository
    {
        public int MaxEntries => 200;
        public int Upserts { get; private set; }
        public List<OwnMessage> LoadRecent(int max) => [];
        public void Upsert(long id, string text, DateTimeOffset at) { }
        public void Upsert(MessageRef messageRef, string text, DateTimeOffset at) => Upserts++;
        public void PruneTo(int max) { }
    }

    private sealed class RecordingAuditChain(List<string> log) : IAuditChain
    {
        public List<AuditEvent> Events { get; } = [];
        public void Append(AuditEvent auditEvent)
        {
            Events.Add(auditEvent);
            log.Add("audit:" + auditEvent.EventType);
        }
        public AuditVerification Verify() => new(true, null, null, Events.Count);
    }

    private sealed class RecordingObserver(List<string> log) : IPlatformOutboundObserver
    {
        public bool ThrowOnRecord { get; set; }
        public void RecordOutboundDelivery(PlatformContext context, OutboundMessage message, DeliveryResult result, TimeSpan elapsed)
        {
            if (ThrowOnRecord) throw new InvalidOperationException("synthetic_observer_error");
            log.Add("observer:" + result.Status);
        }
    }

    private sealed class RecordingMessenger(List<string> log) : IPlatformMessenger
    {
        public DeliveryResult? NextResult { get; set; }
        public PlatformContext Context { get; } = new(PlatformId.QqPrivate, AccountScope.Legacy);
        public PlatformCapabilities Capabilities => PlatformCapabilities.QqOneBot;

        public Task<DeliveryResult> SendAsync(PlatformContext context, OutboundMessage message, CancellationToken ct = default)
        {
            log.Add("inner:" + message.Text);
            return Task.FromResult(NextResult ?? DeliveryResult.Ok("9001"));
        }

        public Task<(string? Text, string? SenderId)> GetQuotedMessageAsync(MessageRef messageRef, CancellationToken ct = default)
            => Task.FromResult<(string?, string?)>((null, null));
    }

    private sealed class StubAdapter(PlatformContext platformContext, bool connected) : IPlatformAdapter, IPlatformMessenger
    {
        public PlatformContext Context { get; } = platformContext;
        public string DisplayName => Context.PlatformId;
        public string Tag => Context.PlatformId;
        public bool Connected { get; set; } = connected;
        public bool IsConnected => Connected;
        public PlatformCapabilities Capabilities => PlatformCapabilities.QqOneBot;
        public string? LastErrorCode => Connected ? null : "disconnected";
        public event Action<InboundMessage>? InboundReceived { add { } remove { } }
        public event Action<bool>? ConnectionChanged { add { } remove { } }
        public Task<DeliveryResult> SendAsync(PlatformContext ctx, OutboundMessage message, CancellationToken ct = default)
            => Task.FromResult(DeliveryResult.Ok("1"));
        public Task<(string? Text, string? SenderId)> GetQuotedMessageAsync(MessageRef messageRef, CancellationToken ct = default)
            => Task.FromResult<(string?, string?)>((null, null));
    }

    private sealed class FakeOneBotTransport : IOneBotTransport
    {
        public event Action<string>? OnText;
        public event Action<bool>? OnStateChanged;
        public bool IsConnected { get; private set; }
        public Task StartAsync() { IsConnected = true; OnStateChanged?.Invoke(true); return Task.CompletedTask; }
        public void Stop() { IsConnected = false; OnStateChanged?.Invoke(false); }
        public Task StopAsync(CancellationToken ct = default) { Stop(); return Task.CompletedTask; }
        public Task SendActionAsync(string action, string paramsJson, string echo, CancellationToken ct = default) => Task.CompletedTask;
        public void EmitText(string text) => OnText?.Invoke(text);
        public void Dispose() { }
    }

    private sealed class IdentityCapableStubAdapter(PlatformContext platformContext, long selfId)
        : IPlatformAdapter, IPlatformMessenger, IPlatformSelfIdentityProvider
    {
        public List<string> SentTexts { get; } = [];
        public PlatformContext Context { get; } = platformContext;
        public string DisplayName => "QQ私域";
        public string Tag => "私域";
        public bool IsConnected => true;
        public PlatformCapabilities Capabilities => PlatformCapabilities.QqOneBot;
        public string? LastErrorCode => null;
        public long SelfIdHint { get; set; }
        public event Action<InboundMessage>? InboundReceived { add { } remove { } }
        public event Action<bool>? ConnectionChanged { add { } remove { } }
        public Task<long?> GetSelfIdAsync(CancellationToken ct = default) => Task.FromResult<long?>(selfId);
        public Task<bool?> CheckAccountOnlineAsync(CancellationToken ct = default) => Task.FromResult<bool?>(true);
        public Task<DeliveryResult> SendAsync(PlatformContext ctx, OutboundMessage message, CancellationToken ct = default)
        {
            SentTexts.Add(message.Text);
            return Task.FromResult(DeliveryResult.Ok("9100"));
        }
        public Task<(string? Text, string? SenderId)> GetQuotedMessageAsync(MessageRef messageRef, CancellationToken ct = default)
            => Task.FromResult<(string?, string?)>((null, null));
    }

    private sealed class StubEventBus : IPlatformEventBus
    {
        public List<IPlatformAdapter> Adapters { get; } = [];
        public List<IPlatformMessenger> Messengers { get; } = [];
        public event Action<PlatformEvent>? EventReceived;
        public IPlatformRegistry Registry => new PlatformRegistry(Adapters, Messengers);
        public IPlatformMessenger? ResolveMessenger(ConversationId conversation)
            => Messengers.FirstOrDefault(m => PlatformId.Normalize(m.Context.PlatformId) == PlatformId.Normalize(conversation.PlatformId));
        public void Emit(PlatformEvent evt) => EventReceived?.Invoke(evt);
    }

    private sealed class SyntheticEventSource : IQqChatSource
    {
        public bool IsConnected => true;
        public event Action<QqChatMessage>? MessageReceived { add { } remove { } }
        public event Action<QqPokeEvent>? Poked { add { } remove { } }
        public event Action<QqRecallEvent>? MessageRecalled { add { } remove { } }
        public event Action<bool>? ConnectionChanged { add { } remove { } }
        public Task<SendResult> SendTextAsync(bool isGroup, long targetId, string text, CancellationToken ct = default,
            long? replyToMessageId = null, bool directAddress = false) => Task.FromResult(new SendResult(true, 1));
        public Task<(string? Text, long SenderId)> GetMessageInfoAsync(long messageId, CancellationToken ct = default)
            => Task.FromResult<(string?, long)>((null, 0));
        public Task<bool> SendImageAsync(bool isGroup, long targetId, byte[] data, CancellationToken ct = default, long? replyToMessageId = null)
            => Task.FromResult(true);
        public Task<string?> GetGroupNameAsync(long groupId, CancellationToken ct = default) => Task.FromResult<string?>("群");
    }

    private class CountingModelProxy : DispatchProxy
    {
        public int Calls { get; private set; }
        public string? BotIdentity { get; set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "set_BotIdentity")
            {
                BotIdentity = args?[0] as string;
                return null;
            }
            if (targetMethod?.Name == "get_BotIdentity")
                return BotIdentity;
            Calls++;
            return null;
        }
    }
}
