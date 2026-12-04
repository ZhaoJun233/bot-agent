using BotAgent.Domain.Agent;

namespace BotAgent.Domain.Ports;

public sealed record AgentToolSchema(
    string Name,
    string Description,
    string ParametersJsonSchema,
    bool Exclusive);

public sealed record AgentToolCall(
    string CallId,
    string ToolName,
    string ArgumentsJson);

public sealed record AgentModelRequest(
    string ModelProfileId,
    string SystemPrompt,
    IReadOnlyList<AgentRolloutEntry> Messages,
    IReadOnlyList<AgentToolSchema> Tools,
    ToolProtocolMode PreferredProtocol,
    int MaxTokens,
    double Temperature,
    string? ReasoningEffort,
    string? PromptCacheScope);

public sealed record AgentModelResponse(
    bool Ok,
    ToolProtocolMode EffectiveProtocol,
    string FallbackReason,
    string? AssistantText,
    IReadOnlyList<AgentToolCall> ToolCalls,
    int PromptTokens,
    int CompletionTokens,
    int? CachedPromptTokens,
    int? CacheWriteTokens,
    string? ErrorCode,
    string? SafeErrorSummary);

/// <summary>
/// Port for multi-step Agent turns supporting native Function Calling and observable JSON fallback (Q4).
/// Coexists with group-reply <see cref="IModelClient" />.
/// </summary>
public interface IAgentModelClient
{
    Task<AgentModelResponse> CompleteAgentTurnAsync(AgentModelRequest request, CancellationToken ct = default);
}
