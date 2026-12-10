using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Permissions;
using BotAgent.Domain.Ports;

namespace BotAgent.Engine.Agent;

/// <summary>
/// Engine-layer session coordinator enforcing single-active-run per session, ScopeKind isolation,
/// 5 driver input queue primitives, non-destructive compaction, detached fork, and restart safety.
/// </summary>
public sealed class AgentSessionCoordinator : IAgentSessionCoordinator
{
    public const int HardMaxActiveRuns = 6;
    public static readonly TimeSpan DefaultSuspendingRunDrainTimeout = TimeSpan.FromSeconds(5);

    private sealed class ActiveRunSlot
    {
        private volatile string _runId;

        public ActiveRunSlot(string runId, CancellationTokenSource cts)
        {
            _runId = runId;
            Cts = cts;
        }
        public string RunId
        {
            get => _runId;
            set => _runId = value;
        }
        public CancellationTokenSource Cts { get; }
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly IAgentSessionRepository _repo;
    private readonly Func<DateTimeOffset> _now;
    private readonly IAgentRunDispatcher? _dispatcher;
    private readonly Action<string>? _log;
    private readonly int _maxActiveRuns;
    private readonly TimeSpan _suspendingRunDrainTimeout;
    private readonly ToolApprovalCoordinator? _toolApprovals;
    private readonly Func<AgentSessionRecord, string, ToolSuspensionState, ApprovalTicket, CancellationToken, ValueTask<AgentLoopResult>>? _resumeDispatcher;
    private readonly Action<string, string, string?, string?>? _onEvent;
    private readonly Func<string, string, bool, bool, string?, CancellationToken, ValueTask>? _onRunCompleted;
    private readonly IAgentLiveStreamHub? _liveStream;
    private readonly object _runSlotGate = new();
    private readonly ConcurrentDictionary<string, ActiveRunSlot> _activeRuns = new(StringComparer.Ordinal);

    public AgentSessionCoordinator(
        IAgentSessionRepository repo,
        Func<DateTimeOffset> now,
        IAgentRunDispatcher? dispatcher = null,
        Action<string>? log = null,
        int maxActiveRuns = HardMaxActiveRuns,
        ToolApprovalCoordinator? toolApprovals = null,
        Func<AgentSessionRecord, string, ToolSuspensionState, ApprovalTicket, CancellationToken, ValueTask<AgentLoopResult>>? resumeDispatcher = null,
        Action<string, string, string?, string?>? onEvent = null,
        Func<string, string, bool, bool, string?, CancellationToken, ValueTask>? onRunCompleted = null,
        IAgentLiveStreamHub? liveStream = null,
        TimeSpan? suspendingRunDrainTimeout = null)
    {
        _repo = repo ?? throw new ArgumentNullException(nameof(repo));
        _now = now ?? throw new ArgumentNullException(nameof(now));
        _dispatcher = dispatcher;
        _log = log;
        _maxActiveRuns = Math.Clamp(maxActiveRuns, 1, HardMaxActiveRuns);
        var drainTimeout = suspendingRunDrainTimeout ?? DefaultSuspendingRunDrainTimeout;
        _suspendingRunDrainTimeout = drainTimeout < TimeSpan.FromMilliseconds(1)
            ? TimeSpan.FromMilliseconds(1)
            : (drainTimeout > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : drainTimeout);
        _toolApprovals = toolApprovals;
        _resumeDispatcher = resumeDispatcher;
        _onEvent = onEvent;
        _onRunCompleted = onRunCompleted;
        _liveStream = liveStream;
    }

    public int ReconcileOnStartup()
    {
        var count = _repo.ReconcileRestartStates(_now());
        if (count > 0) _log?.Invoke($"启动对账已收敛 {count} 个未完成会话运行状态（不自动重做）。");
        return count;
    }

