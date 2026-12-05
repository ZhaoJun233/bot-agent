using BotAgent.Domain.Agent;

namespace BotAgent.Engine.Agent;

/// <summary>Orchestrates strictly 1-layer asynchronous subagents under root sessions (Q7 / ADR-0014).</summary>
public interface ISubagentOrchestrator
{
    ValueTask<(bool Ok, SubagentLink? Link, string ReasonCode)> SpawnAsync(
        AgentAccessContext rootAccess,
        string parentSessionId,
        string title,
        string initialPrompt,
        IReadOnlyList<string>? requestedTools,
        string? modelProfileId,
        bool inheritContext,
        CancellationToken ct = default);

    ValueTask<bool> ControlAsync(
        AgentAccessContext rootAccess,
        string parentSessionId,
        string childSessionId,
        string action,
        string? text,
        CancellationToken ct = default);

    ValueTask<bool> AppendChildProgressAsync(string childSessionId, string runId, string summary, CancellationToken ct = default);

    ValueTask<bool> NotifyChildTerminalAsync(
        string childSessionId,
        string runId,
        SubagentState terminalState,
        string? errorSummary,
        CancellationToken ct = default);

    IReadOnlyList<SubagentLink> ListByParent(AgentAccessContext rootAccess, string parentSessionId, bool includeArchived = false);

    ValueTask HandleChildRunOutcomeAsync(
        string childSessionId,
        string runId,
        bool ok,
        bool suspended,
        string? errorCode,
        CancellationToken ct = default);
}
