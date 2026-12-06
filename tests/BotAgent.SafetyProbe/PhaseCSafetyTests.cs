using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;
using BotAgent.Engine.Agent;

namespace BotAgent.SafetyProbe;

internal static class PhaseCSafetyTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        VerifySubagentPolicyAndPrivilegeStripping(check);
        await VerifyOrchestratorBoundariesAsync(check);
    }

    private static void VerifySubagentPolicyAndPrivilegeStripping(Action<bool, string> check)
    {
        var parentAllowed = new HashSet<string>(
            ["read", "write", "edit_file", "bash", "search_sessions", "spawn_agent", "agent_control", "send_message", "qq_send", "im.reply"],
            StringComparer.Ordinal);

        var defaultTools = SubagentPolicy.ComputeDelegatedTools(parentAllowed, null);
        check(defaultTools.SequenceEqual(["read", "search_sessions"])
            && !defaultTools.Contains("write")
            && !defaultTools.Contains("bash")
            && !defaultTools.Contains("spawn_agent")
            && !defaultTools.Contains("send_message"),
            "Q7: subagent default tool subset is read-only and excludes spawn/send_message");

        var escalated = SubagentPolicy.ComputeDelegatedTools(
            parentAllowed,
            ["write", "spawn_agent", "agent_control", "send_message", "qq_send", "im.reply", "platform.send_text", "undeclared_tool"]);
        check(escalated.SequenceEqual(["write"]),
            "Q7: subagent requested tools intersect parent allowlist and permanently strip IM send_message / nesting / undeclared tools");
    }

    private static async Task VerifyOrchestratorBoundariesAsync(Action<bool, string> check)
    {
        var now = new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);
        var sessions = new MemorySessionRepo();
        var subagents = new MemorySubagentRepo();
        var coordinator = new AgentSessionCoordinator(sessions, () => now);
        var allowedSet = new HashSet<string>(["read", "write", "bash", "search_sessions"], StringComparer.Ordinal);
        var orch = new SubagentOrchestrator(
            sessions, subagents, coordinator, () => now,
            () => allowedSet,
            isModelProfileAllowed: id => id == "allowed-fast");

        var ownerAccess = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        var nonOwnerAccess = new AgentAccessContext(AgentScopeKind.ChatAgent, "group:10001", IsOwner: false);

        var wsRoot = sessions.CreateSession(ownerAccess, new AgentSessionRecord
        {
            SessionId = "ws-root-safe", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner", TargetId = "local.container",
        }, now);
        var chatSess = sessions.CreateSession(nonOwnerAccess, new AgentSessionRecord
        {
            SessionId = "chat-priv-safe", ScopeKind = AgentScopeKind.ChatAgent, ScopeKey = "group:10001", TargetId = "local.container",
        }, now);
        sessions.AppendRollout(chatSess.SessionId, new AgentRolloutEntry
        {
            SessionId = chatSess.SessionId, EntryId = "e-chat-secret", Kind = AgentRolloutKind.UserInput,
            Role = AgentRolloutRole.User, ContentText = "SYNTHETIC_GROUP_SECRET", SourceSessionId = chatSess.SessionId,
        }, now);

        // 1. Non-owner cannot spawn
        var (okNonOwner, _, reasonNonOwner) = await orch.SpawnAsync(
            nonOwnerAccess, chatSess.SessionId, "Denied", "do something", null, null, false);
        check(!okNonOwner && reasonNonOwner == "owner_required",
            "Q7: non-owner caller refused by SubagentOrchestrator (owner_required)");

        // 2. Non-allowlisted model profile fails closed
        var (okBadModel, _, reasonBadModel) = await orch.SpawnAsync(
            ownerAccess, wsRoot.SessionId, "BadModel", "run", null, "rogue-model", false);
        check(!okBadModel && reasonBadModel == "model_profile_not_allowed",
            "Q7: non-allowlisted modelProfileId rejected fail-closed");

        // 3. Workspace owner cannot spawn under chat_agent or search chat_agent
        var (okCrossScope, _, reasonCross) = await orch.SpawnAsync(
            ownerAccess, chatSess.SessionId, "Cross", "run", null, null, false);
        check(!okCrossScope && reasonCross == "scope_not_allowed",
            "Q3/Q7: workspace:owner cannot spawn subagent on chat_agent session");

        var searchTool = new SubagentAndSearchTools.SearchSessionsTool(sessions, ownerAccess);
        var searchRes = await searchTool.ExecuteAsync(
            new AgentToolCall("c1", "search_sessions", "{\"query\":\"SYNTHETIC_GROUP_SECRET\",\"limit\":50}"),
            new ExecutionBinding("local.container", "/", "sh", 1, "/"), CancellationToken.None);
        check(searchRes.Ok && !searchRes.Output.Contains("SYNTHETIC_GROUP_SECRET", StringComparison.Ordinal),
            "Q3: search_sessions never returns chat_agent rollout content to workspace:owner");

        bool chatSearchBlocked = false;
        try { AgentScopeGuard.EnsureCanSearchRollout(nonOwnerAccess, AgentScopeKind.WorkspaceOwner); }
        catch (UnauthorizedAccessException) { chatSearchBlocked = true; }
        bool searchChatTargetBlocked = false;
        try { AgentScopeGuard.EnsureCanSearchRollout(ownerAccess, AgentScopeKind.ChatAgent); }
        catch (UnauthorizedAccessException) { searchChatTargetBlocked = true; }
        check(chatSearchBlocked && searchChatTargetBlocked,
            "Q3: AgentScopeGuard blocks cross-scope rollout search in both directions");

        // 4. Spawn 2 children (per-root cap = 2) -> 3rd blocked; and 2nd-level nesting blocked
        var (ok1, child1, _) = await orch.SpawnAsync(ownerAccess, wsRoot.SessionId, "Child 1", "p1", ["read", "send_message"], "allowed-fast", false);
        var (ok2, child2, _) = await orch.SpawnAsync(ownerAccess, wsRoot.SessionId, "Child 2", "p2", null, null, false);
        var (ok3, _, capReason) = await orch.SpawnAsync(ownerAccess, wsRoot.SessionId, "Child 3", "p3", null, null, false);
        check(ok1 && child1 is not null && !child1.Delegation.DelegatedTools.Contains("send_message")
            && ok2 && child2 is not null && !ok3 && capReason == "subagent_parent_limit_reached",
            "Q7: per-root cap (=2) enforced and child delegatedTools strips send_message");

        // Nesting check on child1
        var child1Record = sessions.GetSessionInternal(child1!.ChildSessionId)!;
        var child1Access = new AgentAccessContext(AgentScopeKind.Subagent, child1.RootScopeKey, IsOwner: true, CallerSessionId: child1.ChildSessionId);
        var (okNest, _, nestReason) = await orch.SpawnAsync(child1Access, child1.ChildSessionId, "Grandchild", "boom", null, null, false);
        var spawnToolChild = new SubagentAndSearchTools.SpawnAgentTool(child1Record, child1Access, orch);
        var spawnPrep = spawnToolChild.TryPrepare(
            new AgentToolCall("tc-nest", "spawn_agent", "{\"title\":\"x\",\"prompt\":\"y\"}"),
            new ExecutionBinding("local.container", "/", "sh", 1, "/"), out _, out var toolErr);
        var extraTools = SubagentAndSearchTools.CreateForSession(child1Record, child1Access, sessions, orch);
        check(!okNest && nestReason == "subagent_nesting_forbidden" && !spawnPrep && toolErr == "subagent_nesting_forbidden"
            && extraTools.Count == 0,
            "Q7: subagent 2nd-level nesting forbidden at orchestrator, tool guard, and tool catalog");

        // 5. Global active cap (= 6 across multiple roots)
        var otherRoots = new List<AgentSessionRecord>();
        for (var i = 0; i < 2; i++)
        {
            var r = sessions.CreateSession(ownerAccess, new AgentSessionRecord
            {
                SessionId = "ws-root-extra-" + i, ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner", TargetId = "local.container",
            }, now);
            otherRoots.Add(r);
            await orch.SpawnAsync(ownerAccess, r.SessionId, $"E{i}-A", "a", null, null, false);
            await orch.SpawnAsync(ownerAccess, r.SessionId, $"E{i}-B", "b", null, null, false);
        }
        var extraRoot3 = sessions.CreateSession(ownerAccess, new AgentSessionRecord
        {
            SessionId = "ws-root-extra-2", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner", TargetId = "local.container",
        }, now);
        var (okGlobal, _, globalReason) = await orch.SpawnAsync(ownerAccess, extraRoot3.SessionId, "OverGlobal", "x", null, null, false);
        check(!okGlobal && globalReason == "subagent_global_limit_reached",
            "Q7: global active subagent cap (=6) fail-closed enforced");

        // 6. P1-4: Subagent caller isolation & non-owner subagent rejection
        var siblingRecord = sessions.GetSessionInternal(child2!.ChildSessionId)!;
        var chatChild = sessions.CreateSession(
            new AgentAccessContext(AgentScopeKind.ChatAgent, "group:10001", IsOwner: true),
            new AgentSessionRecord
            {
                SessionId = "sub-chat-1",
                ScopeKind = AgentScopeKind.Subagent,
                ScopeKey = "group:10001",
                ParentSessionId = chatSess.SessionId,
            },
            now);
        var chatChildAccess = new AgentAccessContext(AgentScopeKind.Subagent, "group:10001", IsOwner: false, CallerSessionId: chatChild.SessionId);
        var chatSibling = new AgentSessionRecord { SessionId = "sub-chat-sib", ScopeKind = AgentScopeKind.Subagent, ScopeKey = "group:10001", ParentSessionId = chatSess.SessionId };

        bool blockedSelfMissing = false;
        bool blockedParent = false;
        bool blockedSibling = false;
        bool blockedList = false;
        bool blockedChatMember = false;
        bool blockedFork = false;

        try { AgentScopeGuard.EnsureCanAccessSession(chatChildAccess, chatSess); }
        catch (UnauthorizedAccessException) { blockedParent = true; }
        try { AgentScopeGuard.EnsureCanAccessSession(child1Access, siblingRecord); }
        catch (UnauthorizedAccessException) { blockedSibling = true; }
        try { AgentScopeGuard.EnsureCanAccessSession(chatChildAccess, chatSibling); }
        catch (UnauthorizedAccessException) { blockedSelfMissing = true; }
        try { AgentScopeGuard.EnsureCanListScope(child1Access, AgentScopeKind.Subagent, child1.RootScopeKey); }
        catch (UnauthorizedAccessException) { blockedList = true; }
        try { AgentScopeGuard.EnsureCanAccessSession(nonOwnerAccess, chatSibling); }
        catch (UnauthorizedAccessException) { blockedChatMember = true; }
        try { await coordinator.ForkAsync(child1Access, child1.ChildSessionId, 0, "Illegal"); }
        catch (InvalidOperationException ex) when (ex.Message == "subagent_fork_forbidden") { blockedFork = true; }

        // Own session access still succeeds
        AgentScopeGuard.EnsureCanAccessSession(child1Access, child1Record);

        check(blockedParent && blockedSibling && blockedSelfMissing && blockedList && blockedChatMember && blockedFork,
            "P1-4 Subagent cannot access same-scope ChatAgent/sibling/list or fork subagent session");
    }

    private sealed class MemorySubagentRepo : ISubagentRepository
    {
        private readonly Dictionary<string, SubagentLink> _byChild = new(StringComparer.Ordinal);
        public SubagentLink Create(SubagentLink link, DateTimeOffset now) { _byChild[link.ChildSessionId] = link; return link; }
        public SubagentLink? GetByChildId(string childSessionId) => _byChild.TryGetValue(childSessionId, out var l) ? l : null;
        public IReadOnlyList<SubagentLink> ListByParent(string parentSessionId, bool includeArchived = false)
            => _byChild.Values.Where(l => l.ParentSessionId == parentSessionId && (includeArchived || l.State != SubagentState.Archived)).ToArray();
        public int CountActiveGlobal() => _byChild.Values.Count(l => SubagentStateCodec.IsInFlight(l.State));
        public int CountActiveByParent(string parentSessionId) => _byChild.Values.Count(l => l.ParentSessionId == parentSessionId && SubagentStateCodec.IsInFlight(l.State));
        public bool UpdateState(string childSessionId, SubagentState nextState, string? terminalRunId, string? wakeupInputId, DateTimeOffset now)
        {
            if (!_byChild.TryGetValue(childSessionId, out var cur)) return false;
            _byChild[childSessionId] = cur with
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
        public bool UpdateLastReportSeq(string childSessionId, long lastReportSeq, DateTimeOffset now) => true;
        public int ReconcileRestartStates(DateTimeOffset now) => 0;
    }

    private sealed class MemorySessionRepo : IAgentSessionRepository
    {
        private readonly Dictionary<string, AgentSessionRecord> _sessions = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<AgentRolloutEntry>> _rollouts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<AgentInputQueueItem>> _inputs = new(StringComparer.Ordinal);

        public AgentSessionRecord? GetSession(AgentAccessContext access, string sessionId)
        {
            if (!_sessions.TryGetValue(sessionId, out var s)) return null;
            AgentScopeGuard.EnsureCanAccessSession(access, s);
            return s;
        }
        public AgentSessionRecord? GetSessionInternal(string sessionId) => _sessions.TryGetValue(sessionId, out var s) ? s : null;
        public IReadOnlyList<AgentSessionRecord> ListSessions(AgentAccessContext access, AgentScopeKind kind, string scopeKey, bool includeArchived = false, int limit = 50) => Array.Empty<AgentSessionRecord>();
        public AgentSessionRecord CreateSession(AgentAccessContext access, AgentSessionRecord initial, DateTimeOffset now)
        {
            AgentScopeGuard.EnsureCanListScope(access, initial.ScopeKind, initial.ScopeKey);
            _sessions[initial.SessionId] = initial;
            _rollouts[initial.SessionId] = new();
            _inputs[initial.SessionId] = new();
            return initial;
        }
        public bool TrySetActiveRun(string sessionId, string? expectedRunId, string? nextRunId, DateTimeOffset now)
        {
            if (!_sessions.TryGetValue(sessionId, out var s) || s.ActiveRunId != expectedRunId) return false;
            _sessions[sessionId] = s with { ActiveRunId = nextRunId };
            return true;
        }
        public bool UpdateStatus(AgentAccessContext access, string sessionId, AgentSessionStatus nextStatus, DateTimeOffset now) => true;
        public bool UpdateTitle(AgentAccessContext access, string sessionId, string title, bool autoNamed, DateTimeOffset now) => true;
        public bool SetCurrentChatSession(AgentAccessContext access, string scopeKey, string sessionId, DateTimeOffset now) => true;
        public AgentRolloutEntry AppendRollout(string sessionId, AgentRolloutEntry entry, DateTimeOffset now)
        {
            var list = _rollouts[sessionId];
            var next = entry with { Seq = list.Count + 1, CreatedUnix = now.ToUnixTimeSeconds() };
            list.Add(next);
            _sessions[sessionId] = _sessions[sessionId] with { CurrentHeadSeq = next.Seq };
            return next;
        }
        public AgentRolloutPage ReadRolloutPage(AgentAccessContext access, string sessionId, int compactionEpoch, long? beforeSeq, int limit)
            => new(Array.Empty<AgentRolloutEntry>(), null, 0);
        public IReadOnlyList<AgentSearchHit> SearchRollout(AgentAccessContext access, string query, IReadOnlyList<string>? sessionIds, int limit)
        {
            AgentScopeGuard.EnsureCanSearchRollout(access, AgentScopeKind.WorkspaceOwner);
            return _rollouts.Where(kv => _sessions[kv.Key].ScopeKind == AgentScopeKind.WorkspaceOwner)
                .SelectMany(kv => kv.Value)
                .Where(e => e.ContentText.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Select(e => new AgentSearchHit(e.SessionId, e.SourceSessionId, e.EntryId, e.Seq, e.Kind, e.ContentText, 0, e.ContentText.Length, e.CreatedUnix))
                .Take(limit).ToArray();
        }
        public (AgentInputQueueItem Item, bool Replayed) EnqueueInput(AgentInputQueueItem item, DateTimeOffset now)
        {
            var list = _inputs[item.SessionId];
            var saved = item with { SortOrder = list.Count + 1 };
            list.Add(saved);
            return (saved, false);
        }
        public IReadOnlyList<AgentInputQueueItem> ListPendingInputs(string sessionId) => Array.Empty<AgentInputQueueItem>();
        public bool TryPromoteToSteer(AgentAccessContext access, string sessionId, string inputId, DateTimeOffset now) => false;
        public bool TryUpdatePendingInput(AgentAccessContext access, string sessionId, string inputId, string nextPayloadJson, string nextDigest, DateTimeOffset now) => false;
        public bool TryReorderPendingInputs(AgentAccessContext access, string sessionId, IReadOnlyList<string> orderedInputIds, DateTimeOffset now) => false;
        public bool TryCancelPendingInput(AgentAccessContext access, string sessionId, string inputId, DateTimeOffset now) => false;
        public AgentInputQueueItem? TryClaimNextPendingInput(string sessionId, string runId, IReadOnlyList<AgentInputKind> allowedKinds, DateTimeOffset now) => null;
        public void RecordAttempt(AgentModelAttempt attempt, DateTimeOffset now) { }
        public IReadOnlyList<AgentModelAttempt> ListAttempts(AgentAccessContext access, string sessionId, int limit = 50) => Array.Empty<AgentModelAttempt>();
        public AgentRolloutEntry CommitCompaction(string sessionId, string compactionId, string summaryText, long throughSeq, DateTimeOffset now)
            => AppendRollout(sessionId, new AgentRolloutEntry { SessionId = sessionId, EntryId = compactionId, Kind = AgentRolloutKind.CompactionSummary, Role = AgentRolloutRole.System, ContentText = summaryText }, now);
        public AgentSessionRecord ForkDetached(AgentAccessContext access, string sourceSessionId, string newSessionId, string newTitle, long throughSeq, DateTimeOffset now) => _sessions[sourceSessionId];
        public (int DeletedAttempts, int DeletedRolloutRows, long WorkspaceTotalBytes) PruneRetention(DateTimeOffset now) => (0, 0, 0);
        public int ReconcileRestartStates(DateTimeOffset now) => 0;
    }
}