    public async ValueTask<CoordinatorAcceptResult> PromptAsync(
        AgentAccessContext access, string sessionId, string text, string sourceKind, string? idempotencyKey, CancellationToken ct = default)
    {
        var session = RequireActiveSession(access, sessionId);
        var now = _now();
        var (queued, replayed) = _repo.EnqueueInput(new AgentInputQueueItem
        {
            InputId = NewToken(),
            SessionId = session.SessionId,
            Kind = AgentInputKind.Prompt,
            IdempotencyKey = NormalizeIdempotency(idempotencyKey),
            ContentDigest = ComputeDigest(text),
            PayloadJson = BuildTextPayload(text),
            SourceKind = NormalizeSourceKind(sourceKind),
        }, now);

        if (replayed)
        {
            return new CoordinatorAcceptResult(true, true, "replayed", queued.InputId, queued.ConsumedRunId);
        }

        var runId = NewToken();
        ActiveRunSlot? reservedSlot = null;
        if (_dispatcher is not null)
        {
            if (!TryReserveRunSlot(session.SessionId, runId, CancellationToken.None, out reservedSlot, out var slotFail))
            {
                _repo.TryCancelPendingInput(access, session.SessionId, queued.InputId, now);
                var latest = _repo.GetSession(access, session.SessionId);
                return new CoordinatorAcceptResult(false, false, slotFail, null, latest?.ActiveRunId);
            }
        }
        else if (_activeRuns.Count >= _maxActiveRuns)
        {
            _repo.TryCancelPendingInput(access, session.SessionId, queued.InputId, now);
            return new CoordinatorAcceptResult(false, false, "max_active_runs_reached", null, session.ActiveRunId);
        }

        if (!_repo.TrySetActiveRun(session.SessionId, expectedRunId: null, nextRunId: runId, now))
        {
            ReleaseRunSlot(session.SessionId, reservedSlot);
            _repo.TryCancelPendingInput(access, session.SessionId, queued.InputId, now);
            var latest = _repo.GetSession(access, session.SessionId);
            return new CoordinatorAcceptResult(false, false, "session_busy", null, latest?.ActiveRunId);
        }

        try
        {
            _repo.TryClaimNextPendingInput(session.SessionId, runId, [AgentInputKind.Prompt], now);
            FlushPendingContextToRollout(session.SessionId, runId, now);
            _repo.AppendRollout(session.SessionId, new AgentRolloutEntry
            {
                SessionId = session.SessionId, EntryId = NewToken(),
                Kind = AgentRolloutKind.UserInput, Role = AgentRolloutRole.User,
                RunId = runId, ContentText = text ?? string.Empty,
                PayloadJson = BuildTextPayload(text), SourceSessionId = session.SessionId,
            }, now);
        }
        catch
        {
            _repo.TrySetActiveRun(session.SessionId, runId, null, _now());
            ReleaseRunSlot(session.SessionId, reservedSlot);
            throw;
        }

        LaunchRunIfDispatcherPresent(session with { ActiveRunId = runId }, reservedSlot, queued.InputId, AgentInputKind.Prompt, text ?? string.Empty);
        EmitEvent("agent.queue.changed", session.SessionId, "prompt", null);
        await Task.CompletedTask;
        return new CoordinatorAcceptResult(true, false, "started", queued.InputId, runId);
    }

    public async ValueTask<CoordinatorAcceptResult> SteerAsync(
        AgentAccessContext access, string sessionId, string text, string sourceKind, string? idempotencyKey, CancellationToken ct = default)
    {
        var session = RequireActiveSession(access, sessionId);
        var (item, replayed) = _repo.EnqueueInput(new AgentInputQueueItem
        {
            InputId = NewToken(),
            SessionId = session.SessionId,
            Kind = AgentInputKind.Steer,
            IdempotencyKey = NormalizeIdempotency(idempotencyKey),
            ContentDigest = ComputeDigest(text),
            PayloadJson = BuildTextPayload(text),
            SourceKind = NormalizeSourceKind(sourceKind),
        }, _now());
        if (!replayed) EmitEvent("agent.queue.changed", session.SessionId, "steer", null);
        await Task.CompletedTask;
        return new CoordinatorAcceptResult(true, replayed, replayed ? "replayed" : "queued_steer", item.InputId, session.ActiveRunId);
    }

    public async ValueTask<CoordinatorAcceptResult> FollowUpAsync(
        AgentAccessContext access, string sessionId, string text, string sourceKind, string? idempotencyKey, CancellationToken ct = default)
    {
        var session = RequireActiveSession(access, sessionId);
        var (item, replayed) = _repo.EnqueueInput(new AgentInputQueueItem
        {
            InputId = NewToken(),
            SessionId = session.SessionId,
            Kind = AgentInputKind.FollowUp,
            IdempotencyKey = NormalizeIdempotency(idempotencyKey),
            ContentDigest = ComputeDigest(text),
            PayloadJson = BuildTextPayload(text),
            SourceKind = NormalizeSourceKind(sourceKind),
        }, _now());
        if (!replayed) EmitEvent("agent.queue.changed", session.SessionId, "followup", null);
        await Task.CompletedTask;
        return new CoordinatorAcceptResult(true, replayed, replayed ? "replayed" : "queued_followup", item.InputId, session.ActiveRunId);
    }

