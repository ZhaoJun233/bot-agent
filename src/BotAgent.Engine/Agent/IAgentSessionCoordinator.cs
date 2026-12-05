using BotAgent.Domain.Agent;

namespace BotAgent.Engine.Agent;

public sealed record CoordinatorAcceptResult(
    bool Accepted,
    bool Replayed,
    string ReasonCode,
    string? InputId,
    string? RunId);

public sealed record AgentRunContext(
    AgentSessionRecord Session,
    string RunId,
    string? TriggerInputId,
    AgentInputKind TriggerKind,
    string PayloadText);

public sealed record AgentRunResult(
    bool Ok,
    bool Cancelled,
    string Summary,
    bool Suspended = false,
    string? ErrorCode = null);

/// <summary>Execution bridge invoked by AgentSessionCoordinator when a run becomes active.</summary>
public interface IAgentRunDispatcher
{
    ValueTask<AgentRunResult> DispatchRunAsync(
        AgentRunContext context,
        Func<IReadOnlyList<AgentInputQueueItem>> drainSteerInputs,
        CancellationToken ct);
}

/// <summary>Single-active-run session coordinator, 5-primitive driver input queue, compaction, and detached fork.</summary>
public interface IAgentSessionCoordinator
{
    ValueTask<CoordinatorAcceptResult> PromptAsync(AgentAccessContext access, string sessionId, string text, string sourceKind, string? idempotencyKey, CancellationToken ct = default);
    ValueTask<CoordinatorAcceptResult> SteerAsync(AgentAccessContext access, string sessionId, string text, string sourceKind, string? idempotencyKey, CancellationToken ct = default);
    ValueTask<CoordinatorAcceptResult> FollowUpAsync(AgentAccessContext access, string sessionId, string text, string sourceKind, string? idempotencyKey, CancellationToken ct = default);
    ValueTask<CoordinatorAcceptResult> ContinueAsync(AgentAccessContext access, string sessionId, CancellationToken ct = default);
    ValueTask<CoordinatorAcceptResult> InjectContextAsync(string sessionId, string contextKind, string text, string metadataJson, string idempotencyKey, CancellationToken ct = default);

    ValueTask<bool> StopRunAsync(AgentAccessContext access, string sessionId, string reasonCode, CancellationToken ct = default);
    ValueTask<AgentRolloutEntry> CompactAsync(AgentAccessContext access, string sessionId, CancellationToken ct = default);
    ValueTask<AgentSessionRecord> ForkAsync(AgentAccessContext access, string sourceSessionId, long throughSeq, string? newTitle, CancellationToken ct = default);
    ValueTask<bool> ResumeToolSuspensionAsync(string suspensionId, bool approved, string reasonCode, CancellationToken ct = default);
}
