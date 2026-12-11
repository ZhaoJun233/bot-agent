using System.Collections.Concurrent;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Permissions;
using BotAgent.Domain.Ports;
using BotAgent.Engine.Agent;

namespace BotAgent.EngineProbe;

internal static class PhaseBExecutionLoopTests
{
    public static async Task RunAsync()
    {
        await VerifyNativeParallelVsExclusiveAndFallbackAsync();
        await VerifyEnvSnapshotDeduplicationAndEpochAsync();
        await VerifyToolLevelSuspendApproveResumeAndTaskPreGateAsync();
        await VerifyMultiHighRiskBatchZeroOrphanToolCallAsync();
        await VerifyResumeSlotCapAndStopCancellationAsync();
        await VerifyConcurrentApprovalDuringSuspendingRunUnwindAsync();
        await VerifyConcurrentApprovalFailClosedGuardsAsync();
        await VerifyBindingNonDriftGuardAsync();
        await VerifyFullAccessAutoApproveAndInFlightSuspensionPreservationAsync();
    }

    private static async Task VerifyNativeParallelVsExclusiveAndFallbackAsync()
    {
        var now = new DateTimeOffset(2026, 12, 4, 14, 0, 0, TimeSpan.Zero);
        var repo = new PhaseAAgentSessionTests.InMemoryAgentSessionRepository();
        var envRepo = new InMemoryEnvRepo();
        var suspRepo = new InMemorySuspensionRepo();
        var approvals = new ApprovalStore();
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        var session = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-b1",
            ScopeKind = AgentScopeKind.WorkspaceOwner,
            ScopeKey = "workspace:owner",
            TargetId = "local.container",
            Cwd = "/tmp/ws",
        }, now);

        var target = new FakeExecutionTarget();
        var registry = new InMemoryTargetRegistry(target);
        var envBuilder = new EnvironmentSnapshotBuilder(envRepo, repo, () => now, () => ["/tmp/ws"]);
        var toolApprovals = new ToolApprovalCoordinator(suspRepo, repo, approvals, () => now);
        var model = new ScriptedAgentModel(
        [
            // Step 1: 2 read-only calls (parallel) + invalid bash call (pre-check fails)
            new AgentModelResponse(true, ToolProtocolMode.JsonFallback, "upstream_tools_unsupported_http_400", null,
                [
                    new AgentToolCall("c1", "read", "{\"path\":\"a.txt\"}"),
                    new AgentToolCall("c2", "read", "{\"path\":\"b.txt\"}"),
                    new AgentToolCall("c3", "bash", "{}")
                ], 20, 10, null, null, null, null),
            // Step 2: final answer
            new AgentModelResponse(true, ToolProtocolMode.NativeTools, "", "all done", [], 15, 5, null, null, null, null),
        ]);

        var loop = new AgentExecutionLoop(repo, model, registry, envBuilder, toolApprovals, () => now, () => false);
        var tools = BuiltinExecutionTools.CreateAll(target, new HashSet<string>(["read", "bash"], StringComparer.Ordinal));
        var res = await loop.RunTurnAsync(session, "run-1", "sys", tools, new AgentLoopOptions());

        var attempts = repo.ListAttempts(owner, session.SessionId);
        var rollout = repo.ReadRolloutPage(owner, session.SessionId, 0, null, 100).Items;
        Require(res.Ok && res.Summary == "all done", "loop finishes with final answer");
        Require(target.ReadCallCount == 2 && target.BashCallCount == 0, "parallel read-only ran; invalid bash blocked by TryPrepare");
        Require(attempts.Count == 2 && attempts[0].ProtocolMode == ToolProtocolMode.JsonFallback
            && attempts[0].FallbackReason == "upstream_tools_unsupported_http_400",
            "observable JSON fallback and reason recorded in agent_model_attempts");
        Require(rollout.Any(e => e.Kind == AgentRolloutKind.ToolResult && e.ToolCallId == "c3" && e.ContentText.Contains("invalid_arguments")),
            "invalid TryPrepare recorded without invoking execution target");
    }

    private static async Task VerifyEnvSnapshotDeduplicationAndEpochAsync()
    {
        var now = new DateTimeOffset(2026, 12, 4, 14, 10, 0, TimeSpan.Zero);
        var repo = new PhaseAAgentSessionTests.InMemoryAgentSessionRepository();
        var envRepo = new InMemoryEnvRepo();
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        var session = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-b2", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
            TargetId = "local.container", Cwd = "/tmp/ws",
        }, now);

        var target = new FakeExecutionTarget();
        var builder = new EnvironmentSnapshotBuilder(envRepo, repo, () => now, () => ["/tmp/ws"]);
        var binding = await target.BindAsync("/tmp/ws");

        var (s1, changed1) = await builder.EnsureFreshSnapshotAsync(session, "r1", target, binding, ["read"]);
        var (s2, changed2) = await builder.EnsureFreshSnapshotAsync(session, "r2", target, binding, ["read"]);
        var nextEpoch = session with { CompactionEpoch = 1 };
        var (s3, changed3) = await builder.EnsureFreshSnapshotAsync(nextEpoch, "r3", target, binding, ["read"]);

        Require(changed1 && !changed2 && changed3 && envRepo.ListBySession(session.SessionId).Count == 2
            && s1.FingerprintSha256 == s2.FingerprintSha256 && s1.FingerprintSha256 != s3.FingerprintSha256,
            "deterministic EnvironmentSnapshot skips unchanged repeat and emits new snapshot on Compaction epoch boundary");
    }

    private static async Task VerifyToolLevelSuspendApproveResumeAndTaskPreGateAsync()
    {
        var now = new DateTimeOffset(2026, 12, 4, 14, 20, 0, TimeSpan.Zero);
        var repo = new PhaseAAgentSessionTests.InMemoryAgentSessionRepository();
        var envRepo = new InMemoryEnvRepo();
        var suspRepo = new InMemorySuspensionRepo();
        var approvals = new ApprovalStore();
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        var session = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-b3", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
            TargetId = "local.container", Cwd = "/tmp/ws", ApprovalGranularity = ApprovalGranularity.ToolLevel,
        }, now);

        var target = new FakeExecutionTarget();
        var registry = new InMemoryTargetRegistry(target);
        var envBuilder = new EnvironmentSnapshotBuilder(envRepo, repo, () => now, () => ["/tmp/ws"]);
        var toolApprovals = new ToolApprovalCoordinator(
            suspRepo, repo, approvals, () => now, () => 1,
            () => new HashSet<string>(["admin"], StringComparer.Ordinal));
        var model = new ScriptedAgentModel(
        [
            new AgentModelResponse(true, ToolProtocolMode.NativeTools, "", null,
                [new AgentToolCall("call-w1", "write", "{\"path\":\"out.txt\",\"content\":\"hello\"}")], 10, 5, null, null, null, null),
            new AgentModelResponse(true, ToolProtocolMode.NativeTools, "", "write finished", [], 10, 5, null, null, null, null),
        ]);

        var loop = new AgentExecutionLoop(repo, model, registry, envBuilder, toolApprovals, () => now, () => true);
        var tools = BuiltinExecutionTools.CreateAll(target, new HashSet<string>(["read", "write"], StringComparer.Ordinal));

        var coordinator = new AgentSessionCoordinator(
            repo, () => now,
            toolApprovals: toolApprovals,
            resumeDispatcher: (sess, runId, susp, ticket, ct) =>
                loop.ResumeAfterApprovalAsync(sess, runId, susp, ticket, "sys", tools, new AgentLoopOptions(), ct: ct));

        var suspendRes = await loop.RunTurnAsync(session, "r-w1", "sys", tools, new AgentLoopOptions());
        Require(suspendRes.Suspended && suspendRes.SuspensionId is not null && target.WriteCallCount == 0,
            "ToolLevel suspends write tool with zero execution");

        var resumed = await coordinator.DecideAndResumeToolSuspensionAsync(
            suspendRes.SuspensionId!, approved: true, approver: "admin", approverRole: "owner", isLiveApprover: true);
        Require(resumed.Ok && target.WriteCallCount == 1,
            "DecideAndResume executes approved tool once on frozen ExecutionBinding and completes");

        // TaskPreGate compatibility toggle bypasses per-tool suspension
        var preGateSession = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-b3-pre", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
            TargetId = "local.container", Cwd = "/tmp/ws", ApprovalGranularity = ApprovalGranularity.TaskPreGate,
        }, now);
        var preModel = new ScriptedAgentModel(
        [
            new AgentModelResponse(true, ToolProtocolMode.NativeTools, "", null,
                [new AgentToolCall("call-w2", "write", "{\"path\":\"out2.txt\",\"content\":\"hi\"}")], 10, 5, null, null, null, null),
            new AgentModelResponse(true, ToolProtocolMode.NativeTools, "", "pregate ok", [], 10, 5, null, null, null, null),
        ]);
        var preLoop = new AgentExecutionLoop(repo, preModel, registry, envBuilder, toolApprovals, () => now, () => true);
        var preRes = await preLoop.RunTurnAsync(preGateSession, "r-pre", "sys", tools, new AgentLoopOptions());
        Require(preRes.Ok && !preRes.Suspended && target.WriteCallCount == 2,
            "TaskPreGate compatibility toggle bypasses tool-level suspension");
    }

    private static async Task VerifyMultiHighRiskBatchZeroOrphanToolCallAsync()
    {
        var now = new DateTimeOffset(2026, 12, 5, 11, 0, 0, TimeSpan.Zero);
        var repo = new PhaseAAgentSessionTests.InMemoryAgentSessionRepository();
        var envRepo = new InMemoryEnvRepo();
        var suspRepo = new InMemorySuspensionRepo();
        var approvals = new ApprovalStore();
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        var session = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-b-multi-hr", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
            TargetId = "local.container", Cwd = "/tmp/ws", ApprovalGranularity = ApprovalGranularity.ToolLevel,
        }, now);

        var target = new FakeExecutionTarget();
        var registry = new InMemoryTargetRegistry(target);
        var envBuilder = new EnvironmentSnapshotBuilder(envRepo, repo, () => now, () => ["/tmp/ws"]);
        var toolApprovals = new ToolApprovalCoordinator(
            suspRepo, repo, approvals, () => now, () => 1,
            () => new HashSet<string>(["admin"], StringComparer.Ordinal));
        var model = new ScriptedAgentModel(
        [
            // Single step emits 2 high-risk tool calls: write + bash
            new AgentModelResponse(true, ToolProtocolMode.NativeTools, "", null,
                [
                    new AgentToolCall("call-hr-1", "write", "{\"path\":\"m.txt\",\"content\":\"v1\"}"),
                    new AgentToolCall("call-hr-2", "bash", "{\"command\":\"echo hi\"}"),
                ], 10, 5, null, null, null, null),
            new AgentModelResponse(true, ToolProtocolMode.NativeTools, "", "multi-hr-resumed", [], 10, 5, null, null, null, null),
        ]);

        var loop = new AgentExecutionLoop(repo, model, registry, envBuilder, toolApprovals, () => now, () => true);
        var tools = BuiltinExecutionTools.CreateAll(target, new HashSet<string>(["write", "bash"], StringComparer.Ordinal));
        var coordinator = new AgentSessionCoordinator(
            repo, () => now,
            toolApprovals: toolApprovals,
            resumeDispatcher: (sess, runId, susp, ticket, ct) =>
                loop.ResumeAfterApprovalAsync(sess, runId, susp, ticket, "sys", tools, new AgentLoopOptions(), ct: ct));

        var suspRes = await loop.RunTurnAsync(session, "r-m1", "sys", tools, new AgentLoopOptions());
        var rolloutWhileSuspended = repo.ReadRolloutPage(owner, session.SessionId, 0, null, 100).Items;
        var callsWhileSuspended = rolloutWhileSuspended.Where(e => e.Kind == AgentRolloutKind.ToolCall).ToArray();
        var resultsWhileSuspended = rolloutWhileSuspended.Where(e => e.Kind == AgentRolloutKind.ToolResult).ToArray();
        Require(suspRes.Suspended
            && callsWhileSuspended.Length == 1
            && callsWhileSuspended[0].ToolCallId == "call-hr-1"
            && resultsWhileSuspended.Length == 0,
            "P1-3 Suspending first high-risk call in a multi-high-risk batch writes zero orphan trailing tool_calls");

        var resumed = await coordinator.DecideAndResumeToolSuspensionAsync(
            suspRes.SuspensionId!, approved: true, approver: "admin", approverRole: "owner", isLiveApprover: true);
        var rolloutAfterResume = repo.ReadRolloutPage(owner, session.SessionId, 0, null, 100).Items;
        var finalCalls = rolloutAfterResume.Where(e => e.Kind == AgentRolloutKind.ToolCall).ToArray();
        var finalResults = rolloutAfterResume.Where(e => e.Kind == AgentRolloutKind.ToolResult).ToArray();
        Require(resumed.Ok
            && finalCalls.Length == 1
            && finalResults.Length == 1
            && finalCalls[0].ToolCallId == finalResults[0].ToolCallId,
            "P1-3 After resume every persisted tool_call has a 1:1 matching tool_result");
    }

    private static async Task VerifyResumeSlotCapAndStopCancellationAsync()
    {
        var now = new DateTimeOffset(2026, 12, 5, 11, 30, 0, TimeSpan.Zero);
        var repo = new PhaseAAgentSessionTests.InMemoryAgentSessionRepository();
        var suspRepo = new InMemorySuspensionRepo();
        var approvals = new ApprovalStore();
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        var busySess = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-b-cap-1", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
            TargetId = "local.container", Cwd = "/tmp/ws",
        }, now);
        var suspSess = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-b-cap-2", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
            TargetId = "local.container", Cwd = "/tmp/ws",
        }, now);

        var toolApprovals = new ToolApprovalCoordinator(
            suspRepo, repo, approvals, () => now, () => 1,
            () => new HashSet<string>(["admin"], StringComparer.Ordinal));
        var waiting = toolApprovals.SuspendForApproval(
            suspSess, "r-orig", 1,
            new AgentToolCall("tc-cap", "write", "{\"path\":\"x.txt\",\"content\":\"1\"}"),
            "{\"path\":\"x.txt\",\"content\":\"1\"}",
            new ExecutionBinding("local.container", "/tmp/ws", "bash", 1, "/tmp/ws"));

        var busyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var busyRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeCancelledTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var coordinator = new AgentSessionCoordinator(
            repo, () => now,
            dispatcher: new DelegateDispatcher(async (ctx, _, ct) =>
            {
                busyStarted.TrySetResult();
                await busyRelease.Task.WaitAsync(ct);
                return new AgentRunResult(true, false, "busy-finished");
            }),
            maxActiveRuns: 1,
            toolApprovals: toolApprovals,
            resumeDispatcher: async (_, _, _, _, ct) =>
            {
                resumeStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                    return new AgentLoopResult(true, false, false, null, "never");
                }
                catch (OperationCanceledException)
                {
                    resumeCancelledTcs.TrySetResult();
                    throw;
                }
            });

        var p1 = await coordinator.PromptAsync(owner, busySess.SessionId, "occupy slot", "web", "idem-cap");
        await busyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Require(p1.Accepted, "first session occupies maxActiveRuns=1 slot");

        // Attempting to resume while global slots are full must fail cleanly WITHOUT consuming the waiting approval!
        var capReject = await coordinator.DecideAndResumeToolSuspensionAsync(
            waiting.SuspensionId, approved: true, approver: "admin", approverRole: "owner", isLiveApprover: true);
        var stillWaiting = toolApprovals.Find(waiting.SuspensionId);
        Require(!capReject.Ok
            && capReject.ReasonCode == "max_active_runs_reached"
            && stillWaiting is { State: ToolSuspensionStatus.Waiting },
            "P1-2 DecideAndResume enforces _maxActiveRuns and preserves waiting suspension on rejection");

        busyRelease.TrySetResult();
        await coordinator.WaitForActiveRunIdleAsync(busySess.SessionId).WaitAsync(TimeSpan.FromSeconds(5));

        var resumeTask = coordinator.DecideAndResumeToolSuspensionAsync(
            waiting.SuspensionId, approved: true, approver: "admin", approverRole: "owner", isLiveApprover: true).AsTask();
        await resumeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stopped = await coordinator.StopRunAsync(owner, suspSess.SessionId, "operator_abort");
        await resumeCancelledTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var resumeOutcome = await resumeTask.WaitAsync(TimeSpan.FromSeconds(5));
        Require(stopped && !resumeOutcome.Ok && repo.GetSession(owner, suspSess.SessionId)!.ActiveRunId is null,
            "P1-2 StopRunAsync cancels registered resumed run and clears active_run_id");
    }

    private static async Task VerifyConcurrentApprovalDuringSuspendingRunUnwindAsync()
    {
        var now = new DateTimeOffset(2026, 12, 10, 14, 0, 0, TimeSpan.Zero);
        var repo = new PhaseAAgentSessionTests.InMemoryAgentSessionRepository();
        var suspRepo = new InMemorySuspensionRepo();
        var approvals = new ApprovalStore();
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        var session = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-b-nb1-ok", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
            TargetId = "local.container", Cwd = "/tmp/ws",
        }, now);

        var toolApprovals = new ToolApprovalCoordinator(
            suspRepo, repo, approvals, () => now, () => 1,
            () => new HashSet<string>(["admin"], StringComparer.Ordinal));
        var waitingCreated = new TaskCompletionSource<ToolSuspensionState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowUnwind = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeCalls = 0;

        var coordinator = new AgentSessionCoordinator(
            repo, () => now,
            dispatcher: new DelegateDispatcher(async (ctx, _, ct) =>
            {
                var susp = toolApprovals.SuspendForApproval(
                    ctx.Session, ctx.RunId, 1,
                    new AgentToolCall("tc-nb1", "write", "{\"path\":\"ok.txt\",\"content\":\"1\"}"),
                    "{\"path\":\"ok.txt\",\"content\":\"1\"}",
                    new ExecutionBinding("local.container", "/tmp/ws", "bash", 1, "/tmp/ws"));
                waitingCreated.TrySetResult(susp);
                await allowUnwind.Task.WaitAsync(ct);
                return new AgentRunResult(true, false, string.Empty, Suspended: true);
            }),
            maxActiveRuns: 1,
            toolApprovals: toolApprovals,
            resumeDispatcher: (_, _, _, _, _) =>
            {
                Interlocked.Increment(ref resumeCalls);
                return ValueTask.FromResult(new AgentLoopResult(true, false, false, null, "resumed-ok"));
            });

        var prompt = await coordinator.PromptAsync(owner, session.SessionId, "trigger write", "web", "idem-nb1-ok");
        Require(prompt.Accepted, "NB1 positive: initial prompt accepted");
        var created = await waitingCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Approve concurrently from two callers while the suspending run still holds the sole slot and DB active_run_id.
        var decide1 = coordinator.DecideAndResumeToolSuspensionAsync(
            created.ApprovalRequestId, approved: true, approver: "admin", approverRole: "owner", isLiveApprover: true).AsTask();
        var decide2 = coordinator.DecideAndResumeToolSuspensionAsync(
            created.ApprovalRequestId, approved: true, approver: "admin", approverRole: "owner", isLiveApprover: true).AsTask();
        allowUnwind.TrySetResult();

        var results = await Task.WhenAll(decide1, decide2).WaitAsync(TimeSpan.FromSeconds(5));
        var succeeded = results.Count(r => r.Ok);
        var rejected = results.Single(r => !r.Ok);
        var finalSusp = toolApprovals.Find(created.SuspensionId);
        Require(succeeded == 1
            && (rejected.ReasonCode is "session_busy" or "approval_not_pending")
            && resumeCalls == 1
            && finalSusp is { State: ToolSuspensionStatus.Approved }
            && repo.GetSession(owner, session.SessionId)!.ActiveRunId is null,
            "NB1 positive: concurrent approvals wait for same suspending run unwind, resume exactly once at maxActiveRuns=1, and reject duplicate");
    }

    private static async Task VerifyConcurrentApprovalFailClosedGuardsAsync()
    {
        var now = new DateTimeOffset(2026, 12, 10, 14, 5, 0, TimeSpan.Zero);
        var repo = new PhaseAAgentSessionTests.InMemoryAgentSessionRepository();
        var suspRepo = new InMemorySuspensionRepo();
        var approvals = new ApprovalStore();
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        var session = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-b-nb1-neg", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
            TargetId = "local.container", Cwd = "/tmp/ws",
        }, now);

        var toolApprovals = new ToolApprovalCoordinator(
            suspRepo, repo, approvals, () => now, () => 1,
            () => new HashSet<string>(["admin"], StringComparer.Ordinal));
        var unrelatedWaiting = toolApprovals.SuspendForApproval(
            session, "r-unrelated-prior", 1,
            new AgentToolCall("tc-nb1-other", "write", "{\"path\":\"other.txt\",\"content\":\"1\"}"),
            "{\"path\":\"other.txt\",\"content\":\"1\"}",
            new ExecutionBinding("local.container", "/tmp/ws", "bash", 1, "/tmp/ws"));

        var activeWaitingCreated = new TaskCompletionSource<ToolSuspensionState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowUnwind = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeCalls = 0;

        var coordinator = new AgentSessionCoordinator(
            repo, () => now,
            dispatcher: new DelegateDispatcher(async (ctx, _, ct) =>
            {
                var susp = toolApprovals.SuspendForApproval(
                    ctx.Session, ctx.RunId, 1,
                    new AgentToolCall("tc-nb1-stuck", "write", "{\"path\":\"stuck.txt\",\"content\":\"1\"}"),
                    "{\"path\":\"stuck.txt\",\"content\":\"1\"}",
                    new ExecutionBinding("local.container", "/tmp/ws", "bash", 1, "/tmp/ws"));
                activeWaitingCreated.TrySetResult(susp);
                await allowUnwind.Task.WaitAsync(ct);
                return new AgentRunResult(true, false, string.Empty, Suspended: true);
            }),
            toolApprovals: toolApprovals,
            resumeDispatcher: (_, _, _, _, _) =>
            {
                Interlocked.Increment(ref resumeCalls);
                return ValueTask.FromResult(new AgentLoopResult(true, false, false, null, "resumed-after-unwind"));
            },
            suspendingRunDrainTimeout: TimeSpan.FromMilliseconds(120));

        var prompt = await coordinator.PromptAsync(owner, session.SessionId, "occupy session", "web", "idem-nb1-neg");
        Require(prompt.Accepted, "NB1 negative: active run started");
        var activeSusp = await activeWaitingCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 1. Unrelated runId must fail closed immediately without consuming waiting approval.
        var unrelatedReject = await coordinator.DecideAndResumeToolSuspensionAsync(
            unrelatedWaiting.SuspensionId, approved: true, approver: "admin", approverRole: "owner", isLiveApprover: true);
        Require(!unrelatedReject.Ok
            && unrelatedReject.ReasonCode == "session_busy"
            && toolApprovals.Find(unrelatedWaiting.SuspensionId) is { State: ToolSuspensionStatus.Waiting },
            "NB1 negative: unrelated active run rejects approval immediately as session_busy and preserves waiting state");

        // 2. Same runId that fails to unwind within bounded timeout must fail closed without consuming approval.
        var timeoutReject = await coordinator.DecideAndResumeToolSuspensionAsync(
            activeSusp.SuspensionId, approved: true, approver: "admin", approverRole: "owner", isLiveApprover: true);
        Require(!timeoutReject.Ok
            && timeoutReject.ReasonCode == "session_busy"
            && resumeCalls == 0
            && toolApprovals.Find(activeSusp.SuspensionId) is { State: ToolSuspensionStatus.Waiting },
            "NB1 negative: bounded drain timeout fails closed as session_busy and preserves waiting approval");

        // 3. Caller cancellation aborts wait and preserves waiting approval.
        using var cancelCts = new CancellationTokenSource();
        cancelCts.Cancel();
        var cancelled = false;
        try
        {
            await coordinator.DecideAndResumeToolSuspensionAsync(
                activeSusp.SuspensionId, approved: true, approver: "admin", approverRole: "owner", isLiveApprover: true, ct: cancelCts.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        Require(cancelled && toolApprovals.Find(activeSusp.SuspensionId) is { State: ToolSuspensionStatus.Waiting },
            "NB1 negative: caller cancellation aborts bounded wait and preserves waiting approval");

        // 4. Once the suspending run finally exits, the preserved approval still succeeds cleanly.
        allowUnwind.TrySetResult();
        await coordinator.WaitForActiveRunIdleAsync(session.SessionId).WaitAsync(TimeSpan.FromSeconds(5));
        var recovered = await coordinator.DecideAndResumeToolSuspensionAsync(
            activeSusp.SuspensionId, approved: true, approver: "admin", approverRole: "owner", isLiveApprover: true);
        Require(recovered.Ok && resumeCalls == 1,
            "NB1 recovery: preserved waiting approval succeeds once suspending run finishes unwinding");
    }

    private sealed class DelegateDispatcher(Func<AgentRunContext, Func<IReadOnlyList<AgentInputQueueItem>>, CancellationToken, ValueTask<AgentRunResult>> fn) : IAgentRunDispatcher
    {
        public ValueTask<AgentRunResult> DispatchRunAsync(AgentRunContext context, Func<IReadOnlyList<AgentInputQueueItem>> drainSteerInputs, CancellationToken ct)
            => fn(context, drainSteerInputs, ct);
    }

    private static async Task VerifyBindingNonDriftGuardAsync()
    {
        var now = new DateTimeOffset(2026, 12, 4, 14, 30, 0, TimeSpan.Zero);
        var repo = new PhaseAAgentSessionTests.InMemoryAgentSessionRepository();
        var envRepo = new InMemoryEnvRepo();
        var suspRepo = new InMemorySuspensionRepo();
        var approvals = new ApprovalStore();
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        var session = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-b4", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
            TargetId = "local.container", Cwd = "/tmp/ws",
        }, now);

        var target = new FakeExecutionTarget { Epoch = 1 };
        var registry = new InMemoryTargetRegistry(target);
        var envBuilder = new EnvironmentSnapshotBuilder(envRepo, repo, () => now, () => ["/tmp/ws"]);
        var toolApprovals = new ToolApprovalCoordinator(suspRepo, repo, approvals, () => now, () => 1, () => new HashSet<string>(["admin"]));
        var model = new ScriptedAgentModel([new AgentModelResponse(true, ToolProtocolMode.NativeTools, "", null,
            [new AgentToolCall("c1", "write", "{\"path\":\"a.txt\",\"content\":\"x\"}")], 5, 5, null, null, null, null)]);
        var loop = new AgentExecutionLoop(repo, model, registry, envBuilder, toolApprovals, () => now, () => true);
        var tools = BuiltinExecutionTools.CreateAll(target, new HashSet<string>(["write"]));
        var res = await loop.RunTurnAsync(session, "r-drift", "sys", tools, new AgentLoopOptions());
        var dec = toolApprovals.DecideAndConsume(res.SuspensionId!, true, "admin", "owner", true);

        target.Epoch = 99; // Simulate target epoch drift
        var driftRes = await loop.ResumeAfterApprovalAsync(
            session, "r-drift-2", dec.Suspension!, dec.Ticket!.Value, "sys", tools, new AgentLoopOptions());
        Require(!driftRes.Ok && driftRes.ErrorCode == "execution_binding_drifted" && target.WriteCallCount == 0,
            "ExecutionBinding non-drift rejects resume if target epoch changed");
    }

    private static async Task VerifyFullAccessAutoApproveAndInFlightSuspensionPreservationAsync()
    {
        var now = new DateTimeOffset(2026, 12, 7, 13, 20, 0, TimeSpan.Zero);
        var repo = new PhaseAAgentSessionTests.InMemoryAgentSessionRepository();
        var envRepo = new InMemoryEnvRepo();
        var suspRepo = new InMemorySuspensionRepo();
        var approvals = new ApprovalStore();
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        var session = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-b-fullaccess", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
            TargetId = "local.container", Cwd = "/tmp/ws", ApprovalGranularity = ApprovalGranularity.ToolLevel,
        }, now);

        var target = new FakeExecutionTarget();
        var registry = new InMemoryTargetRegistry(target);
        var envBuilder = new EnvironmentSnapshotBuilder(envRepo, repo, () => now, () => ["/tmp/ws"]);
        var toolApprovals = new ToolApprovalCoordinator(
            suspRepo, repo, approvals, () => now, () => 1,
            () => new HashSet<string>(["admin"], StringComparer.Ordinal));
        var model = new ScriptedAgentModel(
        [
            // Step 1: high-risk write suspends while ToolLevel
            new AgentModelResponse(true, ToolProtocolMode.NativeTools, "", null,
                [new AgentToolCall("call-fa-1", "write", "{\"path\":\"first.txt\",\"content\":\"1\"}")], 10, 5, null, null, null, null),
            // Step 2: after approving first write and switching session to FullAccess, next bash auto-approves
            new AgentModelResponse(true, ToolProtocolMode.NativeTools, "", null,
                [new AgentToolCall("call-fa-2", "bash", "{\"command\":\"echo ok\"}")], 10, 5, null, null, null, null),
            new AgentModelResponse(true, ToolProtocolMode.NativeTools, "", "all-done", [], 10, 5, null, null, null, null),
        ]);

        var loop = new AgentExecutionLoop(repo, model, registry, envBuilder, toolApprovals, () => now, () => true);
        var tools = BuiltinExecutionTools.CreateAll(target, new HashSet<string>(["write", "bash"], StringComparer.Ordinal));
        var coordinator = new AgentSessionCoordinator(
            repo, () => now,
            toolApprovals: toolApprovals,
            resumeDispatcher: (sess, runId, susp, ticket, ct) =>
                loop.ResumeAfterApprovalAsync(sess, runId, susp, ticket, "sys", tools, new AgentLoopOptions(), ct: ct));

        var suspRes = await loop.RunTurnAsync(session, "r-fa-1", "sys", tools, new AgentLoopOptions());
        Require(suspRes.Suspended && suspRes.SuspensionId is not null && target.WriteCallCount == 0,
            "Phase 1: initial ToolLevel high-risk call suspends cleanly");

        // Toggle session to FullAccess while waiting suspension is in flight
        var toggled = repo.UpdateApprovalGranularity(owner, session.SessionId, ApprovalGranularity.FullAccess, now);
        var inFlightWaiting = toolApprovals.Find(suspRes.SuspensionId!);
        Require(toggled && inFlightWaiting is { State: ToolSuspensionStatus.Waiting },
            "Phase 1: switching to FullAccess preserves existing in-flight WaitingApproval suspension");

        // Approve the preserved in-flight suspension; resumed step checks live FullAccess and auto-approves bash
        var resumed = await coordinator.DecideAndResumeToolSuspensionAsync(
            suspRes.SuspensionId!, approved: true, approver: "admin", approverRole: "owner", isLiveApprover: true);
        var rollout = repo.ReadRolloutPage(owner, session.SessionId, 0, null, 100).Items;
        var autoResult = rollout.FirstOrDefault(e => e.Kind == AgentRolloutKind.ToolResult && e.ToolCallId == "call-fa-2");
        Require(resumed.Ok && target.WriteCallCount == 1 && target.BashCallCount == 1
            && autoResult is not null && autoResult.PayloadJson.Contains("\"auto_approved\":true", StringComparison.Ordinal),
            "Phase 1: post-toggle high-risk tool auto-approves and audits auto_approved=true");

        // Fail-Closed defense: ChatAgent session cannot bypass approval even if record says FullAccess
        var chatAccess = new AgentAccessContext(AgentScopeKind.ChatAgent, "group:10001", IsOwner: false);
        var chatSession = repo.CreateSession(chatAccess, new AgentSessionRecord
        {
            SessionId = "s-chat-guard", ScopeKind = AgentScopeKind.ChatAgent, ScopeKey = "group:10001",
            TargetId = "local.container", Cwd = "/tmp/ws", ApprovalGranularity = ApprovalGranularity.FullAccess,
        }, now);
        var chatModel = new ScriptedAgentModel(
        [
            new AgentModelResponse(true, ToolProtocolMode.NativeTools, "", null,
                [new AgentToolCall("call-chat-1", "write", "{\"path\":\"c.txt\",\"content\":\"x\"}")], 10, 5, null, null, null, null),
        ]);
        var chatLoop = new AgentExecutionLoop(repo, chatModel, registry, envBuilder, toolApprovals, () => now, () => true);
        var chatRes = await chatLoop.RunTurnAsync(chatSession, "r-chat-guard", "sys", tools, new AgentLoopOptions());
        Require(chatRes.Suspended && target.WriteCallCount == 1,
            "Phase 1 Fail-Closed: chat_agent never bypasses approval even if flagged FullAccess");

        // Subagent dynamic parent granularity & cascade checks:
        // 1. Subagent spawned while parent is FullAccess auto-approves while parent remains FullAccess,
        //    then MUST suspend as soon as parent reverts to ToolLevel (even if child snapshot were stale).
        var faParent = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-parent-dyn", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
            TargetId = "local.container", Cwd = "/tmp/ws", ApprovalGranularity = ApprovalGranularity.FullAccess,
        }, now);
        var faChild = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "sub-dyn-1", ScopeKind = AgentScopeKind.Subagent, ScopeKey = "workspace:owner",
            ParentSessionId = faParent.SessionId, TargetId = "local.container", Cwd = "/tmp/ws",
            ApprovalGranularity = ApprovalGranularity.FullAccess,
        }, now);

        var subLoopModel = new ScriptedAgentModel(
        [
            new AgentModelResponse(true, ToolProtocolMode.NativeTools, "", null,
                [new AgentToolCall("call-sub-1", "bash", "{\"command\":\"echo 1\"}")], 10, 5, null, null, null, null),
            new AgentModelResponse(true, ToolProtocolMode.NativeTools, "", "sub-1-done", [], 10, 5, null, null, null, null),
            new AgentModelResponse(true, ToolProtocolMode.NativeTools, "", null,
                [new AgentToolCall("call-sub-2", "write", "{\"path\":\"b.txt\",\"content\":\"2\"}")], 10, 5, null, null, null, null),
        ]);
        var subLoop = new AgentExecutionLoop(repo, subLoopModel, registry, envBuilder, toolApprovals, () => now, () => true);
        var subRun1 = await subLoop.RunTurnAsync(faChild, "r-sub-1", "sys", tools, new AgentLoopOptions());
        Require(subRun1.Ok && target.BashCallCount == 2,
            "Round1 fix: subagent auto-approves high-risk tool while parent workspace session is FullAccess");

        // Revert parent to ToolLevel -> cascades to child AND dynamic check blocks next subagent turn
        var reverted = repo.UpdateApprovalGranularity(owner, faParent.SessionId, ApprovalGranularity.ToolLevel, now);
        Require(reverted && repo.GetSessionInternal(faChild.SessionId)?.ApprovalGranularity == ApprovalGranularity.ToolLevel,
            "Round1 fix: reverting parent to ToolLevel cascades to child subagent record");

        var subRun2 = await subLoop.RunTurnAsync(faChild, "r-sub-2", "sys", tools, new AgentLoopOptions());
        Require(subRun2.Suspended && target.WriteCallCount == 1,
            "Round1 fix: subagent suspends on high-risk tool after parent reverts to ToolLevel");

        // Also test forward toggle: existing ToolLevel subagent inherits FullAccess when parent turns FullAccess on
        var forwardChild = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "sub-dyn-2", ScopeKind = AgentScopeKind.Subagent, ScopeKey = "workspace:owner",
            ParentSessionId = faParent.SessionId, TargetId = "local.container", Cwd = "/tmp/ws",
            ApprovalGranularity = ApprovalGranularity.ToolLevel,
        }, now);
        repo.UpdateApprovalGranularity(owner, faParent.SessionId, ApprovalGranularity.FullAccess, now);
        Require(repo.GetSessionInternal(forwardChild.SessionId)?.ApprovalGranularity == ApprovalGranularity.FullAccess,
            "Round1 fix: enabling FullAccess on parent cascades forward to existing child subagents");

        var fwdModel = new ScriptedAgentModel(
        [
            new AgentModelResponse(true, ToolProtocolMode.NativeTools, "", null,
                [new AgentToolCall("call-fwd-1", "bash", "{\"command\":\"echo fwd\"}")], 10, 5, null, null, null, null),
            new AgentModelResponse(true, ToolProtocolMode.NativeTools, "", "fwd-done", [], 10, 5, null, null, null, null),
        ]);
        var fwdLoop = new AgentExecutionLoop(repo, fwdModel, registry, envBuilder, toolApprovals, () => now, () => true);
        var fwdRun = await fwdLoop.RunTurnAsync(forwardChild, "r-fwd-1", "sys", tools, new AgentLoopOptions());
        Require(fwdRun.Ok && target.BashCallCount == 3,
            "Round1 fix: previously spawned subagent auto-approves after parent turns FullAccess on");
    }

    private sealed class ScriptedAgentModel(IEnumerable<AgentModelResponse> replies) : IAgentModelClient
    {
        private readonly Queue<AgentModelResponse> _q = new(replies);
        public Task<AgentModelResponse> CompleteAgentTurnAsync(AgentModelRequest request, CancellationToken ct = default)
            => Task.FromResult(_q.Dequeue());
    }

    private sealed class FakeExecutionTarget : IExecutionTarget
    {
        public long Epoch { get; set; } = 1;
        public int ReadCallCount { get; private set; }
        public int WriteCallCount { get; private set; }
        public int BashCallCount { get; private set; }
        public string TargetId => "local.container";
        public ExecutionTargetCapabilities Capabilities => new(true, true, true, true, true, false);
        public ValueTask<ExecutionBinding> BindAsync(string cwd, CancellationToken ct = default)
            => ValueTask.FromResult(new ExecutionBinding(TargetId, cwd, "bash", Epoch, cwd));
        public ValueTask<TargetFileReadResult> ReadFileAsync(ExecutionBinding b, string p, int m, CancellationToken ct = default)
        {
            ReadCallCount++;
            return ValueTask.FromResult(new TargetFileReadResult(true, "file:" + p, 10, false, null));
        }
        public ValueTask<TargetFileWriteResult> WriteFileAsync(ExecutionBinding b, string p, string c, CancellationToken ct = default)
        {
            WriteCallCount++;
            return ValueTask.FromResult(new TargetFileWriteResult(true, c.Length, null));
        }
        public ValueTask<TargetFileWriteResult> EditFileAsync(ExecutionBinding b, string p, string o, string n, bool r, CancellationToken ct = default)
            => ValueTask.FromResult(new TargetFileWriteResult(true, 1, null));
        public ValueTask<TargetProcessStartResult> StartCommandAsync(ExecutionBinding b, string c, string? w, TimeSpan t, bool bg, CancellationToken ct = default)
        {
            BashCallCount++;
            return ValueTask.FromResult(new TargetProcessStartResult(true, null, 0, "ok", "", true, false, null));
        }
        public ValueTask<TargetProcessIoResult> WriteStdinAsync(ExecutionBinding b, string h, string? i, bool cs, TimeSpan t, CancellationToken ct = default)
            => ValueTask.FromResult(new TargetProcessIoResult(true, true, 0, "", "", false, null));
        public ValueTask<bool> TerminateProcessAsync(ExecutionBinding b, string h, CancellationToken ct = default)
            => ValueTask.FromResult(true);
        public ValueTask<WorkspaceDiscoveryResult> DiscoverWorkspaceAsync(ExecutionBinding b, IReadOnlyList<string> r, CancellationToken ct = default)
            => ValueTask.FromResult(new WorkspaceDiscoveryResult([], null, "h1", false, null));
    }

    private sealed class InMemoryTargetRegistry(IExecutionTarget target) : IExecutionTargetRegistry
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
        private readonly List<EnvironmentSnapshot> _rows = new();
        public EnvironmentSnapshot? GetLatest(string sid, int epoch) => _rows.LastOrDefault(x => x.SessionId == sid && x.CompactionEpoch == epoch);
        public EnvironmentSnapshot Record(EnvironmentSnapshot snap, DateTimeOffset now) { _rows.Add(snap); return snap; }
        public IReadOnlyList<EnvironmentSnapshot> ListBySession(string sid, int limit = 20) => _rows.Where(x => x.SessionId == sid).ToArray();
    }

    private static void Require(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("ASSERTION FAILED: " + label);
    }
}