    public async ValueTask<CoordinatorAcceptResult> ContinueAsync(
        AgentAccessContext access, string sessionId, CancellationToken ct = default)
    {
        var session = RequireActiveSession(access, sessionId);
        var now = _now();
        var runId = NewToken();
        ActiveRunSlot? reservedSlot = null;
        if (_dispatcher is not null)
        {
            if (!TryReserveRunSlot(session.SessionId, runId, CancellationToken.None, out reservedSlot, out var slotFail))
            {
                var latest = _repo.GetSession(access, session.SessionId);
                return new CoordinatorAcceptResult(false, false, slotFail, null, latest?.ActiveRunId);
            }
        }
        else if (_activeRuns.Count >= _maxActiveRuns)
        {
            return new CoordinatorAcceptResult(false, false, "max_active_runs_reached", null, session.ActiveRunId);
        }

        if (!_repo.TrySetActiveRun(session.SessionId, expectedRunId: null, nextRunId: runId, now))
        {
            ReleaseRunSlot(session.SessionId, reservedSlot);
            var latest = _repo.GetSession(access, session.SessionId);
            return new CoordinatorAcceptResult(false, false, "session_busy", null, latest?.ActiveRunId);
        }

        AgentInputQueueItem? next;
        string promptText;
        try
        {
            FlushPendingContextToRollout(session.SessionId, runId, now);
            next = _repo.TryClaimNextPendingInput(
                session.SessionId, runId, [AgentInputKind.Steer, AgentInputKind.FollowUp, AgentInputKind.Prompt], now);
            promptText = next is not null ? ExtractPayloadText(next.PayloadJson) : string.Empty;
            if (next is not null && !string.IsNullOrEmpty(promptText))
            {
                _repo.AppendRollout(session.SessionId, new AgentRolloutEntry
                {
                    SessionId = session.SessionId,
                    EntryId = NewToken(),
                    Kind = AgentRolloutKind.UserInput,
                    Role = AgentRolloutRole.User,
                    RunId = runId,
                    ContentText = promptText,
                    PayloadJson = next.PayloadJson,
                    SourceSessionId = session.SessionId,
                }, now);
            }
        }
        catch
        {
            _repo.TrySetActiveRun(session.SessionId, runId, null, _now());
            ReleaseRunSlot(session.SessionId, reservedSlot);
            throw;
        }

        LaunchRunIfDispatcherPresent(session with { ActiveRunId = runId }, reservedSlot, next?.InputId, next?.Kind ?? AgentInputKind.Prompt, promptText);
        if (next is not null) EmitEvent("agent.queue.changed", session.SessionId, "continued", null);
        await Task.CompletedTask;
        return new CoordinatorAcceptResult(true, false, "continued", next?.InputId, runId);
    }

    public async ValueTask<CoordinatorAcceptResult> InjectContextAsync(
        string sessionId, string contextKind, string text, string metadataJson, string idempotencyKey, CancellationToken ct = default)
    {
        var session = _repo.GetSessionInternal(sessionId) ?? throw new InvalidOperationException("session_not_found");
        AgentScopeGuard.EnsureCanAccessSession(
            new AgentAccessContext(session.ScopeKind, session.ScopeKey, session.ScopeKind == AgentScopeKind.WorkspaceOwner, sessionId),
            session);
        AgentSessionTransitions.EnsureCanAcceptWork(session);

        var now = _now();
        var payload = JsonSerializer.Serialize(new { text = text ?? string.Empty, contextKind = contextKind ?? "system", metadataJson = metadataJson ?? "{}" });
        var sourceKind = AgentInputCodecs.IsValidSourceKind(contextKind ?? string.Empty) ? contextKind! : "subagent";
        var (item, replayed) = _repo.EnqueueInput(new AgentInputQueueItem
        {
            InputId = NewToken(),
            SessionId = session.SessionId,
            Kind = AgentInputKind.Context,
            IdempotencyKey = NormalizeIdempotency(idempotencyKey),
            ContentDigest = ComputeDigest(text),
            PayloadJson = payload,
            SourceKind = sourceKind,
        }, now);

        if (!replayed && session.ActiveRunId is null)
        {
            var claimed = _repo.TryClaimNextPendingInput(session.SessionId, string.Empty, [AgentInputKind.Context], now);
            if (claimed is not null)
            {
                AppendPassiveContextEntry(session.SessionId, string.Empty, claimed, now);
            }
        }

        await Task.CompletedTask;
        return new CoordinatorAcceptResult(true, replayed, replayed ? "replayed" : "context_injected", item.InputId, null);
    }

    public IReadOnlyList<AgentInputQueueItem> DrainSteerAndContextInputs(string sessionId, string runId)
    {
        var claimed = new List<AgentInputQueueItem>();
        var now = _now();
        while (_repo.TryClaimNextPendingInput(sessionId, runId, [AgentInputKind.Context, AgentInputKind.Steer], now) is { } item)
        {
            claimed.Add(item);
            if (item.Kind == AgentInputKind.Context)
            {
                AppendPassiveContextEntry(sessionId, runId, item, now);
            }
            else
            {
                _repo.AppendRollout(sessionId, new AgentRolloutEntry
                {
                    SessionId = sessionId,
                    EntryId = NewToken(),
                    Kind = AgentRolloutKind.UserInput,
                    Role = AgentRolloutRole.User,
                    RunId = runId,
                    ContentText = ExtractPayloadText(item.PayloadJson),
                    PayloadJson = item.PayloadJson,
                    SourceSessionId = sessionId,
                }, now);
            }
        }
        return claimed;
    }

