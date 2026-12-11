extern alias StorageModule;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BotAgent.Adapters.Panel;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Mcp;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Profiles;
using BotAgent.Domain.Qq;
using BotAgent.Mcp;
using BotAgent.Model;
using BotAgent.Model.Net;
using BotAgent.Packages.HealthReporting;
using BotAgent.Services;
using BotAgent.Services.Conversations;
using BotAgent.Services.Links;
using BotAgent.Services.OneBot;
using BotAgent.Services.Ops;
using BotAgent.Services.Panel;
using BotAgent.Services.Participation;
using BotAgent.Services.Permissions;
using BotAgent.Services.Platforms;
using BotAgent.Services.Poke;
using BotAgent.Services.Qq;
using BotAgent.Services.Reply;
using BotAgent.Services.Voice;

namespace BotAgent.ReviewRemediationProbe;

internal static class Stage4Batch4BTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        await RunImageDownloaderBackoffPruneTestsAsync(check);
        RunReplyPacingPruneTests(check);
        await RunReplyInboundMediaAndGenerationTestsAsync(check);
        await RunLogRotationOffLockTestsAsync(check);
        RunAudioCacheQuotaTests(check);
        await RunMemberRolePendingTestsAsync(check);
        RunConversationRegistryLockReleaseTests(check);
        await RunMcpConnectTimeoutTestsAsync(check);
        await RunOneBotForwardJsonEscapeTestsAsync(check);
        await RunHttpTransportReuseTestsAsync(check);
        RunWebUiServerCsrfMethodTests(check);
        await RunHealthReportCoordinatorTestsAsync(check);
    }

    private static async Task RunImageDownloaderBackoffPruneTestsAsync(Action<bool, string> check)
    {
        var calls = 0;
        var status = HttpStatusCode.NotFound;
        var validPng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 };
        var http = new SyntheticImgHttp(() =>
        {
            Interlocked.Increment(ref calls);
            return status == HttpStatusCode.OK
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(validPng) }
                : new HttpResponseMessage(status);
        });
        var downloader = new ImageDownloader(http) { AllowPrivateHosts = true };

        for (var i = 0; i < 540; i++)
        {
            var bytes = await downloader.DownloadBytesAsync($"http://127.0.0.1/img-{i}.png", CancellationToken.None);
            if (bytes is not null) break;
        }

        check(downloader.FailedBackoffCount <= 512 && downloader.FailedBackoffCount > 0,
            $"stage4b image backoff cap: count={downloader.FailedBackoffCount} bounded <= 512 after 540 failures");

        // Age entries past backoff window to verify expired keys are removed on read and swept on write.
        var failedDict = (Dictionary<string, DateTimeOffset>)typeof(ImageDownloader)
            .GetField("_failedUntil", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(downloader)!;
        var past = ModelClock.Current.Now.AddMinutes(-15);
        foreach (var key in failedDict.Keys.ToArray())
        {
            failedDict[key] = past;
        }

        status = HttpStatusCode.OK;
        var callsBefore = calls;
        var recovered = await downloader.DownloadBytesAsync("http://127.0.0.1/img-539.png", CancellationToken.None);
        check(recovered is { Data.Length: > 0 } && calls == callsBefore + 1,
            "stage4b image backoff expiry: expired entry removed on read and re-fetch succeeds");

        // Trigger overflow write (>512) after expiry to prove expired entries are purged in one sweep.
        failedDict["http://127.0.0.1/extra-expired-a.png"] = past;
        failedDict["http://127.0.0.1/extra-expired-b.png"] = past;
        status = HttpStatusCode.NotFound;
        _ = await downloader.DownloadBytesAsync("http://127.0.0.1/img-after-expiry.png", CancellationToken.None);
        check(downloader.FailedBackoffCount == 1,
            $"stage4b image backoff sweep: expired entries pruned on overflow write (remaining={downloader.FailedBackoffCount})");
    }

    private static void RunReplyPacingPruneTests(Action<bool, string> check)
    {
        var now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        using var coordinator = new ReplyPacingCoordinator(() => now, () => 0);
        var opts = new ReplyPacingOptions(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), 100, TimeSpan.FromSeconds(30));

        // Create 530 completed idle conversations.
        for (var i = 0; i < 530; i++)
        {
            var obs = coordinator.Observe($"group:{10000 + i}", 20001, 1, null, isExplicit: true, isGroup: true, opts);
            if (obs.Turn is not null)
            {
                coordinator.Complete(obs.Turn, fullChatSend: false);
            }
            now = now.AddMilliseconds(5);
        }

        // One active conversation and one cooldown conversation must NOT be evicted.
        var activeObs = coordinator.Observe("group:99901", 20001, 1, null, isExplicit: true, isGroup: true, opts);
        var coolObs = coordinator.Observe("group:99902", 20001, 1, null, isExplicit: true, isGroup: true, opts);
        now = now.AddSeconds(2);
        var began = coordinator.TryBegin(coolObs.Turn!, out var coolGen);
        var sentCommit = began && coordinator.TryCommitFirstSend(coolGen!).Kind == ReplyPacingDecisionKind.Ready;
        if (sentCommit)
        {
            coordinator.Complete(coolObs.Turn!, fullChatSend: true); // sets 30s cooldown
        }

        // Capacity prune at now + 5s: keeps <= 512 + protected active/cooldown conversations.
        var capRemoved = coordinator.PruneIdle(now.AddSeconds(5), TimeSpan.FromHours(6), maxConversations: 512);
        check(capRemoved >= 18 && coordinator.TrackedConversationCount <= 512,
            $"stage4b pacing PruneIdle capacity: evicted={capRemoved}, remaining={coordinator.TrackedConversationCount}");
        check(coordinator.ActiveTurns("group:99901").Count == 1,
            "stage4b pacing PruneIdle protection: active conversation retained");

        // Cooldown conversation is still protected while now < CooldownUntil.
        var coolDenied = coordinator.Observe("group:99902", 20002, 2, null, isExplicit: false, isGroup: true, opts);
        check(coolDenied.Reason == ReplyPacingReason.Cooldown,
            "stage4b pacing PruneIdle protection: cooldown conversation retains cooldown window");

        // TTL prune after 7 hours removes all idle conversations while keeping active conversation.
        var ttlRemoved = coordinator.PruneIdle(now.AddHours(7), TimeSpan.FromHours(6), maxConversations: 512);
        check(ttlRemoved >= 500 && coordinator.TrackedConversationCount == 1 && coordinator.ActiveTurns("group:99901").Count == 1,
            $"stage4b pacing PruneIdle TTL: evicted={ttlRemoved}, remaining={coordinator.TrackedConversationCount}");

        // ForgetConversation cleans up idle and retires non-committed active turns.
        coordinator.ForgetConversation("group:99901");
        check(coordinator.TrackedConversationCount == 0,
            "stage4b pacing ForgetConversation: removes idle/retired conversation state");

        // SpeakerSequences cap: 300 distinct speakers in one group stay bounded <= 256.
        var seqNow = now.AddHours(8);
        for (var s = 1; s <= 300; s++)
        {
            now = seqNow.AddSeconds(s * 2);
            var o = coordinator.Observe("group:88888", 30000 + s, s, null, isExplicit: true, isGroup: true, opts);
            if (o.Turn is not null) coordinator.Complete(o.Turn, fullChatSend: false);
        }

        var convMap = (System.Collections.IDictionary)typeof(ReplyPacingCoordinator)
            .GetField("_conversations", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(coordinator)!;
        var convEntry = convMap["group:88888"]!;
        var speakerSeqs = (System.Collections.IDictionary)convEntry.GetType()
            .GetField("SpeakerSequences", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(convEntry)!;
        check(speakerSeqs.Count <= 256,
            $"stage4b pacing SpeakerSequences cap: count={speakerSeqs.Count} <= 256 after 300 speakers");
    }

    private static async Task RunReplyInboundMediaAndGenerationTestsAsync(Action<bool, string> check)
    {
        var box = new SettingsBox(new AppSettings
        {
            AiModeEnabled = true,
            PrivateChatEnabled = true,
            WhitelistGroups = "*",
            StickerLibraryMax = 0,
            LinkPreviewMax = 2,
            GroupContinuationWaitSeconds = 0,
            PrivateContinuationWaitSeconds = 0
        });
        var source = new MinimalStage4Source();
        var registry = new ConversationRegistry(new NoopConvRepo(), box, source, _ => true, _ => { });
        var policies = new AlwaysEnabledPolicies();
        var thinkingLog = new List<bool>();
        var notifier = new SpyThinkingNotifier(thinkingLog);
        var traces = new TurnTraceStore();
        var approvals = new ApprovalUseCase(
            box,
            new ApprovalHooks(
                Log: _ => { },
                Mask: (s, _) => s,
                SendPlainAsync: (_, _) => Task.CompletedTask,
                SendApprovalReplyAsync: (_, _) => Task.CompletedTask),
            new SessionPolicyLedger(),
            traces);
        var pokeUseCase = new PokeUseCase(
            box,
            new PokeHooks(
                SelfId: () => 10001,
                IsSourceAllowed: (_, _) => true,
                GetOrCreateConversation: _ => null,
                RecordInbound: (_, _) => { },
                LogThrottled: (_, _) => { },
                Log: _ => { },
                RecordPokeMood: _ => { }));
        var linkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstLink = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var linkCall = 0;

        // 1. When background queue is absent (_queueBackground returns false), _linkTasks must not leak.
        var rejectedPipeline = new ReplyPipeline(
            box, source, null!, new NoopProfileRepo(), registry, notifier, new WhitelistGate(box, policies), approvals,
            new ParticipationUseCase(box, _ => { }), pokeUseCase, new VibeTracker(),
            new MemberRoleUseCase(source, new NoopRoleRepo(), _ => { }), null!, null!, null!,
            null!, new VoiceUseCase(null, box, _ => { }), null!, null!,
            new SyntheticLinkPreviewer(_ => Task.FromResult<string?>("title")),
            new ThrowingMoodRepo(),
            new ReplyHooks(_ => { }, () => 10001, () => false), traces, platformPolicies: policies, background: null);

        rejectedPipeline.HandleInbound(new InboundChatMessage(501, false, 20001, 0, "群友A", "看看 https://example.com/a", DateTimeOffset.UtcNow, true));

        var mediaField = typeof(ReplyPipeline).GetField("_inboundMedia", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var mediaObj = mediaField.GetValue(rejectedPipeline)!;
        var linkTasksField = mediaObj.GetType().GetField("_linkTasks", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var linkTasks = (ConcurrentDictionary<string, Task>)linkTasksField.GetValue(mediaObj)!;
        check(linkTasks.IsEmpty,
            "stage4b ReplyInboundMedia !accepted: _linkTasks cleans up rejected entry immediately");

        // 2. Value-matched TryRemove: completing first task must NOT remove a newer task for the same key.
        var bg = new BotAgent.Services.Evaluation.BackgroundEvaluatorQueue(capacity: 16, maxConcurrency: 2, maxAttempts: 1, perJobTimeout: TimeSpan.FromSeconds(5));
        try
        {
            var concurrentPipeline = new ReplyPipeline(
                box, source, null!, new NoopProfileRepo(), registry, notifier, new WhitelistGate(box, policies), approvals,
                new ParticipationUseCase(box, _ => { }), null!, new VibeTracker(),
                new MemberRoleUseCase(source, new NoopRoleRepo(), _ => { }), null!, null!, null!,
                null!, new VoiceUseCase(null, box, _ => { }), null!, null!,
                new SyntheticLinkPreviewer(async _ =>
                {
                    var n = Interlocked.Increment(ref linkCall);
                    if (n == 1)
                    {
                        linkStarted.TrySetResult();
                        await releaseFirstLink.Task;
                        return "first-note";
                    }
                    await Task.Delay(300);
                    return "second-note";
                }),
                new ThrowingMoodRepo(),
                new ReplyHooks(_ => { }, () => 10001, () => false), traces, platformPolicies: policies, background: bg);

            var conv = registry.GetOrCreate(new InboundChatMessage(502, false, 20002, 0, "群友B", "seed", DateTimeOffset.UtcNow, true))!;
            var cm1 = new ChatMessage { Role = MessageRole.Peer, SenderId = 20002, Text = "https://example.com/one" };
            var cm2 = new ChatMessage { Role = MessageRole.Peer, SenderId = 20002, Text = "https://example.com/two" };
            var media2 = mediaField.GetValue(concurrentPipeline)!;
            var registerMethod = media2.GetType().GetMethod("Register", BindingFlags.Public | BindingFlags.Instance)!;
            var tasks2 = (ConcurrentDictionary<string, Task>)linkTasksField.GetValue(media2)!;

            registerMethod.Invoke(media2, [conv, new InboundChatMessage(503, false, 20002, 0, "群友B", "https://example.com/one", DateTimeOffset.UtcNow, true), cm1]);
            await linkStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            registerMethod.Invoke(media2, [conv, new InboundChatMessage(504, false, 20002, 0, "群友B", "https://example.com/two", DateTimeOffset.UtcNow, true), cm2]);
            var secondTask = tasks2.TryGetValue(conv.SourceKey, out var t2) ? t2 : null;
            releaseFirstLink.TrySetResult();
            await Task.Delay(60);
            var stillTracked = tasks2.TryGetValue(conv.SourceKey, out var currentTask) && ReferenceEquals(currentTask, secondTask);
            check(stillTracked,
                "stage4b ReplyInboundMedia value-matched TryRemove: earlier task completion preserves newer task entry");

            concurrentPipeline.ForgetSession(conv.SourceKey);
            check(!tasks2.ContainsKey(conv.SourceKey),
                "stage4b ReplyPipeline ForgetSession: clears ReplyInboundMedia link task/note for session");
        }
        finally
        {
            await bg.StopAsync();
        }

        // 3. ReplyPipeline.Generation try/finally MUST reset SetThinking(conversation, false) when BuildAsync throws after SetThinking(true).
        thinkingLog.Clear();
        var faultConv = registry.GetOrCreate(new InboundChatMessage(510, false, 20003, 0, "群友C", "你好", DateTimeOffset.UtcNow, true))!;
        faultConv.Append(new ChatMessage { Role = MessageRole.Peer, SenderId = 20003, Text = "你好", QqMessageId = 510, Timestamp = DateTimeOffset.UtcNow, DirectToBot = true });
        var genMethod = typeof(ReplyPipeline).GetMethod("GenerateReplyAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var threw = false;
        try
        {
            var task = (Task)genMethod.Invoke(rejectedPipeline, [faultConv, 510L, false, CancellationToken.None, null])!;
            await task;
        }
        catch (InvalidOperationException ex) when (ex.Message == "synthetic_mood_fault")
        {
            threw = true;
        }
        check(threw && thinkingLog.Count >= 2 && thinkingLog[0] && !thinkingLog[^1],
            $"stage4b ReplyPipeline.Generation try/finally: exception resets SetThinking(false) (threw={threw}, seq=[{string.Join(",", thinkingLog)}])");
    }

    private static async Task RunLogRotationOffLockTestsAsync(Action<bool, string> check)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "botagent-stage4b-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var active = Path.Combine(tempDir, LogRotation.ActiveFileName);
            var today = new DateOnly(2026, 12, 1);
            await File.WriteAllTextAsync(active, "2026-12-01 12:00:00.000 [Probe] line-1\n");

            var plain = LogRotation.RenameActiveForRoll(tempDir, today);
            check(plain is not null && File.Exists(plain!) && !File.Exists(active) && !File.Exists(plain + ".gz"),
                "stage4b LogRotation.RenameActiveForRoll: renames active file atomically without synchronous gzip");

            var gz = LogRotation.CompressPlainArchive(plain!, CompressionLevel.Fastest);
            check(gz.EndsWith(".gz", StringComparison.Ordinal) && File.Exists(gz) && !File.Exists(plain!),
                "stage4b LogRotation.CompressPlainArchive: creates .gz off-lock and removes plain archive");

            using (var fs = File.OpenRead(gz))
            using (var gzs = new GZipStream(fs, CompressionMode.Decompress))
            using (var sr = new StreamReader(gzs, Encoding.UTF8))
            {
                var content = await sr.ReadToEndAsync();
                check(content.Contains("line-1", StringComparison.Ordinal),
                    "stage4b LogRotation.CompressPlainArchive: decompressed content intact");
            }

            // CompressPendingPlainArchives compresses residual botagent-*.log and legacy qqchat-*.log while leaving active botagent.log untouched.
            var strayBotPlain = Path.Combine(tempDir, "botagent-2026-11-30.log");
            var strayLegacyPlain = Path.Combine(tempDir, "qqchat-2026-11-29.log");
            await File.WriteAllTextAsync(strayBotPlain, "2026-11-30 23:59:59.000 [Probe] residual-bot\n");
            await File.WriteAllTextAsync(strayLegacyPlain, "2026-11-29 23:59:59.000 [Probe] residual-legacy\n");
            await File.WriteAllTextAsync(active, "2026-12-01 12:01:00.000 [Probe] active\n");
            var swept = LogRotation.CompressPendingPlainArchives(tempDir, CompressionLevel.Fastest);
            check(swept == 2 && !File.Exists(strayBotPlain) && File.Exists(strayBotPlain + ".gz")
                && !File.Exists(strayLegacyPlain) && File.Exists(strayLegacyPlain + ".gz")
                && File.Exists(active),
                "stage4b LogRotation.CompressPendingPlainArchives: compresses residual canonical and legacy plain archives and keeps active log");

            // FileLog.FlushAsync is idempotent and completes cleanly.
            await FileLog.FlushAsync(CancellationToken.None);
            check(true, "stage4b FileLog.FlushAsync: drains cleanly without error");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void RunAudioCacheQuotaTests(Action<bool, string> check)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "botagent-stage4b-audio-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var cache = new StorageModule::BotAgent.Adapters.Persistence.AudioCache(quotaBytes: 250);
            var p1 = cache.Save(tempDir, "163:1001", new byte[100]);
            File.SetLastWriteTimeUtc(p1, new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));
            var p2 = cache.Save(tempDir, "163:1002", new byte[100]);
            File.SetLastWriteTimeUtc(p2, new DateTime(2026, 12, 1, 10, 1, 0, DateTimeKind.Utc));
            var p3 = cache.Save(tempDir, "163:1003", new byte[100]);

            var remaining = new DirectoryInfo(tempDir).GetFiles("*.mp3");
            var total = remaining.Sum(f => f.Length);
            check(total <= 250 && !File.Exists(p1) && File.Exists(p2) && File.Exists(p3),
                $"stage4b AudioCache quota: evicts oldest file p1, keeps p2+p3, total={total}<=250");

            // Saving a single file larger than quota still preserves the newly written file and evicts older ones.
            var p4 = cache.Save(tempDir, "163:1004", new byte[300]);
            check(File.Exists(p4) && !File.Exists(p2) && !File.Exists(p3),
                "stage4b AudioCache quota oversized write: preserves current file while evicting older entries");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task RunMemberRolePendingTestsAsync(Action<bool, string> check)
    {
        var gate = new TaskCompletionSource<GroupMemberInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var source = new RoleLookupSource((gid, uid, _) =>
        {
            var n = Interlocked.Increment(ref calls);
            return n == 1 ? gate.Task : Task.FromResult<GroupMemberInfo?>(new GroupMemberInfo(gid, uid, "群友A", null, "admin", "头衔A"));
        });
        var repo = new TrackingRoleRepo();
        var useCase = new MemberRoleUseCase(source, repo, _ => { });
        var pendingField = typeof(MemberRoleUseCase).GetField("_pending", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var pending = (ConcurrentDictionary<(long Group, long UserId), Task>)pendingField.GetValue(useCase)!;

        // 1. Concurrent Remember calls for the same (group, user) schedule exactly 1 lookup.
        var msg = new InboundChatMessage(601, true, 20001, 10001, "群友A", "hi", DateTimeOffset.UtcNow, false);
        useCase.Remember(msg, "group:10001");
        useCase.Remember(msg, "group:10001");
        useCase.Remember(msg, "group:10001");

        var waitTask = useCase.WaitForPendingAsync(10001, TimeSpan.FromSeconds(2));
        check(!waitTask.IsCompleted && pending.Count == 1,
            "stage4b MemberRoleUseCase atomic pending: deduplicates concurrent requests and WaitForPending awaits live task");

        gate.TrySetResult(new GroupMemberInfo(10001, 20001, "群友A", null, "admin", "头衔A"));
        await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
        check(calls == 1 && pending.IsEmpty,
            $"stage4b MemberRoleUseCase cleanup: single call={calls} and _pending empty after completion");

        // 2. Fast/synchronous completion never leaks stale entry in _pending.
        for (var u = 20010; u < 20040; u++)
        {
            useCase.Remember(new InboundChatMessage(602 + u, true, u, 10001, "群友B", "hi", DateTimeOffset.UtcNow, false), "group:10001");
        }
        await useCase.WaitForPendingAsync(10001, TimeSpan.FromSeconds(2));
        await Task.Delay(50);
        check(pending.IsEmpty,
            $"stage4b MemberRoleUseCase fast-complete race: 30 synchronous lookups leave _pending.Count={pending.Count} (0)");
    }

    private static void RunConversationRegistryLockReleaseTests(Action<bool, string> check)
    {
        var box = new SettingsBox(new AppSettings());
        var source = new MinimalStage4Source();
        var registry = new ConversationRegistry(new NoopConvRepo(), box, source, _ => true, _ => { });
        var crossThreadReadSucceeded = false;
        registry.Changed += () =>
        {
            // If _gate were still held when Changed fired, reading Snapshot() on another thread would deadlock.
            var readTask = Task.Run(() => registry.Snapshot().Count);
            crossThreadReadSucceeded = readTask.Wait(TimeSpan.FromSeconds(2)) && readTask.Result >= 1;
        };

        var created = registry.GetOrCreate(new InboundChatMessage(701, true, 20001, 10001, "群友A", "hello", DateTimeOffset.UtcNow, false));
        check(created is not null && crossThreadReadSucceeded,
            "stage4b ConversationRegistry.GetOrCreate: fires Changed outside _gate without deadlocking cross-thread Snapshot");
    }

    private static async Task RunMcpConnectTimeoutTestsAsync(Action<bool, string> check)
    {
        // Local TCP socket that accepts and never responds simulates a hung MCP endpoint.
        var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        using var acceptCts = new CancellationTokenSource();
        var acceptedSockets = new ConcurrentBag<Socket>();
        var acceptLoop = Task.Run(async () =>
        {
            try
            {
                while (!acceptCts.IsCancellationRequested)
                {
                    var sock = await tcp.AcceptSocketAsync(acceptCts.Token);
                    acceptedSockets.Add(sock);
                }
            }
            catch { }
        });

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var server = new McpServerOptions(
                Id: "hung",
                Endpoint: $"http://127.0.0.1:{port}/mcp",
                Token: null,
                AllowedTools: ["echo"],
                CallTimeout: TimeSpan.FromMilliseconds(300),
                MaxResultBytes: 64 * 1024);
            await using var source = new McpToolSource([server], http, _ => { });

            var sw = Stopwatch.StartNew();
            var t1 = source.DiscoverAsync(CancellationToken.None);
            var t2 = source.DiscoverAsync(CancellationToken.None);
            await Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromSeconds(5));
            sw.Stop();
            check(sw.Elapsed < TimeSpan.FromSeconds(4),
                $"stage4b McpToolSource ConnectGate timeout: concurrent hung discovers bounded in {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            acceptCts.Cancel();
            tcp.Stop();
            foreach (var s in acceptedSockets) { try { s.Dispose(); } catch { } }
            try { await acceptLoop.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
        }
    }

    private static async Task RunOneBotForwardJsonEscapeTestsAsync(Action<bool, string> check)
    {
        var captured = new TaskCompletionSource<(string Action, string Params)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new CapturingOneBotTransport((action, paramsJson, echo) =>
        {
            if (action == "get_forward_msg")
            {
                captured.TrySetResult((action, paramsJson));
            }

            return JsonSerializer.Serialize(new
            {
                status = "ok",
                retcode = 0,
                echo,
                data = new { messages = Array.Empty<object>() }
            });
        });

        var box = new SettingsBox(new AppSettings());
        using var gateway = new OneBotGateway(box, transportFactory: _ => transport);
        await gateway.StartAsync();
        try
        {
            var hostileId = "123\",\"injected\":true,\"x\":\"\\n";
            var inboundEvent = JsonSerializer.Serialize(new
            {
                post_type = "message",
                message_type = "group",
                group_id = 10001,
                user_id = 20001,
                message_id = 9001,
                self_id = 10002,
                time = 1733054400,
                sender = new { nickname = "群友A", role = "member" },
                message = new object[]
                {
                    new { type = "forward", data = new { id = hostileId } }
                }
            });

            transport.Emit(inboundEvent);
            var (action, paramsJson) = await captured.Task.WaitAsync(TimeSpan.FromSeconds(3));
            check(action == "get_forward_msg",
                "stage4b OneBot FetchForwardRecordsAsync: dispatches get_forward_msg via gateway inbound pipeline");

            using var doc = JsonDocument.Parse(paramsJson);
            var props = doc.RootElement.EnumerateObject().ToArray();
            check(props.Length == 1 && props[0].Name == "id" && props[0].Value.GetString() == hostileId,
                "stage4b OneBot FetchForwardRecordsAsync: safely JSON-escapes hostile forward id without injection");
        }
        finally
        {
            await gateway.StopAsync(CancellationToken.None);
        }
    }

    private static async Task RunHttpTransportReuseTestsAsync(Action<bool, string> check)
    {
        var port = GetFreeLoopbackPort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var receivedAuths = new ConcurrentQueue<string?>();
        var serverTask = Task.Run(async () =>
        {
            for (var i = 0; i < 2; i++)
            {
                var ctx = await listener.GetContextAsync();
                receivedAuths.Enqueue(ctx.Request.Headers["Authorization"]);
                var body = Encoding.UTF8.GetBytes("{\"status\":\"ok\",\"retcode\":0,\"data\":{\"ok\":true}}");
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(body);
                ctx.Response.Close();
            }
        });

        using var transport = new HttpTransport($"http://127.0.0.1:{port}", "synthetic-onebot-token");
        var responses = new List<string>();
        transport.OnText += responses.Add;

        await transport.SendActionAsync("get_status", "{}", "echo-1", CancellationToken.None);
        await transport.SendActionAsync("get_status", "{}", "echo-2", CancellationToken.None);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(3));
        await transport.StopAsync(CancellationToken.None);

        check(responses.Count == 2 && responses[0].Contains("echo-1") && responses[1].Contains("echo-2"),
            "stage4b HttpTransport reuse: multiple actions succeed over reused instance HttpClient");
        check(receivedAuths.Count == 2 && receivedAuths.All(a => a == "Bearer synthetic-onebot-token"),
            "stage4b HttpTransport reuse: Bearer Authorization header preserved across requests");
    }

    private static void RunWebUiServerCsrfMethodTests(Action<bool, string> check)
    {
        check(WebUiServer.IsUnsafeHttpMethod("POST")
              && WebUiServer.IsUnsafeHttpMethod("PUT")
              && WebUiServer.IsUnsafeHttpMethod("PATCH")
              && WebUiServer.IsUnsafeHttpMethod("DELETE")
              && WebUiServer.IsUnsafeHttpMethod("delete"),
            "stage4b WebUiServer CSRF: POST/PUT/PATCH/DELETE classified as unsafe state-changing methods");
        check(!WebUiServer.IsUnsafeHttpMethod("GET")
              && !WebUiServer.IsUnsafeHttpMethod("HEAD")
              && !WebUiServer.IsUnsafeHttpMethod("OPTIONS")
              && !WebUiServer.IsUnsafeHttpMethod(null),
            "stage4b WebUiServer CSRF: GET/HEAD/OPTIONS/null are not blocked by IsUnsafeHttpMethod");
    }

    private static async Task RunHealthReportCoordinatorTestsAsync(Action<bool, string> check)
    {
        // 1. OnTimer synchronous completion (early wake before scheduledDue) must NOT leave _activeFire stuck.
        var nowUtc = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero); // 08:00 Beijing
        var ports1 = new FakeHealthPorts(
            () => nowUtc,
            new HealthReportSettingsSnapshot(true, "23:55", "10001", "10001", "synthetic", false, string.Empty),
            (_, _) => Task.FromResult(true));
        using var coord1 = new HealthReportCoordinator(new HealthReportingEngine(), ports1);
        coord1.Start();

        var onTimer = typeof(HealthReportCoordinator).GetMethod("OnTimer", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var activeFireField = typeof(HealthReportCoordinator).GetField("_activeFire", BindingFlags.NonPublic | BindingFlags.Instance)!;

        // Invoke OnTimer early (08:00 < 23:55 - 5s) -> FireAsync completes synchronously!
        onTimer.Invoke(coord1, null);
        var stuckAfterEarlyWake = activeFireField.GetValue(coord1);
        check(stuckAfterEarlyWake is null,
            "stage4b HealthReportCoordinator.OnTimer: synchronous early wake leaves _activeFire == null (no permanent wedge)");

        // Advance time to due (23:55 Beijing = 15:55 UTC) and invoke OnTimer again -> MUST actually send!
        nowUtc = new DateTimeOffset(2026, 12, 1, 15, 55, 5, TimeSpan.Zero);
        onTimer.Invoke(coord1, null);
        await Task.Delay(120);
        check(coord1.SentCount == 1 && activeFireField.GetValue(coord1) is null,
            $"stage4b HealthReportCoordinator.OnTimer: subsequent due tick fires and sends (sent={coord1.SentCount})");

        // 2. Synchronous Dispose() cancels in-flight FireAsync, waits boundedly, and avoids ObjectDisposedException.
        var enteredSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedCancel = false;
        var observedDisposedEx = false;
        var nowUtc2 = new DateTimeOffset(2026, 12, 1, 15, 54, 0, TimeSpan.Zero); // 23:54 Beijing (before 23:55 due)
        var ports2 = new FakeHealthPorts(
            () => nowUtc2,
            new HealthReportSettingsSnapshot(true, "23:55", "10001", "10001", "synthetic", false, string.Empty),
            async (_, ct) =>
            {
                enteredSend.TrySetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                    return true;
                }
                catch (OperationCanceledException)
                {
                    observedCancel = ct.IsCancellationRequested;
                    throw;
                }
                catch (ObjectDisposedException)
                {
                    observedDisposedEx = true;
                    throw;
                }
            });

        var coord2 = new HealthReportCoordinator(new HealthReportingEngine(), ports2);
        coord2.Start();
        nowUtc2 = new DateTimeOffset(2026, 12, 1, 15, 55, 5, TimeSpan.Zero); // 23:55:05 Beijing (due!)
        onTimer.Invoke(coord2, null);
        await enteredSend.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var sw = Stopwatch.StartNew();
        coord2.Dispose();
        sw.Stop();
        check(observedCancel && !observedDisposedEx && sw.Elapsed < TimeSpan.FromSeconds(2),
            $"stage4b HealthReportCoordinator.Dispose: cancels & drains active fire cleanly in {sw.ElapsedMilliseconds}ms without ObjectDisposedException");
    }

    private static int GetFreeLoopbackPort()
    {
        var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        return port;
    }

    private sealed class SyntheticImgHttp(Func<HttpResponseMessage> next) : IModelHttpFetcher
    {
        public TimeSpan Timeout => TimeSpan.FromSeconds(5);
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, HttpCompletionOption completionOption, CancellationToken ct) => Task.FromResult(next());
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct = default) => Task.FromResult(next());
        public Task<HttpResponseMessage> GetAsync(string url, HttpCompletionOption completionOption, CancellationToken ct) => Task.FromResult(next());
        public Task<HttpResponseMessage> GetAsync(string url, CancellationToken ct = default) => Task.FromResult(next());
        public Task<HttpResponseMessage> GetAsync(Uri url, HttpCompletionOption completionOption, CancellationToken ct = default) => Task.FromResult(next());
        public Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken ct = default) => Task.FromResult(next());
        public Task<HttpResponseMessage> PostAsync(string url, HttpContent content, CancellationToken ct = default) => Task.FromResult(next());
    }

    private sealed class MinimalStage4Source : IChatChannelSource
    {
        public bool IsConnected => true;
        public event Action<InboundChatMessage>? MessageReceived { add { } remove { } }
        public event Action<ChannelPokeEvent>? Poked { add { } remove { } }
        public event Action<ChannelRecallEvent>? MessageRecalled { add { } remove { } }
        public event Action<bool>? ConnectionChanged { add { } remove { } }
        public Task<SendResult> SendTextAsync(bool isGroup, long targetId, string text, CancellationToken ct = default, long? replyToMessageId = null, bool directAddress = false)
            => Task.FromResult(new SendResult(true, 1));
        public Task<(string? Text, long SenderId)> GetMessageInfoAsync(long messageId, CancellationToken ct = default)
            => Task.FromResult<(string?, long)>((null, 0));
        public Task<bool> SendImageAsync(bool isGroup, long targetId, byte[] data, CancellationToken ct = default, long? replyToMessageId = null)
            => Task.FromResult(false);
        public Task<string?> GetGroupNameAsync(long groupId, CancellationToken ct = default)
            => Task.FromResult<string?>("测试群");
    }

    private sealed class RoleLookupSource(Func<long, long, CancellationToken, Task<GroupMemberInfo?>> lookup) : IChatChannelSource
    {
        public bool IsConnected => true;
        public event Action<InboundChatMessage>? MessageReceived { add { } remove { } }
        public event Action<ChannelPokeEvent>? Poked { add { } remove { } }
        public event Action<ChannelRecallEvent>? MessageRecalled { add { } remove { } }
        public event Action<bool>? ConnectionChanged { add { } remove { } }
        public Task<SendResult> SendTextAsync(bool isGroup, long targetId, string text, CancellationToken ct = default, long? replyToMessageId = null, bool directAddress = false)
            => Task.FromResult(new SendResult(true, 1));
        public Task<(string? Text, long SenderId)> GetMessageInfoAsync(long messageId, CancellationToken ct = default)
            => Task.FromResult<(string?, long)>((null, 0));
        public Task<bool> SendImageAsync(bool isGroup, long targetId, byte[] data, CancellationToken ct = default, long? replyToMessageId = null)
            => Task.FromResult(false);
        public Task<string?> GetGroupNameAsync(long groupId, CancellationToken ct = default)
            => Task.FromResult<string?>("测试群");
        public Task<GroupMemberInfo?> GetGroupMemberInfoAsync(long groupId, long userId, CancellationToken ct = default)
            => lookup(groupId, userId, ct);
    }

    private sealed class TrackingRoleRepo : IMemberRoleRepository
    {
        public void Remember(string uid, long groupId, string? role, string? title, string? name, bool titleChecked = false) { }
        public bool NeedsRefresh(string uid, long groupId) => true;
        public string? DescribeForPrompt(long groupId, int limit, out int people) { people = 0; return null; }
    }

    private sealed class NoopRoleRepo : IMemberRoleRepository
    {
        public void Remember(string uid, long groupId, string? role, string? title, string? name, bool titleChecked = false) { }
        public bool NeedsRefresh(string uid, long groupId) => false;
        public string? DescribeForPrompt(long groupId, int limit, out int people) { people = 0; return null; }
    }

    private sealed class NoopConvRepo : IConversationRepository
    {
        public List<ConversationRecord> LoadAsync() => [];
        public void RequestSave(IEnumerable<ConversationRecord> snapshot) { }
        public void DeleteConversation(string sourceKey) { }
        public void AppendArchive(string sourceKey, IReadOnlyList<ChatMessage> dropped) { }
        public List<ArchivedMessage> ReadArchive(string sourceKey, int limit = 100) => [];
        public long ArchiveCount(string sourceKey) => 0;
        public void DeleteMessages(string sourceKey) { }
    }

    private sealed class NoopProfileRepo : IProfileRepository
    {
        public List<SummaryCandidate> FindSummarizable(int minNewMessages, int maxCandidates) => [];
        public void ApplySummary(string uid, string scope, string text, long throughSeq, int foldedCount) { }
        public void Append(string uid, string name, string text, DateTimeOffset time, string? groupName, long groupId = 0, long seq = 0) { }
        public string GetProfileSummary(string uid, long scopeGroupId = 0, int limit = 12, long beforeSeq = long.MaxValue, long beforeUnix = long.MaxValue, bool allScopes = false) => string.Empty;
        public void SetProfileOverride(string uid, string scope, string? overrideText) { }
        public void SetEvidence(string uid, string scope, string evidenceJson) { }
        public (string AutoSummary, string OverrideText, string EvidenceJson) GetDetailedSummary(string uid, string scope) => ("", "", "[]");
    }

    private sealed class ThrowingMoodRepo : IMoodRepository
    {
        public bool SetText(string? text, DateTimeOffset now) => false;
        public string? CurrentText(DateTimeOffset now) => throw new InvalidOperationException("synthetic_mood_fault");
        public string Describe(DateTimeOffset now) => throw new InvalidOperationException("synthetic_mood_fault");
        public bool WillPokeBack(DateTimeOffset now, out string reason) { reason = ""; return false; }
    }

    private sealed class SpyThinkingNotifier(List<bool> log) : IPanelNotifier
    {
        public void EmitLog(string message) { }
        public void SetThinking(BotConversation conversation, bool thinking)
        {
            conversation.Thinking = thinking;
            log.Add(thinking);
        }
        public void NotifyMessageAdded(string sourceKey, ChatMessage message) { }
        public void NotifyConversationsChanged() { }
        public void NotifyStateChanged() { }
    }

    private sealed class SyntheticLinkPreviewer(Func<IReadOnlyList<string>, Task<string?>> describe) : ILinkPreviewer
    {
        public Task<string?> DescribeAsync(IReadOnlyList<string> urls, CancellationToken ct) => describe(urls);
    }

    private sealed class AlwaysEnabledPolicies : IPlatformPolicyResolver
    {
        private static readonly EffectivePlatformPolicy Policy = new(
            new PlatformContext(PlatformId.QqPrivate), true, true, true, true,
            PlatformCapabilities.QqOneBot, new HashSet<string>(), new Dictionary<string, bool>(), Array.Empty<string>());
        public EffectivePlatformPolicy Resolve(PlatformContext context) => Policy;
        public EffectivePlatformPolicy ResolveForChannel(string? channel) => Policy;
        public bool IsChatEnabled(string? channel) => true;
    }

    private sealed class CapturingOneBotTransport(Func<string, string, string, string> responder) : IOneBotTransport
    {
        public event Action<string>? OnText;
        public event Action<bool>? OnStateChanged { add { } remove { } }
        public bool IsConnected => true;
        public void Emit(string json) => OnText?.Invoke(json);
        public Task StartAsync() => Task.CompletedTask;
        public void Stop() { }
        public void Dispose() { }
        public Task SendActionAsync(string action, string paramsJson, string echo, CancellationToken ct = default)
        {
            var reply = responder(action, paramsJson, echo);
            OnText?.Invoke(reply);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHealthPorts(
        Func<DateTimeOffset> utcNow,
        HealthReportSettingsSnapshot settings,
        Func<long, CancellationToken, Task<bool>> send) : IHealthReportHostPorts
    {
        public DateTimeOffset UtcNow => utcNow();
        public HealthReportSettingsSnapshot ReadSettings() => settings;
        public Task<HealthReportRuntimeSnapshot> CollectRuntimeSnapshotAsync(DateTimeOffset beijingNow, CancellationToken ct)
            => Task.FromResult(new HealthReportRuntimeSnapshot(
                beijingNow.AddHours(-1), 1, 0, 0, 10001, true, true, 50, true, "ok",
                false, true, null, null, null, null, null, null, 0, 0, null, false, null, null, null));
        public string? CheckPlatformBlockReason(long targetId) => null;
        public bool IsOfficialAlias(long targetId) => false;
        public Task<bool> SendPrivateTextAsync(long targetId, string text, CancellationToken ct) => send(targetId, ct);
        public void LogInfo(string message) { }
        public void LogWarn(string message) { }
    }
}
