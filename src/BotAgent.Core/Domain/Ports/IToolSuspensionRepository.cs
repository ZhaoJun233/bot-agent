using BotAgent.Domain.Agent;

namespace BotAgent.Domain.Ports;

/// <summary>SQLite v17 store for tool-level approval suspensions (Q5).</summary>
public interface IToolSuspensionRepository
{
    ToolSuspensionState CreateWaiting(ToolSuspensionState suspension, DateTimeOffset now);
    ToolSuspensionState? GetBySuspensionId(string suspensionId);
    ToolSuspensionState? GetByApprovalRequestId(string approvalRequestId);
    IReadOnlyList<ToolSuspensionState> ListWaiting(int limit = 100);
    IReadOnlyList<ToolSuspensionState> ListBySession(string sessionId, int limit = 50);
    bool TryTransitionState(string suspensionId, ToolSuspensionStatus expected, ToolSuspensionStatus next, DateTimeOffset now);
    int ExpireOverdue(DateTimeOffset now);
    int ReconcileRestartStates(DateTimeOffset now);
}

/// <summary>SQLite v17 store for deterministic environment fingerprint snapshots.</summary>
public interface IEnvSnapshotRepository
{
    EnvironmentSnapshot? GetLatest(string sessionId, int compactionEpoch);
    EnvironmentSnapshot Record(EnvironmentSnapshot snapshot, DateTimeOffset now);
    IReadOnlyList<EnvironmentSnapshot> ListBySession(string sessionId, int limit = 20);
}
