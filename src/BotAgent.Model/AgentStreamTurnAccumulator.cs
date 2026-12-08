using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;
using BotAgent.Model.Protocols;

namespace BotAgent.Model;

/// <summary>
/// Incremental accumulator merging multi-protocol SSE chunks into live callbacks and a final <see cref="AgentModelResponse" />.
/// </summary>
internal sealed class AgentStreamTurnAccumulator
{
    private readonly bool _bufferVisibleContent;
    private readonly StringBuilder _reasoning = new();
    private readonly StringBuilder _content = new();
    private readonly ThinkTagStreamSplitter _splitter = new();
    private readonly Dictionary<int, ToolBuffer> _tools = new();
    private bool _hasNativeReasoning;
    private int _promptTokens;
    private int _completionTokens;
    private int? _cachedPromptTokens;
    private int? _cacheWriteTokens;

    private sealed class ToolBuffer
    {
        public string? CallId;
        public string? Name;
        public readonly StringBuilder Arguments = new();
    }

    internal AgentStreamTurnAccumulator(bool bufferVisibleContent)
        => _bufferVisibleContent = bufferVisibleContent;

    internal bool EmittedExternalChunk { get; private set; }

    internal async ValueTask ApplyChunkAsync(
        JsonObject chunk,
        Func<AgentModelStreamChunk, ValueTask> onChunk,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        MergeUsage(chunk["usage"] as JsonObject);

        if (chunk["choices"]?[0]?["delta"] is not JsonObject delta) return;

        if (delta["reasoning"] is JsonValue rVal && rVal.TryGetValue<string>(out var reasoningDelta) && !string.IsNullOrEmpty(reasoningDelta))
        {
            _hasNativeReasoning = true;
            _reasoning.Append(reasoningDelta);
            EmittedExternalChunk = true;
            await onChunk(new AgentModelStreamChunk(AgentModelStreamChunkKind.ReasoningDelta, Text: reasoningDelta)).ConfigureAwait(false);
        }

        var contentDelta = ExtractDeltaContent(delta["content"]);
        if (!string.IsNullOrEmpty(contentDelta))
        {
            await ApplyContentDeltaAsync(contentDelta, onChunk).ConfigureAwait(false);
        }

        if (delta["tool_calls"] is JsonArray toolCalls)
        {
            await ApplyToolDeltasAsync(toolCalls, onChunk).ConfigureAwait(false);
        }
    }

    internal async Task<AgentModelResponse> CompleteAsync(
        ToolProtocolMode effectiveProtocol,
        string fallbackReason,
        Func<AgentModelStreamChunk, ValueTask> onChunk)
    {
        await FlushSplitterAsync(onChunk).ConfigureAwait(false);

        var calls = BuildToolCalls();
        string? contentText = _content.Length == 0 ? null : _content.ToString();

        if (calls.Count == 0 && effectiveProtocol == ToolProtocolMode.JsonFallback && !string.IsNullOrWhiteSpace(contentText))
        {
            if (AgentModelClient.TryParseJsonFallbackStep(contentText, out var parsedTool, out var finalText))
            {
                if (parsedTool is not null)
                {
                    calls.Add(parsedTool);
                    contentText = null;
                    await onChunk(new AgentModelStreamChunk(
                        AgentModelStreamChunkKind.ToolCallDelta,
                        ToolIndex: 0,
                        ToolCallId: parsedTool.CallId,
                        ToolName: parsedTool.ToolName,
                        ArgumentsDelta: parsedTool.ArgumentsJson)).ConfigureAwait(false);
                }
                else if (finalText is not null)
                {
                    contentText = finalText;
                    if (!string.IsNullOrEmpty(contentText))
                        await onChunk(new AgentModelStreamChunk(AgentModelStreamChunkKind.AssistantDelta, Text: contentText)).ConfigureAwait(false);
                }
            }
            else if (_bufferVisibleContent)
            {
                await onChunk(new AgentModelStreamChunk(AgentModelStreamChunkKind.AssistantDelta, Text: contentText)).ConfigureAwait(false);
            }
        }
        else if (_bufferVisibleContent && !string.IsNullOrEmpty(contentText))
        {
            await onChunk(new AgentModelStreamChunk(AgentModelStreamChunkKind.AssistantDelta, Text: contentText)).ConfigureAwait(false);
        }

        return new AgentModelResponse(
            Ok: true,
            EffectiveProtocol: effectiveProtocol,
            FallbackReason: fallbackReason,
            AssistantText: contentText,
            ToolCalls: calls,
            PromptTokens: _promptTokens,
            CompletionTokens: _completionTokens,
            CachedPromptTokens: _cachedPromptTokens,
            CacheWriteTokens: _cacheWriteTokens,
            ErrorCode: null,
            SafeErrorSummary: null,
            ReasoningText: _reasoning.Length == 0 ? null : _reasoning.ToString());
    }

    private async ValueTask FlushSplitterAsync(Func<AgentModelStreamChunk, ValueTask> onChunk)
    {
        var flushed = new List<(bool IsReasoning, string Text)>();
        _splitter.Flush((isReasoning, text) => flushed.Add((isReasoning, text)));
        foreach (var (isReasoning, text) in flushed)
        {
            await EmitSplitSegmentAsync(isReasoning, text, onChunk).ConfigureAwait(false);
        }
    }

