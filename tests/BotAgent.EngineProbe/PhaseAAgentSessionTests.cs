using System.Text;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;
using BotAgent.Engine.Agent;

namespace BotAgent.EngineProbe;

internal static class PhaseAAgentSessionTests
{
    public static async Task RunAsync()
    {
        VerifyScopeGuard();
        VerifyTransitionsAndTruncation();
        await VerifyCoordinatorLifecycleAsync();
    }

    private static void VerifyScopeGuard()
    {
        var ownerCtx = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        var chatCtx = new AgentAccessContext(AgentScopeKind.ChatAgent, "group:10001", IsOwner: false);
        var otherChatCtx = new AgentAccessContext(AgentScopeKind.ChatAgent, "group:10002", IsOwner: false);
        var wsSession = new AgentSessionRecord { SessionId = "ws1", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner" };
        var chatSession = new AgentSessionRecord { SessionId = "c1", ScopeKind = AgentScopeKind.ChatAgent, ScopeKey = "group:10001" };

        AgentScopeGuard.EnsureCanAccessSession(ownerCtx, wsSession);
        AgentScopeGuard.EnsureCanAccessSession(chatCtx, chatSession);
        AgentScopeGuard.EnsureCanSearchRollout(ownerCtx, AgentScopeKind.WorkspaceOwner);

        ExpectThrows<UnauthorizedAccessException>(() => AgentScopeGuard.EnsureCanAccessSession(ownerCtx, chatSession), "workspace_cannot_access_chat_agent");
        ExpectThrows<UnauthorizedAccessException>(() => AgentScopeGuard.EnsureCanAccessSession(chatCtx, wsSession), "cross_scope_access_denied");
        ExpectThrows<UnauthorizedAccessException>(() => AgentScopeGuard.EnsureCanAccessSession(otherChatCtx, chatSession), "cross_scope_access_denied");
        ExpectThrows<UnauthorizedAccessException>(() => AgentScopeGuard.EnsureCanListScope(ownerCtx, AgentScopeKind.ChatAgent, "group:10001"), "workspace_cannot_access_chat_agent");
        ExpectThrows<UnauthorizedAccessException>(() => AgentScopeGuard.EnsureCanSearchRollout(ownerCtx, AgentScopeKind.ChatAgent), "rollout_search_scope_forbidden");
        ExpectThrows<UnauthorizedAccessException>(() => AgentScopeGuard.EnsureCanSearchRollout(chatCtx, AgentScopeKind.WorkspaceOwner), "rollout_search_scope_forbidden");
    }

    private static void VerifyTransitionsAndTruncation()
    {
        Require(AgentSessionTransitions.CanTransition(AgentSessionStatus.Active, AgentSessionStatus.Archived), "active->archived");
        Require(AgentSessionTransitions.CanTransition(AgentSessionStatus.Archived, AgentSessionStatus.Active), "archived->active");
        Require(AgentSessionTransitions.CanTransition(AgentSessionStatus.Archived, AgentSessionStatus.Deleted), "archived->deleted");
        Require(!AgentSessionTransitions.CanTransition(AgentSessionStatus.Deleted, AgentSessionStatus.Active), "deleted is terminal");

        var archived = new AgentSessionRecord { SessionId = "s-arch", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner", Status = AgentSessionStatus.Archived };
        ExpectThrows<InvalidOperationException>(() => AgentSessionTransitions.EnsureCanAcceptWork(archived), "session_archived");

        var payload = string.Concat(Enumerable.Repeat("汉😀", 7000)); // 7 bytes * 7000 = 49000 bytes
        var (truncatedText, origBytes, isTruncated) = RolloutTruncationPolicy.TruncateForPersistence(payload);
        Require(isTruncated && origBytes == Encoding.UTF8.GetByteCount(payload), "measures full UTF-8 byte length");
        Require(Encoding.UTF8.GetByteCount(truncatedText) <= AgentRetentionPolicy.MaxToolOutputBytes, "truncates within 32 KiB limit");
        Require(truncatedText.EnumerateRunes().Any() && !char.IsHighSurrogate(truncatedText[^1]), "never splits UTF-16 surrogate pair");
    }

    private static async Task VerifyCoordinatorLifecycleAsync()
    {
        var now = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        var repo = new InMemoryAgentSessionRepository();
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        var session = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "root-1",
            ScopeKind = AgentScopeKind.WorkspaceOwner,
            ScopeKey = "workspace:owner",
            Title = "Root",
        }, now);

        var runGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatchedPrompts = new List<string>();
        var drainedSteers = new List<string>();
        var callCount = 0;

        var dispatcher = new DelegateRunDispatcher(async (ctx, drain, ct) =>
        {
            callCount++;
            dispatchedPrompts.Add(ctx.PayloadText);
            if (callCount == 1)
            {
                started.TrySetResult();
                await runGate.Task.WaitAsync(ct);
                foreach (var steer in drain()) drainedSteers.Add(steer.PayloadJson);
                return new AgentRunResult(true, false, "first done");
            }
            return new AgentRunResult(true, false, "followup done");
        });

        var coord = new AgentSessionCoordinator(repo, () => now, dispatcher);

        // Prompt start + idempotency replay + busy rejection
        var p1 = await coord.PromptAsync(owner, session.SessionId, "initial prompt", "web", "idem-1");
        Require(p1.Accepted && !p1.Replayed && p1.RunId is not null, "idle PromptAsync starts run");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var pReplay = await coord.PromptAsync(owner, session.SessionId, "initial prompt", "web", "idem-1");
        Require(pReplay.Accepted && pReplay.Replayed && pReplay.InputId == p1.InputId, "duplicate idempotencyKey replays without new run");

        var pBusy = await coord.PromptAsync(owner, session.SessionId, "concurrent prompt", "web", "idem-busy");
        Require(!pBusy.Accepted && pBusy.ReasonCode == "session_busy", "busy session rejects second PromptAsync");

        // Steer + FollowUp while active
        var steerRes = await coord.SteerAsync(owner, session.SessionId, "mid-run steer", "web", "idem-steer");
        Require(steerRes.Accepted && steerRes.ReasonCode == "queued_steer", "SteerAsync queues while active");
        var followRes = await coord.FollowUpAsync(owner, session.SessionId, "after-run followup", "web", "idem-follow");
        Require(followRes.Accepted && followRes.ReasonCode == "queued_followup", "FollowUpAsync queues while active");

        runGate.TrySetResult();
        await coord.WaitForActiveRunIdleAsync(session.SessionId).WaitAsync(TimeSpan.FromSeconds(5));

        Require(dispatchedPrompts.SequenceEqual(["initial prompt", "after-run followup"]), "FollowUp auto-continues after clean finish");
        Require(drainedSteers.Count == 1 && drainedSteers[0].Contains("mid-run steer", StringComparison.Ordinal), "Steer drained at safe step boundary");

        // InjectContext on idle NEVER starts a run and preserves passive rollout
        var passive = await coord.InjectContextAsync(session.SessionId, "subagent", "passive info", "{}", "idem-ctx");
        Require(passive.Accepted && repo.GetSession(owner, session.SessionId)!.ActiveRunId is null, "InjectContext never starts a run");

        // Compact preserves all prior rollout rows and increments epoch
        var beforeCompact = repo.ReadRolloutPage(owner, session.SessionId, -1, null, 200);
        var summary = await coord.CompactAsync(owner, session.SessionId);
        var afterCompact = repo.ReadRolloutPage(owner, session.SessionId, -1, null, 200);
        var reloaded = repo.GetSession(owner, session.SessionId)!;
        Require(reloaded.CompactionEpoch == 1 && summary.Kind == AgentRolloutKind.CompactionSummary, "Compact bumps compaction_epoch");
        Require(afterCompact.Items.Count == beforeCompact.Items.Count + 1, "Compact keeps original rollout rows intact");

        // Fork detached up to earlier seq isolates cleanly
        var forked = await coord.ForkAsync(owner, session.SessionId, 2, "Detached Branch");
        Require(forked.ForkedFromSessionId == session.SessionId && forked.ForkedAtSeq == 2 && !forked.IsCurrent, "Fork copies up to throughSeq detached");
        var forkPage = repo.ReadRolloutPage(owner, forked.SessionId, -1, null, 200);
        Require(forkPage.Items.Count == 2, "Fork only retains entries <= throughSeq");

        // Restart safety: active run collapses to null without triggering dispatcher
        var activeBefore = callCount;
        var stuckSession = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "stuck-1",
            ScopeKind = AgentScopeKind.WorkspaceOwner,
            ScopeKey = "workspace:owner",
            ActiveRunId = "dangling-run",
        }, now);
        var reconciled = coord.ReconcileOnStartup();
        Require(reconciled >= 1 && repo.GetSession(owner, stuckSession.SessionId)!.ActiveRunId is null && callCount == activeBefore,
            "ReconcileOnStartup clears dangling run without re-executing");

        // P1-2: Idempotency key during busy state is not poisoned; StopRunAsync waits until prior run exits
        var sStop = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "stop-wait-1",
            ScopeKind = AgentScopeKind.WorkspaceOwner,
            ScopeKey = "workspace:owner",
            Title = "StopWait",
        }, now);
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSlowExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeOverlap = 0;
        var concurrentCalls = 0;
        var stopCoord = new AgentSessionCoordinator(
            repo, () => now,
            new DelegateRunDispatcher(async (ctx, _, ct) =>
            {
                if (Interlocked.Increment(ref concurrentCalls) > 1)
                    Interlocked.Exchange(ref activeOverlap, 1);
                try
                {
                    if (ctx.PayloadText == "slow-cancel")
                    {
                        slowStarted.TrySetResult();
                        await allowSlowExit.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        return new AgentRunResult(false, true, "", ErrorCode: "cancelled");
                    }
                    return new AgentRunResult(true, false, "second-ok");
                }
                finally
                {
                    Interlocked.Decrement(ref concurrentCalls);
                }
            }));

        var firstStart = await stopCoord.PromptAsync(owner, sStop.SessionId, "slow-cancel", "web", "idem-slow");
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var busyRetry = await stopCoord.PromptAsync(owner, sStop.SessionId, "retry-after-busy", "web", "idem-retry");
        Require(!busyRetry.Accepted && busyRetry.ReasonCode == "session_busy",
            "PromptAsync while busy returns session_busy");

        var stopTask = stopCoord.StopRunAsync(owner, sStop.SessionId, "user_stop").AsTask();
        await Task.Delay(60);
        Require(!stopTask.IsCompleted, "P1-2 StopRunAsync awaits active run exit instead of clearing active_run_id prematurely");

        var whileStopping = await stopCoord.PromptAsync(owner, sStop.SessionId, "during-stop", "web", "idem-during-stop");
        Require(!whileStopping.Accepted && whileStopping.ReasonCode == "session_busy",
            "P1-2 PromptAsync is still blocked while slow run is tearing down");

        allowSlowExit.TrySetResult();
        var stopOk = await stopTask.WaitAsync(TimeSpan.FromSeconds(5));
        Require(stopOk && Volatile.Read(ref activeOverlap) == 0,
            "P1-2 StopRunAsync returns true only after run exits without overlapping runs");

        // Retry with the exact same Idempotency-Key that previously failed with session_busy
        var retried = await stopCoord.PromptAsync(owner, sStop.SessionId, "retry-after-busy", "web", "idem-retry");
        await stopCoord.WaitForActiveRunIdleAsync(sStop.SessionId).WaitAsync(TimeSpan.FromSeconds(5));
        Require(retried.Accepted && !retried.Replayed && retried.RunId is not null,
            "P1-2 PromptAsync retry with previously rejected Idempotency-Key succeeds instead of returning null RunId replay");
    }

    private sealed class DelegateRunDispatcher(Func<AgentRunContext, Func<IReadOnlyList<AgentInputQueueItem>>, CancellationToken, ValueTask<AgentRunResult>> handler) : IAgentRunDispatcher
    {
        public ValueTask<AgentRunResult> DispatchRunAsync(AgentRunContext context, Func<IReadOnlyList<AgentInputQueueItem>> drainSteerInputs, CancellationToken ct)
            => handler(context, drainSteerInputs, ct);
    }

    internal sealed class InMemoryAgentSessionRepository : IAgentSessionRepository
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, AgentSessionRecord> _sessions = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<AgentRolloutEntry>> _rollouts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<AgentInputQueueItem>> _inputs = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<AgentModelAttempt>> _attempts = new(StringComparer.Ordinal);
        private ApprovalGranularity _workspaceDefault = ApprovalGranularity.ToolLevel;

        public AgentSessionRecord? GetSession(AgentAccessContext access, string sessionId)
        {
            var s = GetSessionInternal(sessionId);
            if (s is null) return null;
            AgentScopeGuard.EnsureCanAccessSession(access, s);
            return s;
        }

        public AgentSessionRecord? GetSessionInternal(string sessionId)
        {
            lock (_gate) return _sessions.TryGetValue(sessionId, out var s) ? s : null;
        }

        public IReadOnlyList<AgentSessionRecord> ListSessions(AgentAccessContext access, AgentScopeKind kind, string scopeKey, bool includeArchived = false, int limit = 50)
        {
            AgentScopeGuard.EnsureCanListScope(access, kind, scopeKey);
            lock (_gate) return _sessions.Values.Where(s => s.ScopeKind == kind && s.ScopeKey == scopeKey && s.Status != AgentSessionStatus.Deleted).Take(limit).ToList();
        }

        public AgentSessionRecord CreateSession(AgentAccessContext access, AgentSessionRecord initial, DateTimeOffset now)
        {
            AgentScopeGuard.EnsureCanListScope(access, initial.ScopeKind, initial.ScopeKey);
            lock (_gate)
            {
                var created = initial with { CreatedUnix = now.ToUnixTimeSeconds(), UpdatedUnix = now.ToUnixTimeSeconds(), LastActivityUnix = now.ToUnixTimeSeconds() };
                _sessions[created.SessionId] = created;
                _rollouts[created.SessionId] = [];
                _inputs[created.SessionId] = [];
                _attempts[created.SessionId] = [];
                return created;
            }
        }

        public bool TrySetActiveRun(string sessionId, string? expectedRunId, string? nextRunId, DateTimeOffset now)
        {
            lock (_gate)
            {
                if (!_sessions.TryGetValue(sessionId, out var s) || s.Status != AgentSessionStatus.Active || !string.Equals(s.ActiveRunId, expectedRunId, StringComparison.Ordinal))
                    return false;
                _sessions[sessionId] = s with { ActiveRunId = nextRunId, UpdatedUnix = now.ToUnixTimeSeconds() };
                return true;
            }
        }

        public bool UpdateStatus(AgentAccessContext access, string sessionId, AgentSessionStatus nextStatus, DateTimeOffset now)
        {
            var existing = GetSession(access, sessionId);
            if (existing is null) return false;
            AgentSessionTransitions.RequireTransition(existing.Status, nextStatus);
            lock (_gate)
            {
                _sessions[sessionId] = existing with { Status = nextStatus, UpdatedUnix = now.ToUnixTimeSeconds() };
                return true;
            }
        }
        public bool UpdateTitle(AgentAccessContext access, string sessionId, string title, bool autoNamed, DateTimeOffset now) => false;
        public bool UpdateTarget(AgentAccessContext access, string sessionId, string targetId, string cwd, DateTimeOffset now)
        {
            var s = GetSession(access, sessionId);
            if (s is null) return false;
            lock (_gate) { _sessions[sessionId] = s with { TargetId = targetId, Cwd = cwd, UpdatedUnix = now.ToUnixTimeSeconds() }; return true; }
        }
        public bool UpdateApprovalGranularity(AgentAccessContext access, string sessionId, ApprovalGranularity nextGranularity, DateTimeOffset now)
        {
            var s = GetSession(access, sessionId);
            if (s is null) return false;
            if (s.ScopeKind != AgentScopeKind.WorkspaceOwner)
                throw new UnauthorizedAccessException("full_access_workspace_only");
            lock (_gate)
            {
                var unix = now.ToUnixTimeSeconds();
                _sessions[sessionId] = s with { ApprovalGranularity = nextGranularity, UpdatedUnix = unix };
                var childIds = _sessions.Values
                    .Where(c => c.ScopeKind == AgentScopeKind.Subagent
                                && c.Status != AgentSessionStatus.Deleted
                                && string.Equals(c.ParentSessionId, sessionId, StringComparison.Ordinal))
                    .Select(c => c.SessionId)
                    .ToArray();
                foreach (var childId in childIds)
                {
                    _sessions[childId] = _sessions[childId] with { ApprovalGranularity = nextGranularity, UpdatedUnix = unix };
                }
                return true;
            }
        }
        public ApprovalGranularity GetWorkspaceDefaultApprovalGranularity() { lock (_gate) return _workspaceDefault; }
        public ApprovalGranularity SetWorkspaceDefaultApprovalGranularity(ApprovalGranularity nextDefault, DateTimeOffset now)
        {
            lock (_gate) { _workspaceDefault = nextDefault; return _workspaceDefault; }
        }
        public bool SetCurrentChatSession(AgentAccessContext access, string scopeKey, string sessionId, DateTimeOffset now) => false;

        public AgentRolloutEntry AppendRollout(string sessionId, AgentRolloutEntry entry, DateTimeOffset now)
        {
            lock (_gate)
            {
                var s = _sessions[sessionId];
                var seq = s.CurrentHeadSeq + 1;
                var saved = entry with { SessionId = sessionId, Seq = seq, CompactionEpoch = s.CompactionEpoch, CreatedUnix = now.ToUnixTimeSeconds() };
                _rollouts[sessionId].Add(saved);
                _sessions[sessionId] = s with { CurrentHeadSeq = seq, RolloutBytes = s.RolloutBytes + Encoding.UTF8.GetByteCount(saved.ContentText) };
                return saved;
            }
        }

        public AgentRolloutPage ReadRolloutPage(AgentAccessContext access, string sessionId, int compactionEpoch, long? beforeSeq, int limit)
        {
            var s = GetSession(access, sessionId)!;
            lock (_gate)
            {
                var items = _rollouts[sessionId]
                    .Where(e => compactionEpoch < 0 || e.CompactionEpoch == compactionEpoch)
                    .Where(e => beforeSeq is null || e.Seq < beforeSeq)
                    .ToList();
                return new AgentRolloutPage(items, null, s.CurrentHeadSeq);
            }
        }

        public IReadOnlyList<AgentSearchHit> SearchRollout(AgentAccessContext access, string query, IReadOnlyList<string>? sessionIds, int limit) => [];

        public (AgentInputQueueItem Item, bool Replayed) EnqueueInput(AgentInputQueueItem item, DateTimeOffset now)
        {
            lock (_gate)
            {
                var list = _inputs[item.SessionId];
                if (!string.IsNullOrWhiteSpace(item.IdempotencyKey))
                {
                    var dup = list.FirstOrDefault(x => x.State != AgentInputState.Cancelled
                        && string.Equals(x.IdempotencyKey, item.IdempotencyKey, StringComparison.Ordinal));
                    if (dup is not null) return (dup, true);
                }
                var saved = item with { SortOrder = list.Count, CreatedUnix = now.ToUnixTimeSeconds(), UpdatedUnix = now.ToUnixTimeSeconds() };
                list.Add(saved);
                return (saved, false);
            }
        }

        public IReadOnlyList<AgentInputQueueItem> ListPendingInputs(string sessionId)
        {
            lock (_gate) return _inputs[sessionId].Where(x => x.State == AgentInputState.Pending).OrderBy(x => x.SortOrder).ToList();
        }

        public bool TryPromoteToSteer(AgentAccessContext access, string sessionId, string inputId, DateTimeOffset now) => false;
        public bool TryUpdatePendingInput(AgentAccessContext access, string sessionId, string inputId, string nextPayloadJson, string nextDigest, DateTimeOffset now) => false;
        public bool TryReorderPendingInputs(AgentAccessContext access, string sessionId, IReadOnlyList<string> orderedInputIds, DateTimeOffset now) => false;

        public bool TryCancelPendingInput(AgentAccessContext access, string sessionId, string inputId, DateTimeOffset now)
        {
            lock (_gate)
            {
                var list = _inputs[sessionId];
                var idx = list.FindIndex(x => x.InputId == inputId && x.State == AgentInputState.Pending);
                if (idx < 0) return false;
                list[idx] = list[idx] with { State = AgentInputState.Cancelled, IdempotencyKey = null };
                return true;
            }
        }

        public AgentInputQueueItem? TryClaimNextPendingInput(string sessionId, string runId, IReadOnlyList<AgentInputKind> allowedKinds, DateTimeOffset now)
        {
            lock (_gate)
            {
                var list = _inputs[sessionId];
                var idx = list.FindIndex(x => x.State == AgentInputState.Pending && allowedKinds.Contains(x.Kind));
                if (idx < 0) return null;
                list[idx] = list[idx] with { State = AgentInputState.Consumed, ConsumedRunId = runId };
                return list[idx];
            }
        }

        public void RecordAttempt(AgentModelAttempt attempt, DateTimeOffset now)
        {
            lock (_gate) { _attempts[attempt.SessionId].Add(attempt); }
        }
        public IReadOnlyList<AgentModelAttempt> ListAttempts(AgentAccessContext access, string sessionId, int limit = 50)
        {
            lock (_gate) { return _attempts.TryGetValue(sessionId, out var list) ? list.TakeLast(limit).ToArray() : []; }
        }

        public AgentRolloutEntry CommitCompaction(string sessionId, string compactionId, string summaryText, long throughSeq, DateTimeOffset now)
        {
            lock (_gate)
            {
                var s = _sessions[sessionId];
                _sessions[sessionId] = s with { CompactionEpoch = s.CompactionEpoch + 1, ActiveCompactionId = compactionId };
                return AppendRollout(sessionId, new AgentRolloutEntry { SessionId = sessionId, EntryId = compactionId, Kind = AgentRolloutKind.CompactionSummary, Role = AgentRolloutRole.System, ContentText = summaryText, SourceSessionId = sessionId }, now);
            }
        }

        public AgentSessionRecord ForkDetached(AgentAccessContext access, string sourceSessionId, string newSessionId, string newTitle, long throughSeq, DateTimeOffset now)
        {
            var src = GetSession(access, sourceSessionId)!;
            lock (_gate)
            {
                var copied = _rollouts[sourceSessionId].Where(e => e.Seq <= throughSeq).Select(e => e with { SessionId = newSessionId, EntryId = Guid.NewGuid().ToString("N") }).ToList();
                var forked = src with { SessionId = newSessionId, Title = newTitle, IsCurrent = false, ActiveRunId = null, ForkedFromSessionId = sourceSessionId, ForkedAtSeq = throughSeq, CurrentHeadSeq = copied.Count > 0 ? copied[^1].Seq : 0 };
                _sessions[newSessionId] = forked;
                _rollouts[newSessionId] = copied;
                _inputs[newSessionId] = [];
                _attempts[newSessionId] = [];
                return forked;
            }
        }

        public (int DeletedAttempts, int DeletedRolloutRows, long WorkspaceTotalBytes) PruneRetention(DateTimeOffset now) => (0, 0, 0);

        public int ReconcileRestartStates(DateTimeOffset now)
        {
            lock (_gate)
            {
                var count = 0;
                foreach (var k in _sessions.Keys.ToList())
                {
                    if (_sessions[k].ActiveRunId is not null) { _sessions[k] = _sessions[k] with { ActiveRunId = null }; count++; }
                }
                return count;
            }
        }
    }

    private static void Require(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("ASSERTION FAILED: " + label);
    }

    private static void ExpectThrows<TException>(Action action, string expectedMsg) where TException : Exception
    {
        try { action(); }
        catch (TException ex) when (ex.Message.Contains(expectedMsg, StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}('{expectedMsg}')");
    }
}