    public async ValueTask<bool> StopRunAsync(AgentAccessContext access, string sessionId, string reasonCode, CancellationToken ct = default)
    {
        var session = _repo.GetSession(access, sessionId);
        if (session is null) return false;

        ActiveRunSlot? running;
        lock (_runSlotGate)
        {
            _activeRuns.TryGetValue(session.SessionId, out running);
        }

        if (running is not null)
        {
            var stoppedRunId = running.RunId;
            try { running.Cts.Cancel(); } catch (ObjectDisposedException) { }
            // Wait for the running task to exit and clear DB/active slot before accepting new runs on this session.
            await running.Done.Task.WaitAsync(ct).ConfigureAwait(false);
            _repo.AppendRollout(session.SessionId, new AgentRolloutEntry
            {
                SessionId = session.SessionId,
                EntryId = NewToken(),
                Kind = AgentRolloutKind.SystemNotice,
                Role = AgentRolloutRole.System,
                RunId = stoppedRunId,
                ContentText = string.IsNullOrWhiteSpace(reasonCode) ? "run_stopped" : reasonCode,
                SourceSessionId = session.SessionId,
            }, _now());
            return true;
        }

        if (session.ActiveRunId is null) return false;

        var activeRunId = session.ActiveRunId;
        var stopped = _repo.TrySetActiveRun(session.SessionId, activeRunId, null, _now());
        if (stopped)
        {
            _repo.AppendRollout(session.SessionId, new AgentRolloutEntry
            {
                SessionId = session.SessionId,
                EntryId = NewToken(),
                Kind = AgentRolloutKind.SystemNotice,
                Role = AgentRolloutRole.System,
                RunId = activeRunId,
                ContentText = string.IsNullOrWhiteSpace(reasonCode) ? "run_stopped" : reasonCode,
                SourceSessionId = session.SessionId,
            }, _now());
            var effectiveReason = string.IsNullOrWhiteSpace(reasonCode) ? "run_stopped" : reasonCode;
            EmitEvent("agent.run.finished", session.SessionId, "stopped", effectiveReason);
            EmitLiveLifecycle(session.SessionId, activeRunId, AgentStreamEventKind.RunCancelled, ok: false, reasonCode: effectiveReason);
        }

        return stopped;
    }

    public async ValueTask<AgentRolloutEntry> CompactAsync(AgentAccessContext access, string sessionId, CancellationToken ct = default)
    {
        var session = RequireActiveSession(access, sessionId);
        if (session.ActiveRunId is not null || _activeRuns.ContainsKey(session.SessionId))
            throw new InvalidOperationException("session_busy_cannot_compact");

        var page = _repo.ReadRolloutPage(access, session.SessionId, session.CompactionEpoch, null, AgentRetentionPolicy.MaxRolloutPageLimit);
        var summary = BuildDeterministicCompactionSummary(page.Items, session.CompactionEpoch);
        var entry = _repo.CommitCompaction(session.SessionId, "cmp-" + NewToken()[..12], summary, session.CurrentHeadSeq, _now());
        EmitEvent("agent.session.updated", session.SessionId, "compacted", null);
        await Task.CompletedTask;
        return entry;
    }

    public async ValueTask<AgentSessionRecord> ForkAsync(
        AgentAccessContext access, string sourceSessionId, long throughSeq, string? newTitle, CancellationToken ct = default)
    {
        var source = _repo.GetSession(access, sourceSessionId) ?? throw new InvalidOperationException("session_not_found");
        if (source.ScopeKind == AgentScopeKind.Subagent)
            throw new InvalidOperationException("subagent_fork_forbidden");
        AgentSessionTransitions.EnsureCanAcceptWork(source);
        var forked = _repo.ForkDetached(access, source.SessionId, NewToken()[..12], newTitle ?? string.Empty, throughSeq, _now());
        EmitEvent("agent.session.updated", forked.SessionId, "forked", null);
        await Task.CompletedTask;
        return forked;
    }

    public async ValueTask<bool> ResumeToolSuspensionAsync(string suspensionId, bool approved, string reasonCode, CancellationToken ct = default)
    {
        var result = await DecideAndResumeToolSuspensionAsync(
            suspensionId, approved, approver: "system", approverRole: "owner", isLiveApprover: true, reasonCode, ct).ConfigureAwait(false);
        return result.Ok;
    }

