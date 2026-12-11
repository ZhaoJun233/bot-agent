using System.Collections.Concurrent;
using System.Text;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Permissions;
using BotAgent.Domain.Ports;
using BotAgent.Engine.Agent;

namespace BotAgent.EngineProbe;

internal static class Phase2LiveStreamTests
{
    public static async Task RunAsync()
    {
        await VerifyHubRingReplaySubscribeAndEvictionAsync();
        await VerifyEmitterCoalescingAndReasoningPersistenceAsync();
        await VerifyLoopAndCoordinatorStreamingLifecycleAsync();
    }

    private static async Task VerifyHubRingReplaySubscribeAndEvictionAsync()
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        using var hub = new AgentLiveStreamHub();

        for (var i = 1; i <= 600; i++)
        {
            var stamped = hub.Publish(new AgentStreamFrame
            {
                SessionId = "s-ring",
                RunId = "run-ring",
                StepIndex = 1,
                Kind = AgentStreamEventKind.AssistantDelta,
                Timestamp = now,
                Text = "chunk-" + i,
            });
            Require(stamped.Seq == i, $"hub stamps monotonic seq {i}");
        }

        var fullReplay = hub.GetReplayFrames("s-ring", afterSeq: 0);
        Require(fullReplay.Count == AgentLiveStreamHub.RingCapacity && fullReplay[0].Seq == 89 && fullReplay[^1].Seq == 600,
            "512-frame bounded ring drops oldest frames and preserves tail");

        // Round1 BE P2-4: gap detection when afterSeq precedes oldest buffered seq
        using var gapSub = hub.Subscribe("s-ring", afterSeq: 20);
        Require(gapSub.ReplayGap
            && gapSub.OldestBufferedSeq == 89
            && gapSub.LatestSeq == 600
            && !gapSub.SeqReset
            && gapSub.ReplayFrames.Count == AgentLiveStreamHub.RingCapacity,
            "Round1 BE P2-4 Subscribe flags ReplayGap when ring dropped requested afterSeq");

        // Round1 BE P1-4: seqReset detection & epoch tracking when afterSeq > latestSeq (after session prune or restart)
        using var resetSub = hub.Subscribe("s-ring", afterSeq: 9999);
        Require(resetSub.SeqReset
            && !resetSub.ReplayGap
            && !string.IsNullOrEmpty(resetSub.StreamEpoch)
            && resetSub.LatestSeq == 600
            && resetSub.ReplayFrames.Count == AgentLiveStreamHub.RingCapacity,
            "Round1 BE P1-4 Subscribe sets SeqReset and replays from 0 when afterSeq exceeds current seq");

        // Round2 BE P1-4: epoch mismatch when new epoch latestSeq >= afterSeq > 0 still forces SeqReset full replay
        using var epochHub = new AgentLiveStreamHub();
        for (var i = 1; i <= 15; i++)
        {
            epochHub.Publish(new AgentStreamFrame
            {
                SessionId = "s-epoch",
                RunId = "run-ep2",
                StepIndex = 1,
                Kind = AgentStreamEventKind.AssistantDelta,
                Timestamp = now,
                Text = "ep-" + i,
            });
        }
        using var mismatchSub = epochHub.Subscribe("s-epoch", afterSeq: 10, expectedEpoch: "oldhub:oldep");
        using var matchSub = epochHub.Subscribe("s-epoch", afterSeq: 10, expectedEpoch: mismatchSub.StreamEpoch);
        Require(mismatchSub.SeqReset
            && !mismatchSub.ReplayGap
            && mismatchSub.LatestSeq == 15
            && mismatchSub.ReplayFrames.Count == 15
            && mismatchSub.ReplayFrames[0].Seq == 1
            && mismatchSub.ReplayFrames[^1].Seq == 15
            && !matchSub.SeqReset
            && matchSub.ReplayFrames.Count == 5
            && matchSub.ReplayFrames[0].Seq == 11,
            "Round2 BE P1-4 Subscribe validates expectedEpoch even when new latestSeq >= afterSeq > 0");

