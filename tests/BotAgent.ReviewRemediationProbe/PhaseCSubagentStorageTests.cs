extern alias StorageModule;

using BotAgent.Domain.Agent;
using Microsoft.Data.Sqlite;
using StorageDatabase = StorageModule::BotAgent.Adapters.Persistence.AppDatabase;
using StorageSessionRepo = StorageModule::BotAgent.Adapters.Persistence.AgentSessionRepository;
using StorageSubagentRepo = StorageModule::BotAgent.Adapters.Persistence.AgentSubagentStore;

namespace BotAgent.ReviewRemediationProbe;

internal static class PhaseCSubagentStorageTests
{
    public static Task RunAsync(Action<bool, string> check)
    {
        VerifyV18SchemaNoNestingTriggerAndRestartReconcile(check);
        VerifyAuthorizedSearchAndRolloutPagination(check);
        return Task.CompletedTask;
    }

    private static void VerifyV18SchemaNoNestingTriggerAndRestartReconcile(Action<bool, string> check)
    {
        var userVersion = StorageDatabase.Scalar<long>("PRAGMA user_version;");
        var tableCount = StorageDatabase.Scalar<long>(
            "SELECT COUNT(1) FROM sqlite_master WHERE type='table' AND name='agent_subagents';");
        var triggerCount = StorageDatabase.Scalar<long>(
            "SELECT COUNT(1) FROM sqlite_master WHERE type='trigger' AND name='trg_agent_subagents_no_nesting';");
        check(userVersion == 20 && tableCount == 1 && triggerCount == 1,
            "v20 upgrades SQLite schema cleanly with agent_subagents and trg_agent_subagents_no_nesting");

        var now = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        var sessions = new StorageSessionRepo();
        var subagents = new StorageSubagentRepo();
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);

