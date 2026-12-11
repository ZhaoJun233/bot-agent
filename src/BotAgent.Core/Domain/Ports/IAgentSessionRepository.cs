using BotAgent.Domain.Agent;

namespace BotAgent.Domain.Ports;

public sealed record AgentRolloutPage(
    IReadOnlyList<AgentRolloutEntry> Items,
    long? NextBeforeSeq,
    long HeadSeq);

public sealed record AgentSearchHit(
    string SessionId,
    string SourceSessionId,
    string EntryId,
    long Seq,
    AgentRolloutKind Kind,
    string Snippet,
    int StartOffset,
    int TotalChars,
    long CreatedUnix);

/// <summary>Persistent SQLite v16 storage port for Agent sessions, rollout history, input queue, and model attempts.</summary>
public interface IAgentSessionRepository
{
    AgentSessionRecord? GetSession(AgentAccessContext access, string sessionId);
    AgentSessionRecord? GetSessionInternal(string sessionId);
    IReadOnlyList<AgentSessionRecord> ListSessions(AgentAccessContext access, AgentScopeKind kind, string scopeKey, bool includeArchived = false, int limit = 50);
    AgentSessionRecord CreateSession(AgentAccessContext access, AgentSessionRecord initial, DateTimeOffset now);
    bool TrySetActiveRun(string sessionId, string? expectedRunId, string? nextRunId, DateTimeOffset now);
    bool UpdateStatus(AgentAccessContext access, string sessionId, AgentSessionStatus nextStatus, DateTimeOffset now);
    bool UpdateTitle(AgentAccessContext access, string sessionId, string title, bool autoNamed, DateTimeOffset now);
    bool UpdateTarget(AgentAccessContext access, string sessionId, string targetId, string cwd, DateTimeOffset now) => false;
    bool UpdateApprovalGranularity(AgentAccessContext access, string sessionId, ApprovalGranularity nextGranularity, DateTimeOffset now) => false;
    ApprovalGranularity GetWorkspaceDefaultApprovalGranularity() => ApprovalGranularity.ToolLevel;
    ApprovalGranularity SetWorkspaceDefaultApprovalGranularity(ApprovalGranularity nextDefault, DateTimeOffset now) => ApprovalGranularity.ToolLevel;
    bool SetCurrentChatSession(AgentAccessContext access, string scopeKey, string sessionId, DateTimeOffset now);

    AgentRolloutEntry AppendRollout(string sessionId, AgentRolloutEntry entry, DateTimeOffset now);
    AgentRolloutPage ReadRolloutPage(AgentAccessContext access, string sessionId, int compactionEpoch, long? beforeSeq, int limit);
    IReadOnlyList<AgentSearchHit> SearchRollout(AgentAccessContext access, string query, IReadOnlyList<string>? sessionIds, int limit);

    (AgentInputQueueItem Item, bool Replayed) EnqueueInput(AgentInputQueueItem item, DateTimeOffset now);
    IReadOnlyList<AgentInputQueueItem> ListPendingInputs(string sessionId);
    bool TryPromoteToSteer(AgentAccessContext access, string sessionId, string inputId, DateTimeOffset now);
    bool TryUpdatePendingInput(AgentAccessContext access, string sessionId, string inputId, string nextPayloadJson, string nextDigest, DateTimeOffset now);
    bool TryReorderPendingInputs(AgentAccessContext access, string sessionId, IReadOnlyList<string> orderedInputIds, DateTimeOffset now);
    bool TryCancelPendingInput(AgentAccessContext access, string sessionId, string inputId, DateTimeOffset now);
    AgentInputQueueItem? TryClaimNextPendingInput(string sessionId, string runId, IReadOnlyList<AgentInputKind> allowedKinds, DateTimeOffset now);

    void RecordAttempt(AgentModelAttempt attempt, DateTimeOffset now);
    IReadOnlyList<AgentModelAttempt> ListAttempts(AgentAccessContext access, string sessionId, int limit = 50);

    AgentRolloutEntry CommitCompaction(string sessionId, string compactionId, string summaryText, long throughSeq, DateTimeOffset now);
    AgentSessionRecord ForkDetached(AgentAccessContext access, string sourceSessionId, string newSessionId, string newTitle, long throughSeq, DateTimeOffset now);

    (int DeletedAttempts, int DeletedRolloutRows, long WorkspaceTotalBytes) PruneRetention(DateTimeOffset now);
    int ReconcileRestartStates(DateTimeOffset now);
}