        // Round1 BE P2-4: active subscriber cap (> MaxTrackedSessions) still evicts oldest session & completes subscribers
        using var activePruneHub = new AgentLiveStreamHub();
        var activeSubs = new List<IAgentLiveStreamSubscription>();
        for (var s = 0; s < AgentLiveStreamHub.MaxTrackedSessions; s++)
        {
            var subItem = activePruneHub.Subscribe($"active-sess-{s}", 0);
            activePruneHub.Publish(new AgentStreamFrame
            {
                SessionId = $"active-sess-{s}",
                RunId = $"run-{s}",
                StepIndex = 1,
                Kind = AgentStreamEventKind.RunStarted,
                Timestamp = now,
            });
            activeSubs.Add(subItem);
        }
        using var extraSub = activePruneHub.Subscribe("active-sess-overflow", 0);
        var oldestCompleted = false;
        using (var evictCts = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
        {
            await foreach (var _ in activeSubs[0].ReadLiveAsync(evictCts.Token)) { }
            oldestCompleted = true;
        }
        Require(oldestCompleted && !string.Equals(activeSubs[0].StreamEpoch, extraSub.StreamEpoch, StringComparison.Ordinal),
            "Round1 BE P2-4 Hub prunes oldest session and drains subscribers even when all 256 sessions have subscribers");
        foreach (var item in activeSubs) item.Dispose();

        var tailReplay = hub.GetReplayFrames("s-ring", afterSeq: 590);
        Require(tailReplay.Count == 10 && tailReplay[0].Seq == 591 && tailReplay[^1].Seq == 600,
            "afterSeq returns exact strictly-greater frames");

        using var sub = hub.Subscribe("s-ring", afterSeq: 595);
        Require(sub.ReplayFrames.Count == 5 && sub.ReplayFrames[0].Seq == 596 && sub.ReplayFrames[^1].Seq == 600,
            "Subscribe snapshots atomic replay tail");

        hub.Publish(new AgentStreamFrame
        {
            SessionId = "s-ring",
            RunId = "run-ring",
            StepIndex = 1,
            Kind = AgentStreamEventKind.AssistantDelta,
            Timestamp = now,
            Text = "live-601",
        });
        hub.Publish(new AgentStreamFrame
        {
            SessionId = "s-ring",
            RunId = "run-ring",
            StepIndex = 1,
            Kind = AgentStreamEventKind.RunCompleted,
            Timestamp = now,
            Ok = true,
        });

        var live = new List<AgentStreamFrame>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var f in sub.ReadLiveAsync(cts.Token))
        {
            live.Add(f);
            if (live.Count == 2) break;
        }
        Require(live.Count == 2 && live[0].Seq == 601 && live[1].Seq == 602 && live[1].Kind == AgentStreamEventKind.RunCompleted,
            "ReadLiveAsync delivers post-subscribe frames with zero gap or duplicate");

        // Slow subscriber eviction on overflow
        using var slowSub = hub.Subscribe("s-evict", afterSeq: 0);
        for (var i = 0; i < AgentLiveStreamHub.SubscriberQueueCapacity + 16; i++)
        {
            hub.Publish(new AgentStreamFrame
            {
                SessionId = "s-evict",
                RunId = "run-evict",
                StepIndex = 1,
                Kind = AgentStreamEventKind.ReasoningDelta,
                Timestamp = now,
                Text = "x",
            });
        }

        var slowCount = 0;
        await foreach (var _ in slowSub.ReadLiveAsync(cts.Token))
        {
            slowCount++;
        }
        Require(slowCount < AgentLiveStreamHub.SubscriberQueueCapacity + 16,
            "slow subscriber channel is evicted and completed on overflow");

