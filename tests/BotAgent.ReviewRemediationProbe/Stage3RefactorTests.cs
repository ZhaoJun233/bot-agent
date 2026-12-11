using System.Collections.Concurrent;
using System.Reflection;
using BotAgent.Adapters.Panel;
using BotAgent.Adapters.Persistence;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Memory;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Ops;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Qq;
using BotAgent.Domain.Reply;
using BotAgent.Services;
using BotAgent.Services.Conversations;
using BotAgent.Services.Memory;
using BotAgent.Services.OneBot;
using BotAgent.Services.Ops;
using BotAgent.Services.Qq;
using BotAgent.Services.Reply;

namespace BotAgent.ReviewRemediationProbe;

/// <summary>
/// Stage 3 (ADR-0008) additive behavioral probes covering:
/// 1) Incremental SQLite persistence, negative-Seq history merge, failure retention, and WAL PRAGMA caps;
/// 2) OneBot Q5 bounded Channel(512, DropOldest) drop counter, echo fast-path, and StopAndDrain/restart;
/// 3) TurnTraceStore off-lock Channel(256, DropOldest) + FlushAsync and TraceArchiveStore Snapshot LIMIT 2000;
/// 4) WebUiServer SSE backpressure caps (32 clients, 64-frame DropWrite eviction, write timeout);
/// 5) HostedShutdownCoordinator 6-phase reverse topological shutdown and exception aggregation;
/// 6) Immutable TurnExecutionContext consolidation, isolation, ForBackground stripping, and idempotent restore.
/// </summary>
internal static class Stage3RefactorTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        await VerifySqliteWalAndIncrementalPersistenceAsync(check);
        await VerifyOneBotInboundChannelAndEchoFastPathAsync(check);
        await VerifyTurnTraceOffLockAndArchiveLimitAsync(check);
        await VerifySseBackpressureAndTimeoutAsync(check);
        await VerifyHostedShutdownCoordinatorAsync(check);
        await VerifyTurnExecutionContextAsync(check);
    }

    private static async Task VerifySqliteWalAndIncrementalPersistenceAsync(Action<bool, string> check)
    {
        var journalLimit = AppDatabase.Scalar<long>("PRAGMA journal_size_limit;");
        var busyTimeout = AppDatabase.Scalar<long>("PRAGMA busy_timeout;");
        check(journalLimit == 16_777_216L, $"Stage3 SQLite PRAGMA journal_size_limit == 16MiB (actual={journalLimit})");
        check(busyTimeout == 5000L, $"Stage3 SQLite PRAGMA busy_timeout == 5000ms (actual={busyTimeout})");

        AppDatabase.CheckpointWal(truncate: false);
        AppDatabase.CheckpointWal(truncate: true);
        check(true, "Stage3 AppDatabase.CheckpointWal passive and truncate complete cleanly");

        // 1. Real SQLite incremental persistence across Append, MergeHistoryAtTop (negative seq),
        //    RewriteText, MarkRecalled, Rename, ClearMessages, and Delete.
        var store = new ConversationStore();
        var box = new SettingsBox(new AppSettings());
        var source = new StubQqSource();
        var registry = new ConversationRegistry(store, box, source, _ => true, _ => { });

        var groupMsg = new InboundChatMessage(
            MessageId: 9001,
            IsGroup: true,
            UserId: 20001,
            GroupId: 10001,
            SenderName: "群友A",
            Text: "stage3-first",
            Time: DateTimeOffset.UtcNow,
            MentionedSelf: false);
        var conv = registry.GetOrCreate(groupMsg)!;
        var msg1 = new ChatMessage
        {
            Role = MessageRole.Peer,
            SenderName = "群友A",
            SenderId = 20001,
            Text = "stage3-first",
            Timestamp = DateTimeOffset.UtcNow,
            QqMessageId = 9001,
        };
        conv.Append(msg1);
        await registry.FlushAsync();

        var merged = conv.MergeHistoryAtTop(new[]
        {
            new ChatMessage
            {
                Role = MessageRole.Peer,
                SenderName = "群友A",
                SenderId = 20001,
                Text = "stage3-history-neg",
                Timestamp = DateTimeOffset.UtcNow.AddMinutes(-3),
                QqMessageId = 8998,
            },
            new ChatMessage
            {
                Role = MessageRole.Peer,
                SenderName = "群友A",
                SenderId = 20001,
                Text = "stage3-history-zero",
                Timestamp = DateTimeOffset.UtcNow.AddMinutes(-2),
                QqMessageId = 8999,
            }
        });
        check(merged == 2 && conv.Messages.Any(m => m.Seq < 0 && m.Text == "stage3-history-neg"),
            "Stage3 MergeHistoryAtTop assigns negative seq for backfilled history");
        conv.RewriteText(msg1, "stage3-rewritten");
        conv.MarkRecalled(msg1);
        await registry.FlushAsync();

        check(registry.Rename(conv.SourceKey, "阶段三测试群"), "Stage3 ConversationRegistry.Rename succeeds");

        var loaded = store.LoadAsync().Single(r => r.SourceKey == conv.SourceKey);
        check(loaded.Name == "阶段三测试群", "Stage3 Rename persisted incrementally");
        check(loaded.Messages.Any(m => m.Seq < 0 && m.Text == "stage3-history-neg"),
            "Stage3 negative-Seq backfilled message persisted incrementally to SQLite");
        var reloadedMsg1 = loaded.Messages.Single(m => m.QqMessageId == 9001);
        check(reloadedMsg1.Text == "stage3-rewritten" && reloadedMsg1.Recalled,
            "Stage3 RewriteText and MarkRecalled persisted incrementally to SQLite");

        check(registry.ClearMessages(conv.SourceKey), "Stage3 ClearMessages succeeds");
        var afterClear = store.LoadAsync().Single(r => r.SourceKey == conv.SourceKey);
        check(afterClear.Messages.Count == 0, "Stage3 ClearMessages removes SQLite messages while keeping conversation row");

        check(registry.Delete(conv.SourceKey) is not null, "Stage3 Delete succeeds");
        check(store.LoadAsync().All(r => r.SourceKey != conv.SourceKey),
            "Stage3 Delete removes conversation row from SQLite");

        // 2. Negative / failure-retention test: failed incremental batch retains dirty state for retry.
        var faultyRepo = new FaultInjectingBatchRepo(failFirstSave: true);
        var retryRegistry = new ConversationRegistry(faultyRepo, box, source, _ => true, _ => { });
        var retryConv = retryRegistry.GetOrCreate(new InboundChatMessage(
            MessageId: 9002,
            IsGroup: true,
            UserId: 20002,
            GroupId: 10002,
            SenderName: "群友A",
            Text: "retry-msg",
            Time: DateTimeOffset.UtcNow,
            MentionedSelf: false))!;
        retryConv.Append(new ChatMessage
        {
            Role = MessageRole.Peer,
            SenderName = "群友A",
            SenderId = 20002,
            Text = "retry-msg",
            Timestamp = DateTimeOffset.UtcNow,
            QqMessageId = 9002,
        });

        // First FlushAsync fails inside SaveBatchAsync -> must propagate failure and retain dirty state.
        var firstFailed = false;
        try { await retryRegistry.FlushAsync(); }
        catch (IOException) { firstFailed = true; }
        check(firstFailed && faultyRepo.Attempts == 1 && faultyRepo.PersistedMessages.Count == 0,
            "Stage3 failed incremental batch propagates error and does not report persisted data");

        // Second FlushAsync succeeds and flushes the retained dirty message without rescheduling.
        await retryRegistry.FlushAsync();
        check(faultyRepo.Attempts == 2 && faultyRepo.PersistedMessages.Contains("retry-msg"),
            "Stage3 failed incremental batch retains dirty state and persists cleanly on retry");

        // Third FlushAsync with no new mutations must be a no-op (O(dirty) == 0).
        await retryRegistry.FlushAsync();
        check(faultyRepo.Attempts == 2,
            "Stage3 clean FlushAsync skips SaveBatchAsync when no dirty conversations exist");
    }

    private static async Task VerifyOneBotInboundChannelAndEchoFastPathAsync(Action<bool, string> check)
    {
        var platformsAsm = typeof(OneBotGateway).Assembly;
        var lifetimeType = platformsAsm.GetType("BotAgent.Services.Platforms.PlatformOperationLifetime", throwOnError: true)!;
        var clientType = platformsAsm.GetType("BotAgent.Services.OneBot.OneBotActionClient", throwOnError: true)!;
        var inboundType = platformsAsm.GetType("BotAgent.Services.OneBot.OneBotInboundEvents", throwOnError: true)!;

        var lifetime = Activator.CreateInstance(lifetimeType)!;
        using var gate = new ManualResetEventSlim(false);
        using var firstEntered = new ManualResetEventSlim(false);
        var receivedIds = new ConcurrentQueue<long>();

        var transport = new StubTransport();
        var client = Activator.CreateInstance(clientType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            new object?[] { (Func<IOneBotTransport?>)(() => transport), lifetime, (Func<bool>)(() => false), new StubQqSource() },
            null)!;

        Action<InboundChatMessage> onMessage = m =>
        {
            receivedIds.Enqueue(m.MessageId);
            firstEntered.Set();
            gate.Wait(TimeSpan.FromSeconds(5));
        };
        var inbound = Activator.CreateInstance(inboundType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            new object?[]
            {
                client,
                lifetime,
                (Func<long>)(() => 99999L),
                (Func<long>)(() => 99999L),
                onMessage,
                (Action<ChannelPokeEvent>)(_ => { }),
                (Action<ChannelRecallEvent>)(_ => { }),
                (Action<string>)(_ => { })
            },
            null)!;

        var startMethod = inboundType.GetMethod("Start")!;
        var handleMethod = inboundType.GetMethod("HandleTransportText")!;
        var stopMethod = inboundType.GetMethod("StopAndDrainAsync")!;
        var droppedProp = inboundType.GetProperty("InboundChannelDropped")!;
        var sendAsyncMethod = clientType.GetMethod("SendAsync",
            new[] { typeof(string), typeof(string), typeof(CancellationToken) })!;

        startMethod.Invoke(inbound, null);

        // Push 1st message to block consumer on gate, then overflow > 512 messages.
        for (var i = 1; i <= 540; i++)
        {
            var payload = $"{{\"post_type\":\"message\",\"message_type\":\"group\",\"group_id\":10001,\"user_id\":20001,\"message_id\":{i},\"raw_message\":\"msg-{i}\",\"message\":\"msg-{i}\",\"sender\":{{\"nickname\":\"群友A\"}}}}";
            handleMethod.Invoke(inbound, new object[] { payload });
            if (i == 1)
            {
                check(firstEntered.Wait(TimeSpan.FromSeconds(3)), "Stage3 OneBot inbound consumer starts processing first frame");
            }
        }

        var dropped = (long)droppedProp.GetValue(inbound)!;
        check(dropped > 0, $"Stage3 OneBot Q5 Channel(512, DropOldest) counts dropped bursts (dropped={dropped})");

        // While inbound consumer is STILL blocked on gate, echo RPC response must complete immediately via fast-path.
        var rpcTask = (Task<System.Text.Json.Nodes.JsonNode?>)sendAsyncMethod.Invoke(client,
            new object?[] { "get_login_info", "{}", CancellationToken.None })!;
        // Wait briefly for StubTransport to capture the generated echo id.
        var echoWaitDeadline = DateTime.UtcNow.AddSeconds(2);
        while (transport.LastEcho is null && DateTime.UtcNow < echoWaitDeadline) await Task.Delay(10);
        check(transport.LastEcho is not null, "Stage3 OneBot action request dispatched with echo");
        handleMethod.Invoke(inbound, new object[] { $"{{\"status\":\"ok\",\"retcode\":0,\"data\":{{\"user_id\":10001}},\"echo\":\"{transport.LastEcho}\"}}" });
        var completedFast = await Task.WhenAny(rpcTask, Task.Delay(TimeSpan.FromSeconds(2))) == rpcTask;
        check(completedFast && (await rpcTask)?["data"]?["user_id"]?.GetValue<long>() == 10001L,
            "Stage3 OneBot echo RPC response bypasses blocked inbound queue and resolves immediately");

        // Release gate, drain, then restart and verify fresh delivery.
        gate.Set();
        await (Task)stopMethod.Invoke(inbound, null)!;
        var countAfterStop = receivedIds.Count;
        check(countAfterStop >= 512 && countAfterStop < 540,
            $"Stage3 OneBot DropOldest drained bounded burst cleanly (delivered={countAfterStop}, dropped={dropped})");

        startMethod.Invoke(inbound, null);
        handleMethod.Invoke(inbound, new object[]
        {
            "{\"post_type\":\"message\",\"message_type\":\"group\",\"group_id\":10001,\"user_id\":20001,\"message_id\":9999,\"raw_message\":\"after-restart\",\"message\":\"after-restart\",\"sender\":{\"nickname\":\"群友A\"}}"
        });
        await (Task)stopMethod.Invoke(inbound, null)!;
        check(receivedIds.Contains(9999L), "Stage3 OneBot inbound channel supports StopAndDrainAsync + Start restart");
    }

    private static async Task VerifyTurnTraceOffLockAndArchiveLimitAsync(Action<bool, string> check)
    {
        using var blockArchive = new ManualResetEventSlim(false);
        using var firstArchived = new ManualResetEventSlim(false);
        var archivedCount = 0;
        var fakeArchive = new BlockingTraceArchive(
            onAppend: () =>
            {
                firstArchived.Set();
                blockArchive.Wait(TimeSpan.FromSeconds(5));
                Interlocked.Increment(ref archivedCount);
            });

        var now = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var traceStore = new TurnTraceStore(() => now, fakeArchive);

        // Emit > 256 error traces while archive consumer is blocked -> Complete must not stall and drops must count.
        for (var i = 0; i < 290; i++)
        {
            var key = "group:10001";
            traceStore.Begin(key);
            traceStore.Complete(key, "error");
            if (i == 0) check(firstArchived.Wait(TimeSpan.FromSeconds(3)), "Stage3 TurnTraceStore archive consumer started off-lock");
        }

        check(traceStore.ArchiveDroppedTotal > 0,
            $"Stage3 TurnTraceStore bounded Channel(256, DropOldest) counts dropped traces (dropped={traceStore.ArchiveDroppedTotal})");

        blockArchive.Set();
        await traceStore.FlushAsync();
        check(archivedCount > 0 && archivedCount + traceStore.ArchiveDroppedTotal == 290,
            $"Stage3 TurnTraceStore.FlushAsync drains queued archive items (archived={archivedCount}, dropped={traceStore.ArchiveDroppedTotal})");

        // TraceArchiveStore.Snapshot() LIMIT 2000 + ascending Durations sort check.
        var archiveStore = new TraceArchiveStore();
        var baseTime = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 2010; i++)
        {
            var dur = (2010 - i) % 500 + 10; // deliberately unsorted durations
            var t = baseTime.AddMilliseconds(i);
            archiveStore.Append(new TurnTrace(
                RunId: "stage3-run-" + i,
                ConversationKey: "group:10001",
                StartedAt: t,
                Outcome: "error",
                TotalMs: dur,
                Nodes: Array.Empty<TurnNode>(),
                PromptTokens: 1,
                CompletionTokens: 1,
                FallbackHops: 0));
        }

        var snapshot = archiveStore.Snapshot();
        var isSortedAsc = true;
        for (var i = 1; i < snapshot.Durations.Length; i++)
        {
            if (snapshot.Durations[i] < snapshot.Durations[i - 1]) { isSortedAsc = false; break; }
        }
        check(snapshot.Durations.Length == 2000 && isSortedAsc,
            $"Stage3 TraceArchiveStore.Snapshot caps rows at 2000 and sorts Durations ascending (count={snapshot.Durations.Length})");
    }

    private static async Task VerifySseBackpressureAndTimeoutAsync(Action<bool, string> check)
    {
        var serverType = typeof(WebUiServer);
        var maxClients = (int)serverType.GetField("MaxSseClients", BindingFlags.Static | BindingFlags.NonPublic)!.GetRawConstantValue()!;
        var queueCap = (int)serverType.GetField("SseClientQueueCapacity", BindingFlags.Static | BindingFlags.NonPublic)!.GetRawConstantValue()!;
        var defaultTimeout = (TimeSpan)serverType.GetField("SseWriteTimeout", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        check(maxClients == 32 && queueCap == 64 && defaultTimeout == TimeSpan.FromSeconds(5),
            $"Stage3 WebUiServer SSE limits locked (max={maxClients}, queue={queueCap}, timeout={defaultTimeout.TotalSeconds}s)");

        var sseClientType = serverType.GetNestedType("SseClient", BindingFlags.NonPublic)!;
        var internalCtor = sseClientType.GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            null,
            new[] { typeof(Stream), typeof(Func<bool>), typeof(object), typeof(TimeSpan) },
            null)!;
        var tryEnqueue = sseClientType.GetMethod("TryEnqueueEvent")!;
        var sendAsync = sseClientType.GetMethod("SendAsync")!;
        var isEvictedProp = sseClientType.GetProperty("IsEvicted")!;
        var isAuthorizedProp = sseClientType.GetProperty("IsAuthorized")!;

        // 1. 64-frame queue overflow -> DropWrite triggers eviction + client disposal.
        using (var ms = new MemoryStream())
        {
            using var client = (IDisposable)internalCtor.Invoke(new object[] { ms, (Func<bool>)(() => true), new object(), TimeSpan.FromSeconds(5) });
            var accepted = 0;
            for (var i = 0; i < 64; i++)
            {
                if ((bool)tryEnqueue.Invoke(client, new object[] { "msg", "{\"n\":" + i + "}" })!) accepted++;
            }
            var accepted65 = (bool)tryEnqueue.Invoke(client, new object[] { "msg", "{\"n\":65}" })!;
            var evicted = (bool)isEvictedProp.GetValue(client)!;
            var stillAuthorized = (bool)isAuthorizedProp.GetValue(client)!;
            check(accepted == 64 && !accepted65 && evicted && !stillAuthorized,
                $"Stage3 SseClient evicts and disposes slow client on 65th frame (accepted={accepted}, evicted={evicted})");
        }

        // 2. Write timeout -> throws TimeoutException("sse_write_timeout") and disposes client.
        using (var hangingStream = new HangingWriteStream())
        {
            using var client = (IDisposable)internalCtor.Invoke(new object[] { hangingStream, (Func<bool>)(() => true), new object(), TimeSpan.FromMilliseconds(120) });
            TimeoutException? caught = null;
            try
            {
                await (Task)sendAsync.Invoke(client, new object[] { "msg", "{}" })!;
            }
            catch (TimeoutException ex)
            {
                caught = ex;
            }
            var stillAuthorized = (bool)isAuthorizedProp.GetValue(client)!;
            check(caught is not null && caught.Message == "sse_write_timeout" && !stillAuthorized,
                "Stage3 SseClient write timeout throws TimeoutException('sse_write_timeout') and closes connection");
        }
    }

    private static async Task VerifyHostedShutdownCoordinatorAsync(Action<bool, string> check)
    {
        var coordinatorType = typeof(WebUiServer).Assembly.GetType("BotAgent.Host.HostedShutdownCoordinator", throwOnError: true)!;
        var delegateType = typeof(WebUiServer).Assembly.GetType("BotAgent.Host.DelegateHostedComponent", throwOnError: true)!;
        var syncFactory = delegateType.GetMethod("Sync", BindingFlags.Static | BindingFlags.Public)!;
        var stopAll = coordinatorType.GetMethod("StopAllAsync", BindingFlags.Static | BindingFlags.Public)!;

        // 1. Out-of-order registration -> strict ascending ShutdownOrder (100 -> 600).
        var order = new List<int>();
        IHostedComponent Make(string name, int phase, Action action)
            => (IHostedComponent)syncFactory.Invoke(null, new object[] { name, phase, action })!;

        var components = new[]
        {
            Make("db", HostedShutdownOrder.DatabaseShutdown, () => order.Add(600)),
            Make("web", HostedShutdownOrder.WebSurface, () => order.Add(100)),
            Make("flush", HostedShutdownOrder.PersistenceFlush, () => order.Add(500)),
            Make("ingress", HostedShutdownOrder.InboundIngress, () => order.Add(200)),
            Make("plugins", HostedShutdownOrder.AgentAndPlugins, () => order.Add(400)),
            Make("workers", HostedShutdownOrder.BackgroundWorkers, () => order.Add(300)),
        };

        await (Task)stopAll.Invoke(null, new object[] { components, "host_shutdown_incomplete", CancellationToken.None })!;
        check(order.SequenceEqual(new[] { 100, 200, 300, 400, 500, 600 }),
            "Stage3 HostedShutdownCoordinator executes all 6 phases in strict ascending reverse-topology order");

        // 2. Negative / isolation: failures in phase 200 and 400 do not block 300/500/600 and aggregate cleanly.
        var executed = new List<int>();
        var failingComponents = new[]
        {
            Make("web", HostedShutdownOrder.WebSurface, () => executed.Add(100)),
            Make("ingress-fail", HostedShutdownOrder.InboundIngress, () => { executed.Add(200); throw new InvalidOperationException("ingress_boom"); }),
            Make("workers", HostedShutdownOrder.BackgroundWorkers, () => executed.Add(300)),
            Make("plugins-fail", HostedShutdownOrder.AgentAndPlugins, () => { executed.Add(400); throw new IOException("plugins_boom"); }),
            Make("flush", HostedShutdownOrder.PersistenceFlush, () => executed.Add(500)),
            Make("db", HostedShutdownOrder.DatabaseShutdown, () => executed.Add(600)),
        };

        AggregateException? agg = null;
        try
        {
            await (Task)stopAll.Invoke(null, new object[] { failingComponents, "host_shutdown_incomplete", CancellationToken.None })!;
        }
        catch (AggregateException ex)
        {
            agg = ex;
        }
        check(executed.SequenceEqual(new[] { 100, 200, 300, 400, 500, 600 })
            && agg is not null
            && agg.Message.Contains("host_shutdown_incomplete", StringComparison.Ordinal)
            && agg.InnerExceptions.Count == 2,
            "Stage3 HostedShutdownCoordinator isolates component failures and aggregates all into host_shutdown_incomplete");
    }

    private static async Task VerifyTurnExecutionContextAsync(Action<bool, string> check)
    {
        check(TurnExecutionContext.Current is null && PlatformSourceExecution.Current is null && MemoryUseScope.Capture() is null,
            "Stage3 TurnExecutionContext starts null outside any active turn");

        var convId = new ConversationId(PlatformId.QqPrivate, AccountScope.Legacy, ConversationKind.GroupChat, "10001");
        var driver = new DriverKey(PlatformId.QqPrivate, AccountScope.Legacy, "default");
        var sender = new ParticipantId(PlatformId.QqPrivate, AccountScope.Legacy, "20001");
        var msgRef = new MessageRef(convId, "9001");
        var origin = new PlatformMessageOrigin(driver, msgRef);
        var lease = new PlatformSourceLease(new StubSourceOwner(), new StubQqSource(), origin, CancellationToken.None, () => true);
        var envelope = new PlatformInboundEnvelope(origin, new InboundMessage(msgRef, sender, "群友A", "hello", DateTimeOffset.UtcNow), isReliableIdentity: true);
        var trace = new TurnTrace("stage3-run", "group:10001", DateTimeOffset.UtcNow, "done", 12, Array.Empty<TurnNode>(), 1, 1, 0);
        using var cts = new CancellationTokenSource();

        using (var outerMem = MemoryUseScope.Begin())
        using (var turnScope = TurnExecutionContext.Enter(new TurnExecutionContext(
            SourceLease: lease,
            InboundEnvelope: envelope,
            MemoryScope: outerMem,
            ConversationId: convId,
            CancellationToken: cts.Token,
            Trace: trace)))
        {
            var cur = TurnExecutionContext.Current;
            check(cur is not null
                && ReferenceEquals(cur.SourceLease, lease)
                && ReferenceEquals(cur.InboundEnvelope, envelope)
                && ReferenceEquals(cur.MemoryScope, outerMem)
                && cur.ConversationId == convId
                && cur.CancellationToken == cts.Token
                && ReferenceEquals(cur.Trace, trace)
                && ReferenceEquals(PlatformSourceExecution.Current, lease)
                && ReferenceEquals(MemoryUseScope.Capture(), outerMem),
                "Stage3 TurnExecutionContext consolidates all 6 turn properties and backs legacy facades");

            // Child async task mutating ambient slots must NOT leak back to parent context (immutability).
            var childObserved = await Task.Run(() =>
            {
                using var dest = MemoryUseScope.EnterDestination(driver, convId);
                using var cmd = MemoryUseScope.EnterCommandResponse();
                using var delivery = ReplyDeliveryExecution.Enter(lease, msgRef);
                return TurnExecutionContext.Current is { } c
                    && c.IsCommandResponse
                    && c.OutboundDestination == new MemoryOutboundDestination(driver, convId)
                    && ReferenceEquals(c.DeliveryBinding?.Source, lease);
            });
            check(childObserved
                && !MemoryUseScope.IsCommandResponse
                && TurnExecutionContext.Current?.OutboundDestination is null
                && ReplyDeliveryExecution.Current is null,
                "Stage3 TurnExecutionContext is immutable across async Task.Run boundaries");

            // ForBackground strips transient DeliveryBinding / OutboundDestination / IsCommandResponse / MemoryTurn (Fail-Closed).
            using (MemoryUseScope.EnterDestination(driver, convId))
            using (MemoryUseScope.EnterCommandResponse())
            using (ReplyDeliveryExecution.Enter(lease, msgRef))
            {
                using var bgCts = new CancellationTokenSource();
                var bg = TurnExecutionContext.ForBackground(TurnExecutionContext.Capture(), bgCts.Token);
                check(ReferenceEquals(bg.SourceLease, lease)
                    && ReferenceEquals(bg.MemoryScope, outerMem)
                    && ReferenceEquals(bg.InboundEnvelope, envelope)
                    && bg.ConversationId == convId
                    && bg.CancellationToken == bgCts.Token
                    && bg.DeliveryBinding is null
                    && bg.OutboundDestination is null
                    && !bg.IsCommandResponse
                    && bg.MemoryTurn is null,
                    "Stage3 TurnExecutionContext.ForBackground retains core turn state and strips transient send/trigger bindings");
            }

            // Idempotent double Dispose on slot restore must not clobber outer scope.
            var cmdRestore = MemoryUseScope.EnterCommandResponse();
            cmdRestore.Dispose();
            cmdRestore.Dispose();
            check(ReferenceEquals(PlatformSourceExecution.Current, lease) && !MemoryUseScope.IsCommandResponse,
                "Stage3 TurnExecutionContext slot restore is idempotent on double Dispose");
        }

        check(TurnExecutionContext.Current is null && PlatformSourceExecution.Current is null && MemoryUseScope.Capture() is null,
            "Stage3 TurnExecutionContext restores cleanly to null after turn disposal");
    }

    private sealed class FaultInjectingBatchRepo(bool failFirstSave) : IConversationRepository, IConversationBatchRepository
    {
        private bool _failNext = failFirstSave;
        public int Attempts { get; private set; }
        public List<string> PersistedMessages { get; } = new();

        public List<ConversationRecord> LoadAsync() => new();
        public void RequestSave(IEnumerable<ConversationRecord> records) => throw new InvalidOperationException("unexpected_legacy_save");
        public void DeleteConversation(string sourceKey) { }
        public void AppendArchive(string sourceKey, IReadOnlyList<ChatMessage> evicted) { }
        public List<ArchivedMessage> ReadArchive(string sourceKey, int limit) => new();
        public long ArchiveCount(string sourceKey) => 0;
        public void DeleteMessages(string sourceKey) { }

        public Task SaveBatchAsync(ConversationDirtyBatch batch, CancellationToken ct = default)
        {
            SaveBatch(batch);
            return Task.CompletedTask;
        }

        public void SaveBatch(ConversationDirtyBatch batch)
        {
            Attempts++;
            if (_failNext)
            {
                _failNext = false;
                throw new IOException("injected_sqlite_transient_failure");
            }
            foreach (var rec in batch.Upserts)
                foreach (var msg in rec.Messages)
                    PersistedMessages.Add(msg.Text);
        }
    }

    private sealed class StubTransport : IOneBotTransport
    {
        public string? LastEcho { get; private set; }
        public bool IsConnected => true;
        public event Action<string>? OnText { add { } remove { } }
        public event Action<bool>? OnStateChanged { add { } remove { } }
        public Task StartAsync() => Task.CompletedTask;
        public void Stop() { }
        public Task SendActionAsync(string action, string paramsJson, string echo, CancellationToken ct = default)
        {
            LastEcho = echo;
            return Task.CompletedTask;
        }
        public void Dispose() { }
    }

    private sealed class BlockingTraceArchive(Action onAppend) : ITraceArchive
    {
        public void Append(TurnTrace trace) => onAppend();
        public TraceArchiveSummary Snapshot() => new(0, Array.Empty<int>(), 0, 0);
    }

    private sealed class HangingWriteStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) { }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }

    private sealed class StubSourceOwner : IPlatformSourceOwner
    {
        public string? ConversationKey(InboundChatMessage message, Func<string, bool> exists) => "group:10001";
    }

    private sealed class StubQqSource : IChatChannelSource
    {
        public bool IsConnected => true;
        public event Action<InboundChatMessage>? MessageReceived { add { } remove { } }
        public event Action<ChannelPokeEvent>? Poked { add { } remove { } }
        public event Action<ChannelRecallEvent>? MessageRecalled { add { } remove { } }
        public event Action<bool>? ConnectionChanged { add { } remove { } }
        public Task<SendResult> SendTextAsync(bool isGroup, long targetId, string text, CancellationToken ct = default,
            long? replyToMessageId = null, bool directAddress = false) => Task.FromResult(new SendResult(true));
        public Task<(string? Text, long SenderId)> GetMessageInfoAsync(long messageId, CancellationToken ct = default)
            => Task.FromResult<(string?, long)>((null, 0));
        public Task<bool> SendImageAsync(bool isGroup, long targetId, byte[] data, CancellationToken ct = default, long? replyToMessageId = null)
            => Task.FromResult(false);
        public Task<string?> GetGroupNameAsync(long groupId, CancellationToken ct = default) => Task.FromResult<string?>(null);
    }
}