    public async ValueTask<ToolApprovalDecisionResult> DecideAndResumeToolSuspensionAsync(
        string suspensionOrRequestId,
        bool approved,
        string approver,
        string? approverRole,
        bool isLiveApprover,
        string? rejectReasonCode = null,
        CancellationToken ct = default)
    {
        if (_toolApprovals is null) return new(false, "approvals_unavailable", null, null);

        var resumeRunId = NewToken();
        ActiveRunSlot? reservedSlot = null;
        string? reservedSessionId = null;
        if (approved && _resumeDispatcher is not null)
        {
            var preSusp = _toolApprovals.Find(suspensionOrRequestId);
            if (preSusp is { State: ToolSuspensionStatus.Waiting })
            {
                // Reserve concurrency slot before consuming the single-use ticket so capacity rejection preserves the waiting approval.
                var (slotReserved, slot, slotFail) = await TryReserveResumeSlotAsync(
                    preSusp.SessionId, resumeRunId, preSusp.RunId, ct).ConfigureAwait(false);
                if (!slotReserved)
                {
                    return new(false, slotFail, preSusp, null);
                }
                reservedSlot = slot;
                reservedSessionId = preSusp.SessionId;
            }
        }

        ToolApprovalDecisionResult decision;
        try
        {
            decision = _toolApprovals.DecideAndConsume(
                suspensionOrRequestId, approved, approver, approverRole, isLiveApprover);
            if (!decision.Ok || decision.Suspension is null)
            {
                ReleaseRunSlot(reservedSessionId ?? decision.Suspension?.SessionId ?? string.Empty, reservedSlot);
                return decision;
            }
        }
        catch
        {
            if (reservedSlot is not null)
                ReleaseRunSlot(reservedSessionId ?? string.Empty, reservedSlot);
            throw;
        }

        var session = _repo.GetSessionInternal(decision.Suspension.SessionId);
        if (session is null || session.Status != AgentSessionStatus.Active)
        {
            ReleaseRunSlot(reservedSessionId ?? decision.Suspension.SessionId, reservedSlot);
            return new(false, "session_not_active", decision.Suspension, null);
        }

        var now = _now();
        if (!approved)
        {
            ReleaseRunSlot(session.SessionId, reservedSlot);
            var errCode = string.IsNullOrWhiteSpace(rejectReasonCode) ? "approval_rejected" : rejectReasonCode;
            _repo.AppendRollout(session.SessionId, new AgentRolloutEntry
            {
                SessionId = session.SessionId,
                EntryId = NewToken(),
                Kind = AgentRolloutKind.ToolResult,
                Role = AgentRolloutRole.Tool,
                RunId = decision.Suspension.RunId,
                ToolCallId = decision.Suspension.ToolCallId,
                ToolName = decision.Suspension.ToolId,
                ContentText = errCode,
                SourceSessionId = session.SessionId,
            }, now);
            EmitEvent("agent.run.finished", session.SessionId, "rejected", errCode);
            EmitLiveFrame(new AgentStreamFrame
            {
                SessionId = session.SessionId,
                RunId = decision.Suspension.RunId,
                StepIndex = decision.Suspension.StepIndex,
                Kind = AgentStreamEventKind.ToolCallCompleted,
                Timestamp = _now(),
                ToolCallId = decision.Suspension.ToolCallId,
                ToolName = decision.Suspension.ToolId,
                Ok = false,
                DurationMs = 0,
                ReasonCode = errCode,
            });
            EmitLiveLifecycle(session.SessionId, decision.Suspension.RunId, AgentStreamEventKind.RunFailed, ok: false, reasonCode: errCode);
            await NotifyRunCompletedSafelyAsync(session.SessionId, decision.Suspension.RunId, ok: false, suspended: false, errCode).ConfigureAwait(false);
            return decision;
        }

        if (decision.Ticket is not { } ticket || _resumeDispatcher is null)
        {
            ReleaseRunSlot(session.SessionId, reservedSlot);
            return decision;
        }

        if (reservedSlot is null)
        {
            var (fallbackReserved, fallbackSlot, fallbackFail) = await TryReserveResumeSlotAsync(
                session.SessionId, resumeRunId, decision.Suspension.RunId, ct).ConfigureAwait(false);
            if (!fallbackReserved)
            {
                return new(false, fallbackFail, decision.Suspension, null);
            }
            reservedSlot = fallbackSlot;
        }

        if (!_repo.TrySetActiveRun(session.SessionId, expectedRunId: null, nextRunId: resumeRunId, now))
        {
            ReleaseRunSlot(session.SessionId, reservedSlot);
            return new(false, "session_busy", decision.Suspension, null);
        }

        EmitEvent("agent.run.started", session.SessionId, "running", null);
        EmitLiveLifecycle(session.SessionId, resumeRunId, AgentStreamEventKind.RunStarted);
        AgentLoopResult? resumed = null;
        var cancelled = false;
        string? resumeErr = null;
        try
        {
            resumed = await _resumeDispatcher(session with { ActiveRunId = resumeRunId }, resumeRunId, decision.Suspension, ticket, reservedSlot!.Cts.Token)
                .ConfigureAwait(false);
            resumeErr = resumed.ErrorCode;
            cancelled = resumed.Cancelled;
            if (!string.IsNullOrWhiteSpace(resumed.Summary))
            {
                _repo.AppendRollout(session.SessionId, new AgentRolloutEntry
                {
                    SessionId = session.SessionId,
                    EntryId = NewToken(),
                    Kind = AgentRolloutKind.AssistantMessage,
                    Role = AgentRolloutRole.Assistant,
                    RunId = resumeRunId,
                    ContentText = resumed.Summary,
                    SourceSessionId = session.SessionId,
                }, _now());
            }
            return decision;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            cancelled = true;
            resumeErr = "cancelled";
            return new(false, "cancelled", decision.Suspension, null);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            resumeErr = "cancelled";
            throw;
        }
        finally
        {
            _repo.TrySetActiveRun(session.SessionId, resumeRunId, null, _now());
            ReleaseRunSlot(session.SessionId, reservedSlot);
            var finalState = resumed is { Suspended: true } ? "waiting_approval" : (cancelled ? "stopped" : (resumed is { Ok: true } ? "completed" : "failed"));
            EmitEvent("agent.run.finished", session.SessionId, finalState, resumeErr);
            if (resumed is not { Suspended: true })
            {
                var finalKind = cancelled
                    ? AgentStreamEventKind.RunCancelled
                    : (resumed is { Ok: true } ? AgentStreamEventKind.RunCompleted : AgentStreamEventKind.RunFailed);
                EmitLiveLifecycle(session.SessionId, resumeRunId, finalKind, ok: !cancelled && resumed is { Ok: true }, reasonCode: resumeErr);
            }
            await NotifyRunCompletedSafelyAsync(
                session.SessionId,
                resumeRunId,
                resumed is { Ok: true, Cancelled: false, Suspended: false } && !cancelled,
                resumed is { Suspended: true },
                resumeErr).ConfigureAwait(false);
        }
    }

