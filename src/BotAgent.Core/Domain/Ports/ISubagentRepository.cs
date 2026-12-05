using BotAgent.Domain.Agent;

namespace BotAgent.Domain.Ports;

/// <summary>Persistent SQLite v18 port for single-layer asynchronous subagent links.</summary>
public interface ISubagentRepository
{
    SubagentLink Create(SubagentLink link, DateTimeOffset now);
    SubagentLink? GetByChildId(string childSessionId);
    IReadOnlyList<SubagentLink> ListByParent(string parentSessionId, bool includeArchived = false);
    int CountActiveGlobal();
    int CountActiveByParent(string parentSessionId);
    bool UpdateState(string childSessionId, SubagentState nextState, string? terminalRunId, string? wakeupInputId, DateTimeOffset now);
    bool UpdateLastReportSeq(string childSessionId, long lastReportSeq, DateTimeOffset now);
    int ReconcileRestartStates(DateTimeOffset now);
}