        // Dispose completes active reader cleanly
        using var subDispose = hub.Subscribe("s-dispose", afterSeq: 0);
        var readTask = Task.Run(async () =>
        {
            await foreach (var _ in subDispose.ReadLiveAsync(cts.Token)) { }
        });
        hub.Dispose();
        await readTask.WaitAsync(cts.Token);
    }

    private static async Task VerifyEmitterCoalescingAndReasoningPersistenceAsync()
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 10, 0, TimeSpan.Zero);
        using var hub = new AgentLiveStreamHub();
        using var emitter = new AgentStepStreamEmitter(hub, "s-emit", "run-e1", 1, () => now, TimeSpan.FromMilliseconds(45));

        emitter.EmitStepStarted();
        for (var i = 0; i < 6; i++)
        {
            await emitter.OnModelChunkAsync(new AgentModelStreamChunk(AgentModelStreamChunkKind.ReasoningDelta, Text: $"r{i};"));
        }

        // Wait once to confirm timer flushes coalesced reasoning before assistant arrives
        await Task.Delay(75);
        await emitter.OnModelChunkAsync(new AgentModelStreamChunk(AgentModelStreamChunkKind.AssistantDelta, Text: "Hello "));
        await emitter.OnModelChunkAsync(new AgentModelStreamChunk(AgentModelStreamChunkKind.AssistantDelta, Text: "World"));

        var response = new AgentModelResponse(
            true, ToolProtocolMode.NativeTools, "", "Hello World", [], 10, 5, null, null, null, null, ReasoningText: "r0;r1;r2;r3;r4;r5;");
        emitter.CompleteModelPhase(response, stepDurationMs: 120);

        var frames = hub.GetReplayFrames("s-emit", 0);
        var reasoningDeltas = frames.Where(f => f.Kind == AgentStreamEventKind.ReasoningDelta).ToArray();
        var assistantDeltas = frames.Where(f => f.Kind == AgentStreamEventKind.AssistantDelta).ToArray();
        Require(frames[0].Kind == AgentStreamEventKind.StepStarted, "StepStarted emitted first");
        Require(reasoningDeltas.Length >= 1 && reasoningDeltas.Length < 6
            && string.Concat(reasoningDeltas.Select(f => f.Text)) == "r0;r1;r2;r3;r4;r5;",
            "35ms coalescing merges rapid reasoning bursts cleanly without losing characters");
        Require(frames.Any(f => f.Kind == AgentStreamEventKind.ReasoningDone), "ReasoningDone emitted before assistant");
        Require(string.Concat(assistantDeltas.Select(f => f.Text)) == "Hello World"
            && frames[^1].Kind == AgentStreamEventKind.AssistantDone && frames[^1].DurationMs == 120,
            "AssistantDelta coalesced cleanly and AssistantDone carries step duration");

        // Persistence truncation guard (>32 KiB multibyte UTF-8)
        var repo = new PhaseAAgentSessionTests.InMemoryAgentSessionRepository();
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-emit", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
            TargetId = "local.container", Cwd = "/tmp/ws",
        }, now);

        var largeReasoning = new string('思', 12_000); // 36,000 UTF-8 bytes > 32 KiB
        AgentStepStreamEmitter.PersistReasoningIfAny(repo, "s-emit", "run-e1", largeReasoning, now);
        var rollout = repo.ReadRolloutPage(owner, "s-emit", 0, null, 20).Items;
        Require(rollout.Count == 1
            && rollout[0].Kind == AgentRolloutKind.Reasoning
            && rollout[0].Truncated
            && Encoding.UTF8.GetByteCount(rollout[0].ContentText) <= AgentRetentionPolicy.MaxToolOutputBytes,
            "PersistReasoningIfAny stores AgentRolloutKind.Reasoning safely capped at 32 KiB");
    }

    private static async Task VerifyLoopAndCoordinatorStreamingLifecycleAsync()
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 20, 0, TimeSpan.Zero);
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        using var hub = new AgentLiveStreamHub();
        var repo = new PhaseAAgentSessionTests.InMemoryAgentSessionRepository();
        var envRepo = new InMemoryEnvRepo();
        var suspRepo = new InMemorySuspensionRepo();
        var approvals = new ApprovalStore();
        var session = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-coord",
            ScopeKind = AgentScopeKind.WorkspaceOwner,
            ScopeKey = "workspace:owner",
            TargetId = "local.container",
            Cwd = "/tmp/ws",
            ApprovalGranularity = ApprovalGranularity.ToolLevel,
        }, now);

        var target = new StreamFakeTarget();
        var registry = new StreamFakeRegistry(target);
        var envBuilder = new EnvironmentSnapshotBuilder(envRepo, repo, () => now, () => ["/tmp/ws"]);
        var toolApprovals = new ToolApprovalCoordinator(
            suspRepo, repo, approvals, () => now, () => 1,
            () => new HashSet<string>(["admin"], StringComparer.Ordinal));

        var model = new StreamingScriptedModel(
        [
            new ScriptedTurn(
                ReasoningChunks: ["Thinking ", "step1"],
                AssistantChunks: [],
                ToolCalls:
                [
                    new AgentToolCall("tc-read", "read", "{\"path\":\"a.txt\"}"),
                    new AgentToolCall("tc-write", "write", "{\"path\":\"b.txt\",\"content\":\"hi\"}")
                ],
                FinalText: null),
            new ScriptedTurn(
                ReasoningChunks: ["Done checking"],
                AssistantChunks: ["Final ", "answer"],
                ToolCalls: [],
                FinalText: "Final answer")
        ]);

        var loop = new AgentExecutionLoop(repo, model, registry, envBuilder, toolApprovals, () => now, () => true, hub);
        var tools = BuiltinExecutionTools.CreateAll(target, new HashSet<string>(["read", "write"], StringComparer.Ordinal));
        var coordinator = new AgentSessionCoordinator(
            repo, () => now,
            dispatcher: new LoopDispatcher(loop, tools),
            toolApprovals: toolApprovals,
            resumeDispatcher: (sess, resumeRunId, susp, ticket, ct)
                => loop.ResumeAfterApprovalAsync(sess, resumeRunId, susp, ticket, "sys", tools, new AgentLoopOptions(), ct: ct),
            liveStream: hub);

        var accepted = await coordinator.PromptAsync(owner, session.SessionId, "do work", "web", "k-stream-1");
        Require(accepted.Accepted, "Prompt accepted");
        await coordinator.WaitForActiveRunIdleAsync(session.SessionId);

        var waiting = suspRepo.ListWaiting();
        Require(waiting.Count == 1, "serial write suspended for approval");

        var framesBeforeApprove = hub.GetReplayFrames(session.SessionId, 0);
        Require(framesBeforeApprove.Any(f => f.Kind == AgentStreamEventKind.RunStarted)
            && framesBeforeApprove.Any(f => f.Kind == AgentStreamEventKind.ReasoningDone)
            && framesBeforeApprove.Any(f => f.Kind == AgentStreamEventKind.ToolCallCompleted && f.ToolName == "read" && f.Ok == true)
            && framesBeforeApprove.Any(f => f.Kind == AgentStreamEventKind.ApprovalWaiting && f.ToolName == "write")
            && !framesBeforeApprove.Any(f => f.Kind == AgentStreamEventKind.RunCompleted),
            "suspended turn emits RunStarted, ReasoningDone, read ToolCallCompleted, ApprovalWaiting without RunCompleted");

        var resumeDecision = await coordinator.DecideAndResumeToolSuspensionAsync(
            waiting[0].SuspensionId, approved: true, approver: "admin", approverRole: "owner", isLiveApprover: true);
        Require(resumeDecision.Ok, "approved resume succeeded");

        var allFrames = hub.GetReplayFrames(session.SessionId, 0);
        Require(allFrames.Any(f => f.Kind == AgentStreamEventKind.ToolCallCompleted && f.ToolName == "write" && f.Ok == true && f.AutoApproved == false)
            && allFrames.Any(f => f.Kind == AgentStreamEventKind.AssistantDone)
            && allFrames[^1].Kind == AgentStreamEventKind.RunCompleted,
            "approved resume emits write ToolCallCompleted, AssistantDone, and RunCompleted");

        var rollout = repo.ReadRolloutPage(owner, session.SessionId, 0, null, 100).Items;
        Require(rollout.Count(e => e.Kind == AgentRolloutKind.Reasoning) == 2,
            "step reasoning persisted twice into rollout entries");

        // FullAccess emits AutoApproved = true on high-risk tool + approval rejection emits RunFailed
        var faSession = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-fa", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
            TargetId = "local.container", Cwd = "/tmp/ws", ApprovalGranularity = ApprovalGranularity.FullAccess,
        }, now);
        model.Enqueue(new ScriptedTurn([], [], [new AgentToolCall("tc-fa", "write", "{\"path\":\"c.txt\",\"content\":\"ok\"}")], null));
        model.Enqueue(new ScriptedTurn([], ["fa-ok"], [], "fa-ok"));
        await coordinator.PromptAsync(owner, faSession.SessionId, "go fa", "web", "k-stream-fa");
        await coordinator.WaitForActiveRunIdleAsync(faSession.SessionId);
        var faFrames = hub.GetReplayFrames(faSession.SessionId, 0);
        Require(faFrames.Any(f => f.Kind == AgentStreamEventKind.ToolCallCompleted && f.ToolName == "write" && f.AutoApproved == true)
            && faFrames[^1].Kind == AgentStreamEventKind.RunCompleted,
            "FullAccess emits AutoApproved=true on high-risk ToolCallCompleted");

        // Cancellation emits RunCancelled
        var cancelSession = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-cancel", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
            TargetId = "local.container", Cwd = "/tmp/ws",
        }, now);
        var delayGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingModel = new BlockingCancelModel(delayGate);
        var cancelLoop = new AgentExecutionLoop(repo, blockingModel, registry, envBuilder, toolApprovals, () => now, () => false, hub);
        var cancelCoord = new AgentSessionCoordinator(repo, () => now, dispatcher: new LoopDispatcher(cancelLoop, tools), liveStream: hub);
        await cancelCoord.PromptAsync(owner, cancelSession.SessionId, "cancel me", "web", "k-stream-cancel");
        await blockingModel.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopped = await cancelCoord.StopRunAsync(owner, cancelSession.SessionId, "user_stop");
        Require(stopped, "StopRunAsync returned true");
        var cancelFrames = hub.GetReplayFrames(cancelSession.SessionId, 0);
        Require(cancelFrames.Any(f => f.Kind == AgentStreamEventKind.RunCancelled),
            "StopRunAsync emits RunCancelled live stream frame");
    }

    private sealed record ScriptedTurn(
        string[] ReasoningChunks,
        string[] AssistantChunks,
        IReadOnlyList<AgentToolCall> ToolCalls,
        string? FinalText);

    private sealed class StreamingScriptedModel(IEnumerable<ScriptedTurn> initial) : IAgentModelClient
    {
        private readonly Queue<ScriptedTurn> _turns = new(initial);
        public void Enqueue(ScriptedTurn turn) => _turns.Enqueue(turn);

        public Task<AgentModelResponse> CompleteAgentTurnAsync(AgentModelRequest request, CancellationToken ct = default)
            => StreamAgentTurnAsync(request, _ => ValueTask.CompletedTask, ct);

        public async Task<AgentModelResponse> StreamAgentTurnAsync(
            AgentModelRequest request, Func<AgentModelStreamChunk, ValueTask> onChunk, CancellationToken ct = default)
        {
            var turn = _turns.Dequeue();
            foreach (var r in turn.ReasoningChunks)
                await onChunk(new AgentModelStreamChunk(AgentModelStreamChunkKind.ReasoningDelta, Text: r));
            foreach (var a in turn.AssistantChunks)
                await onChunk(new AgentModelStreamChunk(AgentModelStreamChunkKind.AssistantDelta, Text: a));
            for (var i = 0; i < turn.ToolCalls.Count; i++)
            {
                var c = turn.ToolCalls[i];
                await onChunk(new AgentModelStreamChunk(
                    AgentModelStreamChunkKind.ToolCallDelta,
                    ToolIndex: i,
                    ToolCallId: c.CallId,
                    ToolName: c.ToolName,
                    ArgumentsDelta: c.ArgumentsJson));
            }
            return new AgentModelResponse(
                true, ToolProtocolMode.NativeTools, "", turn.FinalText, turn.ToolCalls, 10, 5, null, null, null, null,
                ReasoningText: turn.ReasoningChunks.Length > 0 ? string.Concat(turn.ReasoningChunks) : null);
        }
    }

    private sealed class BlockingCancelModel(TaskCompletionSource wait) : IAgentModelClient
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<AgentModelResponse> CompleteAgentTurnAsync(AgentModelRequest request, CancellationToken ct = default)
            => StreamAgentTurnAsync(request, _ => ValueTask.CompletedTask, ct);

        public async Task<AgentModelResponse> StreamAgentTurnAsync(
            AgentModelRequest request, Func<AgentModelStreamChunk, ValueTask> onChunk, CancellationToken ct = default)
        {
            Entered.TrySetResult();
            await wait.Task.WaitAsync(ct);
            return new AgentModelResponse(true, ToolProtocolMode.NativeTools, "", "unreachable", [], 1, 1, null, null, null, null);
        }
    }

    private sealed class LoopDispatcher(AgentExecutionLoop loop, IReadOnlyList<IAgentTool> tools) : IAgentRunDispatcher
    {
        public async ValueTask<AgentRunResult> DispatchRunAsync(
            AgentRunContext context, Func<IReadOnlyList<AgentInputQueueItem>> drainSteerInputs, CancellationToken ct)
        {
            var r = await loop.RunTurnAsync(context.Session, context.RunId, "sys", tools, new AgentLoopOptions(), drainSteerInputs, ct);
            return new AgentRunResult(r.Ok, r.Cancelled, r.Summary, r.Suspended, r.ErrorCode);
        }
    }

    private sealed class StreamFakeTarget : IExecutionTarget
    {
        public string TargetId => "local.container";
        public ExecutionTargetCapabilities Capabilities => new(true, true, true, true, true, false);
        public ValueTask<ExecutionBinding> BindAsync(string cwd, CancellationToken ct = default)
            => ValueTask.FromResult(new ExecutionBinding(TargetId, cwd, "bash", 1, cwd));
        public ValueTask<TargetFileReadResult> ReadFileAsync(ExecutionBinding b, string p, int m, CancellationToken ct = default)
            => ValueTask.FromResult(new TargetFileReadResult(true, "read:" + p, 10, false, null));
        public ValueTask<TargetFileWriteResult> WriteFileAsync(ExecutionBinding b, string p, string c, CancellationToken ct = default)
            => ValueTask.FromResult(new TargetFileWriteResult(true, c.Length, null));
        public ValueTask<TargetFileWriteResult> EditFileAsync(ExecutionBinding b, string p, string o, string n, bool r, CancellationToken ct = default)
            => ValueTask.FromResult(new TargetFileWriteResult(true, 1, null));
        public ValueTask<TargetProcessStartResult> StartCommandAsync(ExecutionBinding b, string c, string? w, TimeSpan t, bool bg, CancellationToken ct = default)
            => ValueTask.FromResult(new TargetProcessStartResult(true, null, 0, "ok", "", true, false, null));
        public ValueTask<TargetProcessIoResult> WriteStdinAsync(ExecutionBinding b, string h, string? i, bool cs, TimeSpan t, CancellationToken ct = default)
            => ValueTask.FromResult(new TargetProcessIoResult(true, true, 0, "", "", false, null));
        public ValueTask<bool> TerminateProcessAsync(ExecutionBinding b, string h, CancellationToken ct = default)
            => ValueTask.FromResult(true);
        public ValueTask<WorkspaceDiscoveryResult> DiscoverWorkspaceAsync(ExecutionBinding b, IReadOnlyList<string> r, CancellationToken ct = default)
            => ValueTask.FromResult(new WorkspaceDiscoveryResult([], null, "h1", false, null));
    }

    private sealed class StreamFakeRegistry(IExecutionTarget target) : IExecutionTargetRegistry
    {
        public bool TryGet(string targetId, out IExecutionTarget? found)
        {
            found = string.Equals(targetId, target.TargetId, StringComparison.Ordinal) ? target : null;
            return found is not null;
        }
        public IReadOnlyList<BotAgent.Services.Agent.ExecutionTargetDescriptor> ListDescriptors() => [];
    }

    private sealed class InMemorySuspensionRepo : IToolSuspensionRepository
    {
        private readonly ConcurrentDictionary<string, ToolSuspensionState> _rows = new(StringComparer.Ordinal);
        public ToolSuspensionState CreateWaiting(ToolSuspensionState s, DateTimeOffset now) => _rows[s.SuspensionId] = s;
        public ToolSuspensionState? GetBySuspensionId(string id) => _rows.GetValueOrDefault(id);
        public ToolSuspensionState? GetByApprovalRequestId(string req) => _rows.Values.FirstOrDefault(x => x.ApprovalRequestId == req);
        public IReadOnlyList<ToolSuspensionState> ListWaiting(int limit = 100) => _rows.Values.Where(x => x.State == ToolSuspensionStatus.Waiting).Take(limit).ToArray();
        public IReadOnlyList<ToolSuspensionState> ListBySession(string sid, int limit = 50) => _rows.Values.Where(x => x.SessionId == sid).Take(limit).ToArray();
        public bool TryTransitionState(string id, ToolSuspensionStatus exp, ToolSuspensionStatus next, DateTimeOffset now)
        {
            if (!_rows.TryGetValue(id, out var cur) || cur.State != exp) return false;
            _rows[id] = cur with { State = next, DecidedUnix = now.ToUnixTimeSeconds() };
            return true;
        }
        public int ExpireOverdue(DateTimeOffset now) => 0;
        public int ReconcileRestartStates(DateTimeOffset now) => 0;
    }

    private sealed class InMemoryEnvRepo : IEnvSnapshotRepository
    {
        private readonly List<EnvironmentSnapshot> _rows = [];
        public EnvironmentSnapshot? GetLatest(string sid, int epoch) => _rows.LastOrDefault(x => x.SessionId == sid && x.CompactionEpoch == epoch);
        public EnvironmentSnapshot Record(EnvironmentSnapshot snap, DateTimeOffset now) { _rows.Add(snap); return snap; }
        public IReadOnlyList<EnvironmentSnapshot> ListBySession(string sid, int limit = 20) => _rows.Where(x => x.SessionId == sid).ToArray();
    }

    private static void Require(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("ASSERTION FAILED: " + label);
    }
}