    public async Task WaitForActiveRunIdleAsync(string sessionId, CancellationToken ct = default)
    {
        if (_activeRuns.TryGetValue(sessionId, out var active))
            await active.Done.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    private AgentSessionRecord RequireActiveSession(AgentAccessContext access, string sessionId)
    {
        var session = _repo.GetSession(access, sessionId) ?? throw new InvalidOperationException("session_not_found");
        AgentSessionTransitions.EnsureCanAcceptWork(session);
        return session;
    }

    private void LaunchRunIfDispatcherPresent(
        AgentSessionRecord session, ActiveRunSlot? slot, string? triggerInputId, AgentInputKind triggerKind, string payloadText)
    {
        if (_dispatcher is null || slot is null) return;
        _ = ExecuteRunLoopAsync(session, slot, triggerInputId, triggerKind, payloadText);
    }

    private async ValueTask<(bool Reserved, ActiveRunSlot? Slot, string FailReason)> TryReserveResumeSlotAsync(
        string sessionId,
        string resumeRunId,
        string? suspendingRunId,
        CancellationToken ct)
    {
        if (TryReserveRunSlotOrFindDrainTarget(
            sessionId, resumeRunId, suspendingRunId, ct, out var slot, out var failReason, out var drainTask))
        {
            return (true, slot, string.Empty);
        }

        if (drainTask is null)
        {
            return (false, null, failReason);
        }

        // Suspension becomes observable before ExecuteRunLoopAsync's finally clears active_run_id and releases the slot.
        // Wait boundedly only for that exact suspending run to unwind, then perform one atomic reservation.
        try
        {
            await drainTask.WaitAsync(_suspendingRunDrainTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return (false, null, "session_busy");
        }

        return TryReserveRunSlot(sessionId, resumeRunId, ct, out slot, out failReason)
            ? (true, slot, string.Empty)
            : (false, null, failReason);
    }

    private bool TryReserveRunSlot(
        string sessionId,
        string runId,
        CancellationToken linkedCt,
        out ActiveRunSlot? slot,
        out string failReason)
        => TryReserveRunSlotOrFindDrainTarget(
            sessionId, runId, suspendingRunId: null, linkedCt, out slot, out failReason, out _);

    private bool TryReserveRunSlotOrFindDrainTarget(
        string sessionId,
        string runId,
        string? suspendingRunId,
        CancellationToken linkedCt,
        out ActiveRunSlot? slot,
        out string failReason,
        out Task? drainTask)
    {
        lock (_runSlotGate)
        {
            if (_activeRuns.TryGetValue(sessionId, out var occupant))
            {
                slot = null;
                failReason = "session_busy";
                drainTask = !string.IsNullOrEmpty(suspendingRunId)
                    && string.Equals(occupant.RunId, suspendingRunId, StringComparison.Ordinal)
                    ? occupant.Done.Task
                    : null;
                return false;
            }
            drainTask = null;
            if (_activeRuns.Count >= _maxActiveRuns)
            {
                slot = null;
                failReason = "max_active_runs_reached";
                return false;
            }
            var cts = linkedCt.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(linkedCt)
                : new CancellationTokenSource();
            slot = new ActiveRunSlot(runId, cts);
            _activeRuns[sessionId] = slot;
            failReason = string.Empty;
            return true;
        }
    }

    private void ReleaseRunSlot(string sessionId, ActiveRunSlot? slot)
    {
        if (slot is null) return;
        if (!string.IsNullOrEmpty(sessionId))
        {
            lock (_runSlotGate)
            {
                _activeRuns.TryRemove(new KeyValuePair<string, ActiveRunSlot>(sessionId, slot));
            }
        }
        slot.Done.TrySetResult();
        slot.Cts.Dispose();
    }

    private async Task ExecuteRunLoopAsync(
        AgentSessionRecord session, ActiveRunSlot slot, string? triggerInputId, AgentInputKind triggerKind, string initialText)
    {
        var currentInputId = triggerInputId;
        var currentKind = triggerKind;
        var currentText = initialText;
        var lastOk = false;
        var lastSuspended = false;
        var lastCancelled = false;
        string? lastErrorCode = null;
        EmitEvent("agent.run.started", session.SessionId, "running", null);
        EmitLiveLifecycle(session.SessionId, slot.RunId, AgentStreamEventKind.RunStarted);
        try
        {
            while (!slot.Cts.IsCancellationRequested)
            {
                var ctx = new AgentRunContext(session with { ActiveRunId = slot.RunId }, slot.RunId, currentInputId, currentKind, currentText);
                var result = await _dispatcher!.DispatchRunAsync(ctx, () => DrainSteerAndContextInputs(session.SessionId, slot.RunId), slot.Cts.Token).ConfigureAwait(false);
                lastOk = result.Ok;
                lastSuspended = result.Suspended;
                lastCancelled = result.Cancelled;
                lastErrorCode = result.ErrorCode;
                var finishedAt = _now();
                if (!string.IsNullOrWhiteSpace(result.Summary))
                {
                    _repo.AppendRollout(session.SessionId, new AgentRolloutEntry
                    {
                        SessionId = session.SessionId,
                        EntryId = NewToken(),
                        Kind = AgentRolloutKind.AssistantMessage,
                        Role = AgentRolloutRole.Assistant,
                        RunId = slot.RunId,
                        ContentText = result.Summary,
                        SourceSessionId = session.SessionId,
                    }, finishedAt);
                }

                if (result.Suspended || result.Cancelled || slot.Cts.IsCancellationRequested || !result.Ok) break;

                var followUp = _repo.TryClaimNextPendingInput(session.SessionId, slot.RunId, [AgentInputKind.FollowUp], finishedAt);
                if (followUp is null) break;

                var nextRunId = NewToken();
                var latest = _repo.GetSessionInternal(session.SessionId);
                if (latest is null || latest.Status != AgentSessionStatus.Active
                    || !_repo.TrySetActiveRun(session.SessionId, slot.RunId, nextRunId, finishedAt))
                {
                    break;
                }

                var completedRunId = slot.RunId;
                slot.RunId = nextRunId;
                currentInputId = followUp.InputId;
                currentKind = AgentInputKind.FollowUp;
                currentText = ExtractPayloadText(followUp.PayloadJson);
                _repo.AppendRollout(session.SessionId, new AgentRolloutEntry
                {
                    SessionId = session.SessionId, EntryId = NewToken(),
                    Kind = AgentRolloutKind.UserInput, Role = AgentRolloutRole.User,
                    RunId = slot.RunId, ContentText = currentText,
                    PayloadJson = followUp.PayloadJson, SourceSessionId = session.SessionId,
                }, finishedAt);
                EmitLiveLifecycle(session.SessionId, completedRunId, AgentStreamEventKind.RunCompleted, ok: true);
                EmitLiveLifecycle(session.SessionId, slot.RunId, AgentStreamEventKind.RunStarted);
            }
        }
        catch (OperationCanceledException)
        {
            lastCancelled = true;
            lastOk = false;
            lastErrorCode ??= "cancelled";
        }
        catch (Exception ex)
        {
            lastOk = false;
            lastErrorCode ??= ex.GetType().Name;
            _log?.Invoke($"[Coordinator] Run 异常结束（{ex.GetType().Name}）");
        }
        finally
        {
            _repo.TrySetActiveRun(session.SessionId, slot.RunId, null, _now());
            ReleaseRunSlot(session.SessionId, slot);
            var finalState = lastSuspended ? "waiting_approval" : (lastCancelled ? "stopped" : (lastOk ? "completed" : "failed"));
            EmitEvent("agent.run.finished", session.SessionId, finalState, lastErrorCode);
            if (!lastSuspended)
            {
                var finalKind = lastCancelled
                    ? AgentStreamEventKind.RunCancelled
                    : (lastOk ? AgentStreamEventKind.RunCompleted : AgentStreamEventKind.RunFailed);
                EmitLiveLifecycle(session.SessionId, slot.RunId, finalKind, ok: lastOk && !lastCancelled, reasonCode: lastErrorCode);
            }
            await NotifyRunCompletedSafelyAsync(session.SessionId, slot.RunId, lastOk && !lastCancelled, lastSuspended, lastErrorCode).ConfigureAwait(false);
        }
    }

    private void EmitLiveLifecycle(
        string sessionId,
        string runId,
        AgentStreamEventKind kind,
        bool? ok = null,
        string? reasonCode = null)
        => EmitLiveFrame(new AgentStreamFrame
        {
            SessionId = sessionId,
            RunId = runId,
            StepIndex = 0,
            Kind = kind,
            Timestamp = _now(),
            Ok = ok,
            ReasonCode = reasonCode,
        });

    private void EmitLiveFrame(AgentStreamFrame frame)
    {
        if (_liveStream is null) return;
        try { _liveStream.Publish(frame); }
        catch (Exception ex) { _log?.Invoke($"[Coordinator] 实时流发布异常（{ex.GetType().Name}）"); }
    }

    private void EmitEvent(string eventType, string sessionId, string? state, string? reasonCode)
    {
        try { _onEvent?.Invoke(eventType, sessionId, state, reasonCode); }
        catch (Exception ex) { _log?.Invoke($"[Coordinator] 事件发布异常（{ex.GetType().Name}）"); }
    }

    private async ValueTask NotifyRunCompletedSafelyAsync(string sessionId, string runId, bool ok, bool suspended, string? errorCode)
    {
        if (_onRunCompleted is null) return;
        try { await _onRunCompleted(sessionId, runId, ok, suspended, errorCode, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { _log?.Invoke($"[Coordinator] 收尾回调异常（{ex.GetType().Name}）"); }
    }

    private void FlushPendingContextToRollout(string sessionId, string runId, DateTimeOffset now)
    {
        while (_repo.TryClaimNextPendingInput(sessionId, runId, [AgentInputKind.Context], now) is { } ctxItem)
        {
            AppendPassiveContextEntry(sessionId, runId, ctxItem, now);
        }
    }

    private void AppendPassiveContextEntry(string sessionId, string runId, AgentInputQueueItem ctxItem, DateTimeOffset now)
    {
        _repo.AppendRollout(sessionId, new AgentRolloutEntry
        {
            SessionId = sessionId,
            EntryId = NewToken(),
            Kind = AgentRolloutKind.PassiveContext,
            Role = AgentRolloutRole.User,
            RunId = runId,
            ContentText = ExtractPayloadText(ctxItem.PayloadJson),
            PayloadJson = ctxItem.PayloadJson,
            SourceSessionId = sessionId,
        }, now);
    }

    private static string BuildDeterministicCompactionSummary(IReadOnlyList<AgentRolloutEntry> entries, int priorEpoch)
    {
        var sb = new StringBuilder();
        sb.Append("[Compaction Epoch ").Append(priorEpoch).Append(" → ").Append(priorEpoch + 1).Append("] 保留 ").Append(entries.Count).Append(" 条历史记录摘要：");
        var tail = entries.Where(e => e.Kind is AgentRolloutKind.UserInput or AgentRolloutKind.AssistantMessage)
            .TakeLast(6);
        foreach (var e in tail)
        {
            var clip = e.ContentText.Replace('\n', ' ').Trim();
            if (clip.Length > 120) clip = clip[..120] + "…";
            sb.Append("\n- ").Append(AgentRolloutCodecs.ToDbValue(e.Role)).Append(": ").Append(clip);
        }
        return sb.ToString();
    }

    private static string NewToken() => Guid.NewGuid().ToString("N");
    private static string? NormalizeIdempotency(string? key) => string.IsNullOrWhiteSpace(key) ? null : key.Trim();
    private static string NormalizeSourceKind(string sourceKind)
        => AgentInputCodecs.IsValidSourceKind(sourceKind) ? sourceKind : throw new ArgumentException("invalid_input_source_kind", nameof(sourceKind));

    private static string ComputeDigest(string? text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text ?? string.Empty))).ToLowerInvariant();

    private static string BuildTextPayload(string? text) => JsonSerializer.Serialize(new { text = text ?? string.Empty });

    private static string ExtractPayloadText(string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            return doc.RootElement.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString() ?? string.Empty
                : payloadJson;
        }
        catch { return payloadJson; }
    }
}