    private async ValueTask ApplyContentDeltaAsync(string contentDelta, Func<AgentModelStreamChunk, ValueTask> onChunk)
    {
        if (_hasNativeReasoning)
        {
            // Flush any leading content buffered before native reasoning arrived so ordering stays intact.
            await FlushSplitterAsync(onChunk).ConfigureAwait(false);
            await EmitSplitSegmentAsync(isReasoning: false, contentDelta, onChunk).ConfigureAwait(false);
            return;
        }

        var segments = new List<(bool IsReasoning, string Text)>();
        _splitter.Push(contentDelta, (isReasoning, text) => segments.Add((isReasoning, text)));
        foreach (var (isReasoning, text) in segments)
        {
            await EmitSplitSegmentAsync(isReasoning, text, onChunk).ConfigureAwait(false);
        }
    }

    private async ValueTask EmitSplitSegmentAsync(
        bool isReasoning, string text, Func<AgentModelStreamChunk, ValueTask> onChunk)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (isReasoning)
        {
            _reasoning.Append(text);
            EmittedExternalChunk = true;
            await onChunk(new AgentModelStreamChunk(AgentModelStreamChunkKind.ReasoningDelta, Text: text)).ConfigureAwait(false);
            return;
        }

        _content.Append(text);
        if (!_bufferVisibleContent)
        {
            EmittedExternalChunk = true;
            await onChunk(new AgentModelStreamChunk(AgentModelStreamChunkKind.AssistantDelta, Text: text)).ConfigureAwait(false);
        }
    }

    private async ValueTask ApplyToolDeltasAsync(JsonArray toolCalls, Func<AgentModelStreamChunk, ValueTask> onChunk)
    {
        foreach (var node in toolCalls)
        {
            if (node is not JsonObject callObj) continue;
            var index = callObj["index"] is JsonValue idxVal && idxVal.TryGetValue<int>(out var idx) ? idx : 0;
            if (!_tools.TryGetValue(index, out var buf))
            {
                buf = new ToolBuffer();
                _tools[index] = buf;
            }

            var id = callObj["id"] is JsonValue idVal && idVal.TryGetValue<string>(out var sId) && !string.IsNullOrEmpty(sId) ? sId : null;
            if (id is not null) buf.CallId = id;

            var fn = callObj["function"] as JsonObject;
            var name = fn?["name"] is JsonValue nVal && nVal.TryGetValue<string>(out var sName) && !string.IsNullOrEmpty(sName) ? sName : null;
            if (name is not null) buf.Name = name;

            string? argsDelta = null;
            if (fn?["arguments"] is JsonValue aVal)
            {
                argsDelta = aVal.TryGetValue<string>(out var sArgs) ? sArgs : fn["arguments"]!.ToJsonString();
            }
            else if (fn?["arguments"] is { } rawArgs)
            {
                argsDelta = rawArgs.ToJsonString();
            }

            if (!string.IsNullOrEmpty(argsDelta)) buf.Arguments.Append(argsDelta);

            EmittedExternalChunk = true;
            await onChunk(new AgentModelStreamChunk(
                AgentModelStreamChunkKind.ToolCallDelta,
                ToolIndex: index,
                ToolCallId: buf.CallId,
                ToolName: buf.Name,
                ArgumentsDelta: argsDelta)).ConfigureAwait(false);
        }
    }

    private void MergeUsage(JsonObject? usage)
    {
        if (usage is null) return;
        if (usage["prompt_tokens"] is JsonValue pv && pv.TryGetValue<int>(out var p) && p > 0) _promptTokens = p;
        if (usage["completion_tokens"] is JsonValue cv && cv.TryGetValue<int>(out var c) && c > 0) _completionTokens = c;
        if (usage["prompt_tokens_details"]?["cached_tokens"] is JsonValue ctv && ctv.TryGetValue<int>(out var ct))
            _cachedPromptTokens = Math.Max(0, ct);
        if (usage["cache_write_tokens"] is JsonValue cwv && cwv.TryGetValue<int>(out var cw))
            _cacheWriteTokens = Math.Max(0, cw);
    }

    private List<AgentToolCall> BuildToolCalls()
    {
        var list = new List<AgentToolCall>(_tools.Count);
        foreach (var pair in _tools.OrderBy(p => p.Key))
        {
            if (string.IsNullOrWhiteSpace(pair.Value.Name)) continue;
            var callId = string.IsNullOrWhiteSpace(pair.Value.CallId) ? $"call_{pair.Key + 1}" : pair.Value.CallId!;
            var args = pair.Value.Arguments.Length == 0 ? "{}" : pair.Value.Arguments.ToString();
            list.Add(new AgentToolCall(callId, pair.Value.Name!, args));
        }
        return list;
    }

    private static string? ExtractDeltaContent(JsonNode? contentNode)
    {
        if (contentNode is null) return null;
        if (contentNode is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        using var doc = JsonDocument.Parse(contentNode.ToJsonString());
        return ModelChoiceContentExtractor.ExtractContentElement(doc.RootElement);
    }
}
