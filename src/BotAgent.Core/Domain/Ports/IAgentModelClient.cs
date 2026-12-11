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
    string? SafeErrorSummary,
    string? ReasoningText = null);

public enum AgentModelStreamChunkKind
{
    ReasoningDelta = 0,
    AssistantDelta = 1,
    ToolCallDelta = 2,
}

public sealed record AgentModelStreamChunk(
    AgentModelStreamChunkKind Kind,
    string? Text = null,
    int? ToolIndex = null,
    string? ToolCallId = null,
    string? ToolName = null,
    string? ArgumentsDelta = null);

/// <summary>
/// Port for multi-step Agent turns supporting native Function Calling and observable JSON fallback (Q4).
/// Coexists with group-reply <see cref="IModelClient" />.
/// </summary>
public interface IAgentModelClient
{
    Task<AgentModelResponse> CompleteAgentTurnAsync(AgentModelRequest request, CancellationToken ct = default);

    async Task<AgentModelResponse> StreamAgentTurnAsync(
        AgentModelRequest request,
        Func<AgentModelStreamChunk, ValueTask> onChunk,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(onChunk);
        var response = await CompleteAgentTurnAsync(request, ct).ConfigureAwait(false);
        if (!response.Ok) return response;

        if (!string.IsNullOrEmpty(response.ReasoningText))
            await onChunk(new AgentModelStreamChunk(AgentModelStreamChunkKind.ReasoningDelta, Text: response.ReasoningText)).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(response.AssistantText))
            await onChunk(new AgentModelStreamChunk(AgentModelStreamChunkKind.AssistantDelta, Text: response.AssistantText)).ConfigureAwait(false);
        for (var i = 0; i < response.ToolCalls.Count; i++)
        {
            var call = response.ToolCalls[i];
            await onChunk(new AgentModelStreamChunk(
                AgentModelStreamChunkKind.ToolCallDelta,
                ToolIndex: i,
                ToolCallId: call.CallId,
                ToolName: call.ToolName,
                ArgumentsDelta: call.ArgumentsJson)).ConfigureAwait(false);
        }
        return response;
    }
}
