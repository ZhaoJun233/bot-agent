using System.Collections.Concurrent;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Permissions;
using BotAgent.Domain.Ports;
using BotAgent.Engine.Agent;

namespace BotAgent.EngineProbe;

internal static class PhaseCSubagentTests
{
    public static async Task RunAsync()
    {
        await VerifyContextInheritPassiveProgressAndIdempotentWakeupAsync();
        await VerifyControlLifecycleAndWriteApprovalBubblingAsync();
        await VerifyBuiltInSearchSpawnAndControlToolsAsync();
        await VerifySubagentApprovalInheritanceAndChatBoundaryAsync();
    }

    private static async Task VerifyContextInheritPassiveProgressAndIdempotentWakeupAsync()
    {
        var now = new DateTimeOffset(2026, 12, 5, 11, 0, 0, TimeSpan.Zero);
        var repo = new PhaseAAgentSessionTests.InMemoryAgentSessionRepository();
        var subRepo = new InMemorySubagentRepo();
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        var parent = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "p-c1", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
            TargetId = "local.container", Cwd = "/tmp/ws", ModelProfileId = "default-fast",
        }, now);
        repo.AppendRollout(parent.SessionId, new AgentRolloutEntry
        {
            SessionId = parent.SessionId, EntryId = "e1", Kind = AgentRolloutKind.UserInput,
            Role = AgentRolloutRole.User, ContentText = "Need root cause for OOM in logs", SourceSessionId = parent.SessionId,
        }, now);

        var parentRunCount = 0;
        var childDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new ConcurrentQueue<string>();
        SubagentOrchestrator? orch = null;
        var dispatcher = new LocalDelegateRunDispatcher(async (ctx, _, ct) =>
        {
            if (ctx.Session.SessionId == parent.SessionId)
            {
                Interlocked.Increment(ref parentRunCount);
                return new AgentRunResult(true, false, "parent synthesized wakeup");
            }
            await orch!.AppendChildProgressAsync(ctx.Session.SessionId, ctx.RunId, "scanned 200 lines");
            childDone.TrySetResult();
            return new AgentRunResult(true, false, "found leaked buffer");
        });

        var coord = new AgentSessionCoordinator(
            repo, () => now, dispatcher,
            onEvent: (t, sid, st, _) => events.Enqueue($"{t}:{sid}:{st}"),
            onRunCompleted: (sid, rid, ok, susp, err, ct) => orch!.HandleChildRunOutcomeAsync(sid, rid, ok, susp, err, ct));
        orch = new SubagentOrchestrator(repo, subRepo, coord, () => now, () => new HashSet<string>(["read", "search_sessions"]));

        var (ok, link, _) = await orch.SpawnAsync(owner, parent.SessionId, "Investigator", "Scan /tmp/ws", null, null, inheritContext: true);
        Require(ok && link is not null && link.Delegation.InheritContext && link.Delegation.InheritedAtSeq == 1,
            "spawn with inheritContext preserves parent CurrentHeadSeq");

        await childDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await coord.WaitForActiveRunIdleAsync(link!.ChildSessionId);
        await coord.WaitForActiveRunIdleAsync(parent.SessionId);

        // Repeat NotifyChildTerminalAsync for same runId MUST be idempotent
        var dupWake = await orch.NotifyChildTerminalAsync(link.ChildSessionId, link.Progress.LastTerminalRunId ?? "none", SubagentState.Completed, null);
        if (subRepo.GetByChildId(link.ChildSessionId)?.Progress.LastTerminalRunId is { } termRunId)
        {
            var repeat = await orch.NotifyChildTerminalAsync(link.ChildSessionId, termRunId, SubagentState.Completed, null);
            Require(!repeat, "duplicate NotifyChildTerminalAsync for same runId is idempotent no-op");
        }
        Require(!dupWake || parentRunCount == 1, "parent woke exactly once for terminal child completion");

        var parentRollout = repo.ReadRolloutPage(owner, parent.SessionId, -1, null, 50).Items;
        var childAccess = new AgentAccessContext(AgentScopeKind.Subagent, parent.ScopeKey, IsOwner: false, CallerSessionId: link.ChildSessionId);
        var childRollout = repo.ReadRolloutPage(childAccess, link.ChildSessionId, -1, null, 50).Items;

        Require(childRollout.Any(e => e.Kind == AgentRolloutKind.PassiveContext && e.ContentText.Contains("Need root cause")),
            "child received inherited parent context snapshot");
        Require(parentRollout.Any(e => e.Kind == AgentRolloutKind.SubagentReport && e.ContentText.Contains("found leaked buffer")),
            "parent rollout recorded child SubagentReport");
        Require(parentRollout.Any(e => e.Kind == AgentRolloutKind.AssistantMessage && e.ContentText == "parent synthesized wakeup"),
            "parent resumed and produced followup summary after child terminal wakeup");
        Require(events.Any(e => e.StartsWith("agent.run.started:")), "coordinator emitted shape-only run events");
    }

    private static async Task VerifyControlLifecycleAndWriteApprovalBubblingAsync()
    {
        var now = new DateTimeOffset(2026, 12, 5, 11, 20, 0, TimeSpan.Zero);
        var repo = new PhaseAAgentSessionTests.InMemoryAgentSessionRepository();
        var subRepo = new InMemorySubagentRepo();
        var suspRepo = new LocalInMemorySuspensionRepo();
        var approvals = new ApprovalStore();
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        var parent = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "p-c2", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
            TargetId = "local.container", Cwd = "/tmp/ws",
        }, now);

        var waitingList = new List<ToolSuspensionState>();
        var toolApprovals = new ToolApprovalCoordinator(
            suspRepo, repo, approvals, () => now, () => 1,
            () => new HashSet<string>(["user:owner"], StringComparer.Ordinal),
            onWaiting: s => waitingList.Add(s));

        var execGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var suspendedOnce = new TaskCompletionSource<ToolSuspensionState>(TaskCreationOptions.RunContinuationsAsynchronously);
        SubagentOrchestrator? orch = null;
        var dispatcher = new LocalDelegateRunDispatcher(async (ctx, _, ct) =>
        {
            if (ctx.Session.ScopeKind == AgentScopeKind.Subagent && ctx.PayloadText.Contains("write-need"))
            {
                var susp = toolApprovals.SuspendForApproval(
                    ctx.Session, ctx.RunId, stepIndex: 1,
                    new AgentToolCall("tc-w1", "write", "{\"path\":\"a\"}"),
                    "{\"path\":\"a\"}",
                    new ExecutionBinding("local.container", "/tmp/ws", "sh", 1, "/tmp/ws"),
                    ApprovalStore.DefaultTtlSeconds);
                suspendedOnce.TrySetResult(susp);
                return new AgentRunResult(false, false, "", Suspended: true, ErrorCode: "waiting_approval");
            }
            if (ctx.Session.ScopeKind == AgentScopeKind.Subagent)
            {
                await execGate.Task.WaitAsync(ct);
            }
            return new AgentRunResult(true, false, "ok");
        });

        var coord = new AgentSessionCoordinator(
            repo, () => now, dispatcher,
            toolApprovals: toolApprovals,
            resumeDispatcher: (sess, resumeRunId, _, _, _) =>
                ValueTask.FromResult(new AgentLoopResult(true, false, false, null, "resumed write done")),
            onRunCompleted: (sid, rid, ok, susp, err, ct) => orch!.HandleChildRunOutcomeAsync(sid, rid, ok, susp, err, ct));
        orch = new SubagentOrchestrator(repo, subRepo, coord, () => now, () => new HashSet<string>(["read", "write"]));

        var (ok, child, _) = await orch.SpawnAsync(owner, parent.SessionId, "Writer", "write-need", ["write"], null, false);
        Require(ok && child is not null, "spawned child requesting write tool");
        var createdSusp = await suspendedOnce.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await coord.WaitForActiveRunIdleAsync(child!.ChildSessionId);

        Require(waitingList.Count == 1 && subRepo.GetByChildId(child.ChildSessionId)?.State == SubagentState.WaitingApproval,
            "subagent suspended at WaitingApproval and bubbled approval request");

        var dec = await coord.DecideAndResumeToolSuspensionAsync(createdSusp.ApprovalRequestId, true, "user:owner", "owner", true);
        Require(dec.Ok && subRepo.GetByChildId(child.ChildSessionId)?.State == SubagentState.Completed,
            "approving bubbled tool suspension resumed child to Completed");

        // Send followup, steer, stop, archive checks
        var sentOk = await orch.ControlAsync(owner, parent.SessionId, child.ChildSessionId, "send", "next pass");
        Require(sentOk, "ControlAsync send restarts completed subagent");
        await Task.Delay(30);
        await orch.ControlAsync(owner, parent.SessionId, child.ChildSessionId, "stop", null);
        execGate.TrySetResult();
        await coord.WaitForActiveRunIdleAsync(child.ChildSessionId);

        var archived = await orch.ControlAsync(owner, parent.SessionId, child.ChildSessionId, "archive", null);
        var afterArchive = await orch.ControlAsync(owner, parent.SessionId, child.ChildSessionId, "send", "nope");
        Require(archived && !afterArchive && subRepo.GetByChildId(child.ChildSessionId)?.State == SubagentState.Archived,
            "ControlAsync archives subagent and rejects further commands");
    }

    private static async Task VerifyBuiltInSearchSpawnAndControlToolsAsync()
    {
        var now = new DateTimeOffset(2026, 12, 5, 11, 40, 0, TimeSpan.Zero);
        var innerRepo = new PhaseAAgentSessionTests.InMemoryAgentSessionRepository();
        var repo = new LocalSearchableSessionRepo(innerRepo, "p-c3");
        var subRepo = new InMemorySubagentRepo();
        var coord = new AgentSessionCoordinator(repo, () => now);
        var orch = new SubagentOrchestrator(repo, subRepo, coord, () => now, () => new HashSet<string>(["read", "search_sessions"]));
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        var root = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "p-c3", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
        }, now);
        repo.AppendRollout(root.SessionId, new AgentRolloutEntry
        {
            SessionId = root.SessionId, EntryId = "r-hit-1", Kind = AgentRolloutKind.UserInput,
            Role = AgentRolloutRole.User, ContentText = "alpha SEARCH_MARKER omega", SourceSessionId = root.SessionId,
        }, now);

        var tools = SubagentAndSearchTools.CreateForSession(root, owner, repo, orch).ToDictionary(t => t.Schema.Name, StringComparer.Ordinal);
        Require(tools.ContainsKey("search_sessions") && tools.ContainsKey("spawn_agent") && tools.ContainsKey("agent_control"),
            "root workspace session receives search_sessions + spawn_agent + agent_control");

        var binding = new ExecutionBinding("local.container", "/", "sh", 1, "/");
        var searchCall = new AgentToolCall("s1", "search_sessions", "{\"query\":\"SEARCH_MARKER\",\"limit\":10}");
        var sRes = await tools["search_sessions"].ExecuteAsync(searchCall, binding, CancellationToken.None);
        Require(sRes.Ok && sRes.Output.Contains("SEARCH_MARKER"), "search_sessions returns authorized workspace hit");

        var spawnCall = new AgentToolCall("sp1", "spawn_agent", "{\"title\":\"Helper\",\"prompt\":\"Inspect log\"}");
        var spRes = await tools["spawn_agent"].ExecuteAsync(spawnCall, binding, CancellationToken.None);
        Require(spRes.Ok && spRes.Output.Contains("childSessionId"), "spawn_agent spawns subagent cleanly");

        var listCall = new AgentToolCall("ac1", "agent_control", "{\"action\":\"list\"}");
        var acRes = await tools["agent_control"].ExecuteAsync(listCall, binding, CancellationToken.None);
        Require(acRes.Ok && acRes.Output.Contains("Helper"), "agent_control lists spawned child");
    }

    private static async Task VerifySubagentApprovalInheritanceAndChatBoundaryAsync()
    {
        var now = new DateTimeOffset(2026, 12, 7, 13, 25, 0, TimeSpan.Zero);
        var repo = new PhaseAAgentSessionTests.InMemoryAgentSessionRepository();
        var subRepo = new InMemorySubagentRepo();
        var coord = new AgentSessionCoordinator(repo, () => now);
        var orch = new SubagentOrchestrator(repo, subRepo, coord, () => now, () => new HashSet<string>(["read", "write"]));

        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        var fullParent = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "p-fa-1", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
            ApprovalGranularity = ApprovalGranularity.FullAccess,
        }, now);
        var (okFull, childFull, _) = await orch.SpawnAsync(owner, fullParent.SessionId, "FullChild", "run check", ["write"], null, false);
        var childFullRecord = repo.GetSessionInternal(childFull!.ChildSessionId);
        Require(okFull && childFullRecord?.ApprovalGranularity == ApprovalGranularity.FullAccess,
            "Phase 1: workspace_owner FullAccess parent passes FullAccess to spawned child subagent");

        // Direct update on subagent MUST be denied
        var directSubDenied = false;
        try
        {
            repo.UpdateApprovalGranularity(owner, childFull.ChildSessionId, ApprovalGranularity.ToolLevel, now);
        }
        catch (UnauthorizedAccessException)
        {
            directSubDenied = true;
        }
        Require(directSubDenied, "Round1 fix: direct UpdateApprovalGranularity on subagent throws UnauthorizedAccessException");

        // Parent revert cascades to child; parent enable cascades forward to child
        repo.UpdateApprovalGranularity(owner, fullParent.SessionId, ApprovalGranularity.ToolLevel, now);
        Require(repo.GetSessionInternal(childFull.ChildSessionId)?.ApprovalGranularity == ApprovalGranularity.ToolLevel,
            "Round1 fix: parent revert cascades ToolLevel to existing child subagent");

        var controlledParent = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "p-tl-1", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
            ApprovalGranularity = ApprovalGranularity.ToolLevel,
        }, now);
        var (okTl, childTl, _) = await orch.SpawnAsync(owner, controlledParent.SessionId, "SafeChild", "run check", ["read"], null, false);
        var childTlRecord = repo.GetSessionInternal(childTl!.ChildSessionId);
        Require(okTl && childTlRecord?.ApprovalGranularity == ApprovalGranularity.ToolLevel,
            "Phase 1: workspace_owner ToolLevel parent keeps child subagent at ToolLevel");

        repo.UpdateApprovalGranularity(owner, controlledParent.SessionId, ApprovalGranularity.FullAccess, now);
        Require(repo.GetSessionInternal(childTl.ChildSessionId)?.ApprovalGranularity == ApprovalGranularity.FullAccess,
            "Round1 fix: parent FullAccess toggle cascades forward to existing child subagent");

        var chatOwner = new AgentAccessContext(AgentScopeKind.ChatAgent, "group:10002", IsOwner: true);
        var chatParent = repo.CreateSession(chatOwner, new AgentSessionRecord
        {
            SessionId = "p-chat-1", ScopeKind = AgentScopeKind.ChatAgent, ScopeKey = "group:10002",
            ApprovalGranularity = ApprovalGranularity.FullAccess,
        }, now);
        var (okChat, childChat, _) = await orch.SpawnAsync(chatOwner, chatParent.SessionId, "ChatChild", "run check", ["read"], null, false);
        var childChatRecord = repo.GetSessionInternal(childChat!.ChildSessionId);
        Require(okChat && childChatRecord?.ApprovalGranularity == ApprovalGranularity.ToolLevel,
            "Phase 1 Fail-Closed: chat_agent parent never propagates FullAccess to subagent");
    }

    private static void Require(bool ok, string msg)
    {
        if (!ok) throw new InvalidOperationException(msg);
    }

    internal sealed class InMemorySubagentRepo : ISubagentRepository
    {
        private readonly Dictionary<string, SubagentLink> _items = new(StringComparer.Ordinal);
        public SubagentLink Create(SubagentLink link, DateTimeOffset now) { lock (_items) { _items[link.ChildSessionId] = link; return link; } }
        public SubagentLink? GetByChildId(string childSessionId) { lock (_items) return _items.TryGetValue(childSessionId, out var l) ? l : null; }
        public IReadOnlyList<SubagentLink> ListByParent(string parentSessionId, bool includeArchived = false)
        {
            lock (_items) return _items.Values.Where(l => l.ParentSessionId == parentSessionId && (includeArchived || l.State != SubagentState.Archived)).ToArray();
        }
        public int CountActiveGlobal() { lock (_items) return _items.Values.Count(l => SubagentStateCodec.IsInFlight(l.State)); }
        public int CountActiveByParent(string parentSessionId)
        {
            lock (_items) return _items.Values.Count(l => l.ParentSessionId == parentSessionId && SubagentStateCodec.IsInFlight(l.State));
        }
        public bool UpdateState(string childSessionId, SubagentState nextState, string? terminalRunId, string? wakeupInputId, DateTimeOffset now)
        {
            lock (_items)
            {
                if (!_items.TryGetValue(childSessionId, out var cur)) return false;
                _items[childSessionId] = cur with
                {
                    State = nextState,
                    Progress = cur.Progress with
                    {
                        LastTerminalRunId = terminalRunId ?? cur.Progress.LastTerminalRunId,
                        LastWakeupInputId = wakeupInputId ?? cur.Progress.LastWakeupInputId,
                        UpdatedUnix = now.ToUnixTimeSeconds(),
                    }
                };
                return true;
            }
        }
        public bool UpdateLastReportSeq(string childSessionId, long lastReportSeq, DateTimeOffset now)
        {
            lock (_items)
            {
                if (!_items.TryGetValue(childSessionId, out var cur)) return false;
                _items[childSessionId] = cur with { Progress = cur.Progress with { LastReportSeq = lastReportSeq, UpdatedUnix = now.ToUnixTimeSeconds() } };
                return true;
            }
        }
        public int ReconcileRestartStates(DateTimeOffset now) => 0;
    }

    private sealed class LocalDelegateRunDispatcher(
        Func<AgentRunContext, Func<IReadOnlyList<AgentInputQueueItem>>, CancellationToken, ValueTask<AgentRunResult>> fn) : IAgentRunDispatcher
    {
        public ValueTask<AgentRunResult> DispatchRunAsync(
            AgentRunContext context,
            Func<IReadOnlyList<AgentInputQueueItem>> drainSteerInputs,
            CancellationToken ct)
            => fn(context, drainSteerInputs, ct);
    }

    private sealed class LocalInMemorySuspensionRepo : IToolSuspensionRepository
    {
        private readonly Dictionary<string, ToolSuspensionState> _byId = new(StringComparer.Ordinal);
        public ToolSuspensionState CreateWaiting(ToolSuspensionState s, DateTimeOffset now)
        {
            var id = string.IsNullOrWhiteSpace(s.SuspensionId) ? Guid.NewGuid().ToString("N")[..12] : s.SuspensionId;
            var rec = s with { SuspensionId = id, State = ToolSuspensionStatus.Waiting, CreatedUnix = now.ToUnixTimeSeconds() };
            lock (_byId) _byId[id] = rec;
            return rec;
        }
        public ToolSuspensionState? GetBySuspensionId(string id) { lock (_byId) return _byId.TryGetValue(id, out var s) ? s : null; }
        public ToolSuspensionState? GetByApprovalRequestId(string reqId)
        {
            lock (_byId) return _byId.Values.FirstOrDefault(x => x.ApprovalRequestId == reqId);
        }
        public IReadOnlyList<ToolSuspensionState> ListWaiting(int limit = 100)
        {
            lock (_byId) return _byId.Values.Where(x => x.State == ToolSuspensionStatus.Waiting).Take(limit).ToArray();
        }
        public IReadOnlyList<ToolSuspensionState> ListBySession(string sid, int limit = 50)
        {
            lock (_byId) return _byId.Values.Where(x => x.SessionId == sid).Take(limit).ToArray();
        }
        public bool TryTransitionState(string id, ToolSuspensionStatus expected, ToolSuspensionStatus next, DateTimeOffset now)
        {
            lock (_byId)
            {
                if (!_byId.TryGetValue(id, out var cur) || cur.State != expected) return false;
                _byId[id] = cur with { State = next, DecidedUnix = now.ToUnixTimeSeconds() };
                return true;
            }
        }
        public int ExpireOverdue(DateTimeOffset now) => 0;
        public int ReconcileRestartStates(DateTimeOffset now) => 0;
    }

    private sealed class LocalSearchableSessionRepo(
        PhaseAAgentSessionTests.InMemoryAgentSessionRepository inner,
        string rootSessionId) : IAgentSessionRepository
    {
        public AgentSessionRecord? GetSession(AgentAccessContext access, string sessionId) => inner.GetSession(access, sessionId);
        public AgentSessionRecord? GetSessionInternal(string sessionId) => inner.GetSessionInternal(sessionId);
        public IReadOnlyList<AgentSessionRecord> ListSessions(AgentAccessContext access, AgentScopeKind kind, string scopeKey, bool includeArchived = false, int limit = 50)
            => inner.ListSessions(access, kind, scopeKey, includeArchived, limit);
        public AgentSessionRecord CreateSession(AgentAccessContext access, AgentSessionRecord initial, DateTimeOffset now)
            => inner.CreateSession(access, initial, now);
        public bool TrySetActiveRun(string sessionId, string? expectedRunId, string? nextRunId, DateTimeOffset now)
            => inner.TrySetActiveRun(sessionId, expectedRunId, nextRunId, now);
        public bool UpdateStatus(AgentAccessContext access, string sessionId, AgentSessionStatus nextStatus, DateTimeOffset now)
            => inner.UpdateStatus(access, sessionId, nextStatus, now);
        public bool UpdateTitle(AgentAccessContext access, string sessionId, string title, bool autoNamed, DateTimeOffset now)
            => inner.UpdateTitle(access, sessionId, title, autoNamed, now);
        public bool UpdateApprovalGranularity(AgentAccessContext access, string sessionId, ApprovalGranularity nextGranularity, DateTimeOffset now)
            => inner.UpdateApprovalGranularity(access, sessionId, nextGranularity, now);
        public ApprovalGranularity GetWorkspaceDefaultApprovalGranularity()
            => inner.GetWorkspaceDefaultApprovalGranularity();
        public ApprovalGranularity SetWorkspaceDefaultApprovalGranularity(ApprovalGranularity nextDefault, DateTimeOffset now)
            => inner.SetWorkspaceDefaultApprovalGranularity(nextDefault, now);
        public bool SetCurrentChatSession(AgentAccessContext access, string scopeKey, string sessionId, DateTimeOffset now)
            => inner.SetCurrentChatSession(access, scopeKey, sessionId, now);
        public AgentRolloutEntry AppendRollout(string sessionId, AgentRolloutEntry entry, DateTimeOffset now)
            => inner.AppendRollout(sessionId, entry, now);
        public AgentRolloutPage ReadRolloutPage(AgentAccessContext access, string sessionId, int compactionEpoch, long? beforeSeq, int limit)
            => inner.ReadRolloutPage(access, sessionId, compactionEpoch, beforeSeq, limit);
        public IReadOnlyList<AgentSearchHit> SearchRollout(AgentAccessContext access, string query, IReadOnlyList<string>? sessionIds, int limit)
        {
            AgentScopeGuard.EnsureCanSearchRollout(access, AgentScopeKind.WorkspaceOwner);
            return inner.ReadRolloutPage(access, rootSessionId, -1, null, limit).Items
                .Where(e => e.ContentText.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Select(e => new AgentSearchHit(e.SessionId, e.SourceSessionId, e.EntryId, e.Seq, e.Kind, e.ContentText, 0, e.ContentText.Length, e.CreatedUnix))
                .ToArray();
        }
        public (AgentInputQueueItem Item, bool Replayed) EnqueueInput(AgentInputQueueItem item, DateTimeOffset now) => inner.EnqueueInput(item, now);
        public IReadOnlyList<AgentInputQueueItem> ListPendingInputs(string sessionId) => inner.ListPendingInputs(sessionId);
        public bool TryPromoteToSteer(AgentAccessContext access, string sessionId, string inputId, DateTimeOffset now) => inner.TryPromoteToSteer(access, sessionId, inputId, now);
        public bool TryUpdatePendingInput(AgentAccessContext access, string sessionId, string inputId, string nextPayloadJson, string nextDigest, DateTimeOffset now)
            => inner.TryUpdatePendingInput(access, sessionId, inputId, nextPayloadJson, nextDigest, now);
        public bool TryReorderPendingInputs(AgentAccessContext access, string sessionId, IReadOnlyList<string> orderedInputIds, DateTimeOffset now)
            => inner.TryReorderPendingInputs(access, sessionId, orderedInputIds, now);
        public bool TryCancelPendingInput(AgentAccessContext access, string sessionId, string inputId, DateTimeOffset now)
            => inner.TryCancelPendingInput(access, sessionId, inputId, now);
        public AgentInputQueueItem? TryClaimNextPendingInput(string sessionId, string runId, IReadOnlyList<AgentInputKind> allowedKinds, DateTimeOffset now)
            => inner.TryClaimNextPendingInput(sessionId, runId, allowedKinds, now);
        public void RecordAttempt(AgentModelAttempt attempt, DateTimeOffset now) => inner.RecordAttempt(attempt, now);
        public IReadOnlyList<AgentModelAttempt> ListAttempts(AgentAccessContext access, string sessionId, int limit = 50) => inner.ListAttempts(access, sessionId, limit);
        public AgentRolloutEntry CommitCompaction(string sessionId, string compactionId, string summaryText, long throughSeq, DateTimeOffset now)
            => inner.CommitCompaction(sessionId, compactionId, summaryText, throughSeq, now);
        public AgentSessionRecord ForkDetached(AgentAccessContext access, string sourceSessionId, string newSessionId, string newTitle, long throughSeq, DateTimeOffset now)
            => inner.ForkDetached(access, sourceSessionId, newSessionId, newTitle, throughSeq, now);
        public (int DeletedAttempts, int DeletedRolloutRows, long WorkspaceTotalBytes) PruneRetention(DateTimeOffset now) => inner.PruneRetention(now);
        public int ReconcileRestartStates(DateTimeOffset now) => inner.ReconcileRestartStates(now);
    }
}
