using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;

namespace BotAgent.Engine.Agent;

/// <summary>
/// Unified Engine-level Agent tool contract with argument pre-check, risk flagging, and Exclusive scheduling (Phase B).
/// </summary>
public interface IAgentTool
{
    AgentToolSchema Schema { get; }
    bool IsHighRisk { get; }
    bool TryPrepare(AgentToolCall call, ExecutionBinding binding, out string normalizedArgsJson, out string? errorCode);
    ValueTask<(bool Ok, string Output, bool Truncated, string? ErrorCode)> ExecuteAsync(
        AgentToolCall call,
        ExecutionBinding binding,
        CancellationToken ct);
}