        var root = sessions.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-c-root", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
        }, now);
        var child1 = sessions.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-c-child1", ScopeKind = AgentScopeKind.Subagent, ScopeKey = "workspace:owner", ParentSessionId = root.SessionId,
        }, now);
        var child2 = sessions.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-c-child2", ScopeKind = AgentScopeKind.Subagent, ScopeKey = "workspace:owner", ParentSessionId = root.SessionId,
        }, now);
        var grandchild = sessions.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-c-grand", ScopeKind = AgentScopeKind.Subagent, ScopeKey = "workspace:owner", ParentSessionId = child1.SessionId,
        }, now);

        subagents.Create(new SubagentLink(
            child1.SessionId, root.SessionId, AgentScopeKind.WorkspaceOwner, "workspace:owner",
            "Child Running", SubagentState.Running,
            new SubagentDelegation(["read"], "", false, null),
            new SubagentProgress(0, null, null, now.ToUnixTimeSeconds(), now.ToUnixTimeSeconds())), now);
        subagents.Create(new SubagentLink(
            child2.SessionId, root.SessionId, AgentScopeKind.WorkspaceOwner, "workspace:owner",
            "Child Waiting", SubagentState.WaitingApproval,
            new SubagentDelegation(["read", "write"], "", false, null),
            new SubagentProgress(0, null, null, now.ToUnixTimeSeconds(), now.ToUnixTimeSeconds())), now);

        // Database-level trigger must abort 2nd-level subagent insert
        bool nestingAborted = false;
        try
        {
            subagents.Create(new SubagentLink(
                grandchild.SessionId, child1.SessionId, AgentScopeKind.WorkspaceOwner, "workspace:owner",
                "Nested", SubagentState.Running,
                new SubagentDelegation(["read"], "", false, null),
                new SubagentProgress(0, null, null, now.ToUnixTimeSeconds(), now.ToUnixTimeSeconds())), now);
        }
        catch (SqliteException ex) when (ex.Message.Contains("subagent_nesting_forbidden", StringComparison.Ordinal))
        {
            nestingAborted = true;
        }
        check(nestingAborted && subagents.GetByChildId(grandchild.SessionId) is null,
            "v18 trg_agent_subagents_no_nesting blocks 2nd-level subagent insert in SQLite");

        // Atomic restart reconciliation across sessions, suspensions & subagents
        var reconciled = sessions.ReconcileRestartStates(now.AddMinutes(1));
        var c1After = subagents.GetByChildId(child1.SessionId);
        var c2After = subagents.GetByChildId(child2.SessionId);
        check(reconciled >= 2
            && c1After?.State == SubagentState.Failed
            && c2After?.State == SubagentState.Stopped,
            "v18 atomic restart reconciliation settles running->failed and waiting_approval->stopped");

        // P1-4: ForkDetached refuses subagent sessions (prevents orphan subagent rows with parent_session_id=NULL)
        var childAccess = new AgentAccessContext(AgentScopeKind.Subagent, "workspace:owner", IsOwner: false, CallerSessionId: child1.SessionId);
        bool forkBlocked = false;
        try { sessions.ForkDetached(childAccess, child1.SessionId, "orphan-fork", "ShouldFail", 0, now); }
        catch (InvalidOperationException ex) when (ex.Message == "subagent_fork_forbidden") { forkBlocked = true; }
        bool ownerForkBlocked = false;
        try { sessions.ForkDetached(owner, child1.SessionId, "orphan-fork-owner", "ShouldFail", 0, now); }
        catch (InvalidOperationException ex) when (ex.Message == "subagent_fork_forbidden") { ownerForkBlocked = true; }
        check(forkBlocked && ownerForkBlocked && sessions.GetSessionInternal("orphan-fork") is null && sessions.GetSessionInternal("orphan-fork-owner") is null,
            "P1-4 SQLite ForkDetached rejects subagent source and inserts zero orphan rows");
    }

    private static void VerifyAuthorizedSearchAndRolloutPagination(Action<bool, string> check)
    {
        var now = new DateTimeOffset(2026, 12, 5, 12, 5, 0, TimeSpan.Zero);
        var sessions = new StorageSessionRepo();
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        var chat = new AgentAccessContext(AgentScopeKind.ChatAgent, "group:10002", IsOwner: false);

        var ws = sessions.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-c-search-ws", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
        }, now);
        var grp = sessions.CreateSession(chat, new AgentSessionRecord
        {
            SessionId = "s-c-search-chat", ScopeKind = AgentScopeKind.ChatAgent, ScopeKey = "group:10002",
        }, now);

        for (var i = 1; i <= 5; i++)
        {
            sessions.AppendRollout(ws.SessionId, new AgentRolloutEntry
            {
                SessionId = ws.SessionId, EntryId = $"wse-{i}", Kind = AgentRolloutKind.UserInput,
                Role = AgentRolloutRole.User, ContentText = $"ws item {i} needle_token", SourceSessionId = ws.SessionId,
            }, now.AddSeconds(i));
        }
        sessions.AppendRollout(grp.SessionId, new AgentRolloutEntry
        {
            SessionId = grp.SessionId, EntryId = "chate-1", Kind = AgentRolloutKind.UserInput,
            Role = AgentRolloutRole.User, ContentText = "group private needle_token", SourceSessionId = grp.SessionId,
        }, now.AddSeconds(10));

        var p1 = sessions.ReadRolloutPage(owner, ws.SessionId, -1, null, 2);
        var p2 = sessions.ReadRolloutPage(owner, ws.SessionId, -1, p1.NextBeforeSeq, 2);
        var hits = sessions.SearchRollout(owner, "needle_token", null, 50);

        check(p1.Items.Count == 2 && p1.Items[0].Seq == 4 && p1.Items[1].Seq == 5 && p1.NextBeforeSeq == 4
            && p2.Items.Count == 2 && p2.Items[0].Seq == 2 && p2.Items[1].Seq == 3,
            "ReadRolloutPage cursor pagination returns deterministic contiguous slices");
        check(hits.Count == 5 && hits.All(h => h.SessionId == ws.SessionId),
            "SearchRollout restricts results to workspace_owner and never leaks chat_agent rows");
    }
}
