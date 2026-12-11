using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Model;
using BotAgent.Domain.Ports;
using BotAgent.Model.Net;
using BotAgent.Model.Protocols;

namespace BotAgent.Model;

/// <summary>
/// Multi-step Agent turn client supporting OpenAI/multi-protocol native Function Calling
/// with observable single-line JSON fallback and safe error summaries (Q4 / ADR-0013).
/// </summary>
public sealed class AgentModelClient : IAgentModelClient
{
    private readonly IModelHttpFetcher _http;
    private readonly Func<ModelProviderRoute?> _defaultRoute;
    private readonly Func<string, ModelProviderRoute?>? _profileRoute;
    private readonly TimeSpan _timeout;

    public AgentModelClient(
        IModelHttpFetcher http,
        Func<ModelProviderRoute?> defaultRoute,
        Func<string, ModelProviderRoute?>? profileRoute = null,
        TimeSpan? timeout = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _defaultRoute = defaultRoute ?? throw new ArgumentNullException(nameof(defaultRoute));
        _profileRoute = profileRoute;
        _timeout = timeout ?? TimeSpan.FromSeconds(Math.Clamp((int)_http.Timeout.TotalSeconds, 5, 300));
    }

    public Task<AgentModelResponse> CompleteAgentTurnAsync(AgentModelRequest request, CancellationToken ct = default)
        => CompleteAgentTurnInternalAsync(request, fallbackReasonPrefix: string.Empty, ct);

    public async Task<AgentModelResponse> StreamAgentTurnAsync(
        AgentModelRequest request,
        Func<AgentModelStreamChunk, ValueTask> onChunk,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(onChunk);

        var (route, earlyError) = ResolveValidatedRoute(request);
        if (earlyError is not null || route is null) return earlyError!;

        var useNative = request.PreferredProtocol == ToolProtocolMode.NativeTools && request.Tools.Count > 0;
        var mode = useNative ? ToolProtocolMode.NativeTools : ToolProtocolMode.JsonFallback;
        var reason = string.Empty;

        var attempt = await TryStreamOnceAsync(route, request, useNative, mode, reason, onChunk, ct).ConfigureAwait(false);
        if (attempt.Completed is not null) return attempt.Completed;

        if (useNative && ShouldFallbackToJson(attempt.StatusCode, attempt.FaultCode))
        {
            reason = attempt.StatusCode is int code
                ? $"upstream_tools_unsupported_http_{code}"
                : $"upstream_tools_unsupported_{attempt.FaultCode}";
            var fbAttempt = await TryStreamOnceAsync(route, request, nativeTools: false, ToolProtocolMode.JsonFallback, reason, onChunk, ct).ConfigureAwait(false);
            if (fbAttempt.Completed is not null) return fbAttempt.Completed;
            attempt = fbAttempt;
            mode = ToolProtocolMode.JsonFallback;
        }

        if (!attempt.EmittedChunk && ShouldFallbackToBuffered(attempt.StatusCode, attempt.FaultCode))
        {
            var streamReason = attempt.StatusCode is int st
                ? $"upstream_stream_unsupported_http_{st}"
                : $"upstream_stream_fallback_{attempt.FaultCode}";
            var combinedReason = string.IsNullOrEmpty(reason) ? streamReason : $"{reason};{streamReason}";
            var buffered = await CompleteAgentTurnInternalAsync(request, combinedReason, ct).ConfigureAwait(false);
            if (buffered.Ok) await EmitBufferedChunksAsync(buffered, onChunk).ConfigureAwait(false);
            return buffered;
        }

        var err = attempt.FaultCode ?? (attempt.StatusCode is int s ? ModelFault.StatusError((HttpStatusCode)s) : "model_http_error");
        return Failure(mode, reason, err, err);
    }

    private async Task<AgentModelResponse> CompleteAgentTurnInternalAsync(
        AgentModelRequest request, string fallbackReasonPrefix, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (route, earlyError) = ResolveValidatedRoute(request);
        if (earlyError is not null || route is null) return earlyError!;

        var useNative = request.PreferredProtocol == ToolProtocolMode.NativeTools && request.Tools.Count > 0;
        if (useNative)
        {
            var nativePayload = BuildPayload(route, request, nativeTools: true);
            var (status, body, faultCode) = await SendOnceAsync(route, nativePayload, ct).ConfigureAwait(false);
            if (body is not null)
            {
                return ParseNormalizedEnvelope(route.Protocol, body, ToolProtocolMode.NativeTools, fallbackReasonPrefix);
            }

            if (ShouldFallbackToJson(status, faultCode))
            {
                var toolReason = status is int code
                    ? $"upstream_tools_unsupported_http_{code}"
                    : $"upstream_tools_unsupported_{faultCode}";
                var reason = string.IsNullOrEmpty(fallbackReasonPrefix) ? toolReason : $"{fallbackReasonPrefix};{toolReason}";
                var fallbackPayload = BuildPayload(route, request, nativeTools: false);
                var (fbStatus, fbBody, fbFault) = await SendOnceAsync(route, fallbackPayload, ct).ConfigureAwait(false);
                if (fbBody is null)
                {
                    var errCode = fbFault ?? (fbStatus is int s ? ModelFault.StatusError((HttpStatusCode)s) : "model_http_error");
                    return Failure(ToolProtocolMode.JsonFallback, reason, errCode, errCode);
                }
                return ParseNormalizedEnvelope(route.Protocol, fbBody, ToolProtocolMode.JsonFallback, reason);
            }

            var err = faultCode ?? (status is int st ? ModelFault.StatusError((HttpStatusCode)st) : "model_http_error");
            return Failure(ToolProtocolMode.NativeTools, fallbackReasonPrefix, err, err);
        }

        var jsonPayload = BuildPayload(route, request, nativeTools: false);
        var (jStatus, jBody, jFault) = await SendOnceAsync(route, jsonPayload, ct).ConfigureAwait(false);
        if (jBody is null)
        {
            var err = jFault ?? (jStatus is int st ? ModelFault.StatusError((HttpStatusCode)st) : "model_http_error");
            return Failure(ToolProtocolMode.JsonFallback, fallbackReasonPrefix, err, err);
        }

        return ParseNormalizedEnvelope(route.Protocol, jBody, ToolProtocolMode.JsonFallback, fallbackReasonPrefix);
    }

    private (ModelProviderRoute? Route, AgentModelResponse? Error) ResolveValidatedRoute(AgentModelRequest request)
    {
        var route = (!string.IsNullOrWhiteSpace(request.ModelProfileId)
                        ? _profileRoute?.Invoke(request.ModelProfileId)
                        : null)
                    ?? _defaultRoute();
        if (route is null)
            return (null, Failure(request.PreferredProtocol, "", "provider_route_unavailable", "provider_route_unavailable"));

        if (route.Protocol != ModelProtocol.Ollama && string.IsNullOrWhiteSpace(route.ApiKey))
            return (null, Failure(request.PreferredProtocol, "", "model_credential_missing", "model_credential_missing"));

        return (route, null);
    }

    private sealed record StreamAttemptResult(AgentModelResponse? Completed, int? StatusCode, string? FaultCode, bool EmittedChunk);

    private async Task<StreamAttemptResult> TryStreamOnceAsync(
        ModelProviderRoute route,
        AgentModelRequest request,
        bool nativeTools,
        ToolProtocolMode effectiveProtocol,
        string fallbackReason,
        Func<AgentModelStreamChunk, ValueTask> onChunk,
        CancellationToken ct)
    {
        var acc = new AgentStreamTurnAccumulator(bufferVisibleContent: !nativeTools);
        try
        {
            var payload = BuildPayload(route, request, nativeTools);
            using var budget = ProviderRequestBudget.Create(route, _timeout, ct);
            using var httpReq = ModelProtocolAdapter.CreateRequest(route, payload, stream: true);
            using var response = await _http.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var errBody = await HttpContentBounds.ReadBoundedStringAsync(
                    response.Content, HttpContentBounds.DefaultModelTextLimitBytes, budget.Token).ConfigureAwait(false);
                var fault = DetectUnsupportedToolsError(errBody) ?? DetectUnsupportedStreamingError(errBody);
                return new StreamAttemptResult(null, (int)response.StatusCode, fault, EmittedChunk: false);
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (route.Protocol != ModelProtocol.Ollama
                && string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                var jsonBody = await HttpContentBounds.ReadBoundedStringAsync(
                    response.Content, HttpContentBounds.DefaultModelTextLimitBytes, budget.Token).ConfigureAwait(false);
                var jsonReason = string.IsNullOrEmpty(fallbackReason) ? "upstream_non_streaming_json" : $"{fallbackReason};upstream_non_streaming_json";
                var parsed = ParseNormalizedEnvelope(route.Protocol, jsonBody, effectiveProtocol, jsonReason);
                if (parsed.Ok) await EmitBufferedChunksAsync(parsed, onChunk).ConfigureAwait(false);
                return new StreamAttemptResult(parsed, (int)response.StatusCode, parsed.ErrorCode, EmittedChunk: parsed.Ok);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
            await foreach (var chunk in ModelProtocolStreaming.ReadAsync(stream, route.Protocol, budget.Token).ConfigureAwait(false))
            {
                await acc.ApplyChunkAsync(chunk, onChunk, budget.Token).ConfigureAwait(false);
            }

            var completed = await acc.CompleteAsync(effectiveProtocol, fallbackReason, onChunk).ConfigureAwait(false);
            return new StreamAttemptResult(completed, (int)response.StatusCode, null, acc.EmittedExternalChunk);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new StreamAttemptResult(null, null, ModelFault.SafeCode(ex), acc.EmittedExternalChunk);
        }
    }

    private static async Task EmitBufferedChunksAsync(AgentModelResponse response, Func<AgentModelStreamChunk, ValueTask> onChunk)
    {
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
    }

    private async Task<(int? StatusCode, string? Body, string? FaultCode)> SendOnceAsync(
        ModelProviderRoute route, JsonObject payload, CancellationToken ct)
    {
        try
        {
            using var budget = ProviderRequestBudget.Create(route, _timeout, ct);
            using var httpReq = ModelProtocolAdapter.CreateRequest(route, payload);
            using var response = await _http.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
            var body = await HttpContentBounds.ReadBoundedStringAsync(
                response.Content, HttpContentBounds.DefaultModelTextLimitBytes, budget.Token).ConfigureAwait(false);
            budget.Token.ThrowIfCancellationRequested();
            if (response.IsSuccessStatusCode)
            {
                return ((int)response.StatusCode, body, null);
            }

            return ((int)response.StatusCode, null, DetectUnsupportedToolsError(body));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (null, null, ModelFault.SafeCode(ex));
        }
    }

    private static JsonObject BuildPayload(ModelProviderRoute route, AgentModelRequest request, bool nativeTools)
    {
        var system = nativeTools
            ? request.SystemPrompt
            : AppendJsonToolInstructions(request.SystemPrompt, request.Tools);

        var messages = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = system } };
        AppendRolloutMessages(messages, request.Messages, nativeTools);

        var payload = new JsonObject
        {
            ["model"] = string.IsNullOrWhiteSpace(route.ModelName) ? "gpt-4o-mini" : route.ModelName,
            ["messages"] = messages,
            ["max_tokens"] = Math.Clamp(request.MaxTokens, 64, 32000),
            ["temperature"] = request.Temperature,
        };

        var effort = (request.ReasoningEffort ?? string.Empty).Trim().ToLowerInvariant();
        if (effort is not ("" or "auto" or "default"))
        {
            payload["reasoning_effort"] = effort;
        }

        if (!string.IsNullOrWhiteSpace(request.PromptCacheScope))
        {
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.PromptCacheScope))).ToLowerInvariant();
            payload["prompt_cache_key"] = digest[..24];
        }

        if (nativeTools && request.Tools.Count > 0)
        {
            var toolsArr = new JsonArray();
            foreach (var tool in request.Tools)
            {
                var parameters = ParseObjectOrDefault(tool.ParametersJsonSchema);
                toolsArr.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = parameters,
                    }
                });
            }
            payload["tools"] = toolsArr;
            payload["tool_choice"] = "auto";
        }

        return payload;
    }

    private static void AppendRolloutMessages(JsonArray target, IReadOnlyList<AgentRolloutEntry> entries, bool nativeTools)
    {
        var i = 0;
        while (i < entries.Count)
        {
            var entry = entries[i];
            if (entry.Kind == AgentRolloutKind.ToolCall && nativeTools)
            {
                var runId = entry.RunId;
                var calls = new JsonArray();
                while (i < entries.Count && entries[i].Kind == AgentRolloutKind.ToolCall && entries[i].RunId == runId)
                {
                    var call = entries[i];
                    calls.Add(new JsonObject
                    {
                        ["id"] = string.IsNullOrWhiteSpace(call.ToolCallId) ? call.EntryId : call.ToolCallId,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = call.ToolName ?? string.Empty,
                            ["arguments"] = string.IsNullOrWhiteSpace(call.PayloadJson) ? "{}" : call.PayloadJson,
                        }
                    });
                    i++;
                }

                target.Add(new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = string.Empty,
                    ["tool_calls"] = calls,
                });
                continue;
            }

            if (entry.Kind == AgentRolloutKind.ToolResult && nativeTools)
            {
                target.Add(new JsonObject
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = string.IsNullOrWhiteSpace(entry.ToolCallId) ? entry.EntryId : entry.ToolCallId,
                    ["content"] = entry.ContentText,
                });
                i++;
                continue;
            }

            if (entry.Kind is AgentRolloutKind.EnvSnapshot or AgentRolloutKind.Reasoning)
            {
                i++;
                continue;
            }

            var role = entry.Role switch
            {
                AgentRolloutRole.System => "system",
                AgentRolloutRole.Assistant => "assistant",
                _ => "user",
            };
            var content = entry.Kind == AgentRolloutKind.ToolResult && !nativeTools
                ? $"工具输出（{entry.ToolName}）：\n{entry.ContentText}"
                : entry.ContentText;
            if (!string.IsNullOrEmpty(content))
            {
                target.Add(new JsonObject { ["role"] = role, ["content"] = content });
            }
            i++;
        }
    }

    private static AgentModelResponse ParseNormalizedEnvelope(
        ModelProtocol protocol, string rawJson, ToolProtocolMode effectiveProtocol, string fallbackReason)
    {
        string normalized;
        try
        {
            normalized = ModelProtocolAdapter.NormalizeResponse(protocol, rawJson);
        }
        catch (ModelFault fault)
        {
            return Failure(effectiveProtocol, fallbackReason, fault.ErrorCode, fault.ErrorCode);
        }

        using var doc = JsonDocument.Parse(normalized);
        var root = doc.RootElement;
        var (promptTokens, completionTokens, cachedTokens, cacheWriteTokens) = ReadUsage(root);

        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
        {
            return Failure(effectiveProtocol, fallbackReason, "upstream_empty", "upstream_empty", promptTokens, completionTokens);
        }

        var message = choices[0].TryGetProperty("message", out var msg) ? msg : default;
        if (message.ValueKind != JsonValueKind.Object)
        {
            return Failure(effectiveProtocol, fallbackReason, "model_malformed_response", "model_malformed_response", promptTokens, completionTokens);
        }

        var contentText = message.TryGetProperty("content", out var contentEl)
            ? ModelChoiceContentExtractor.ExtractContentElement(contentEl)
            : null;
        var reasoningText = ModelChoiceContentExtractor.ExtractReasoningElement(message);
        (reasoningText, contentText) = ThinkTagStreamSplitter.SplitComplete(contentText, reasoningText);
        var toolCalls = new List<AgentToolCall>();

        if (message.TryGetProperty("tool_calls", out var callsEl) && callsEl.ValueKind == JsonValueKind.Array)
        {
            var idx = 0;
            foreach (var callEl in callsEl.EnumerateArray())
            {
                if (callEl.ValueKind != JsonValueKind.Object) continue;
                var callId = callEl.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                    ? idEl.GetString() ?? $"call_{idx + 1}"
                    : $"call_{idx + 1}";
                if (callEl.TryGetProperty("function", out var fnEl) && fnEl.ValueKind == JsonValueKind.Object)
                {
                    var name = fnEl.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                    var args = fnEl.TryGetProperty("arguments", out var aEl)
                        ? (aEl.ValueKind == JsonValueKind.String ? aEl.GetString() ?? "{}" : aEl.GetRawText())
                        : "{}";
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        toolCalls.Add(new AgentToolCall(callId, name, args));
                    }
                }
                idx++;
            }
        }

        if (toolCalls.Count == 0 && effectiveProtocol == ToolProtocolMode.JsonFallback && !string.IsNullOrWhiteSpace(contentText))
        {
            if (TryParseJsonFallbackStep(contentText, out var parsedTool, out var finalText))
            {
                if (parsedTool is not null)
                {
                    toolCalls.Add(parsedTool);
                    contentText = null;
                }
                else if (finalText is not null)
                {
                    contentText = finalText;
                }
            }
        }

        return new AgentModelResponse(
            Ok: true,
            EffectiveProtocol: effectiveProtocol,
            FallbackReason: fallbackReason,
            AssistantText: contentText,
            ToolCalls: toolCalls,
            PromptTokens: promptTokens,
            CompletionTokens: completionTokens,
            CachedPromptTokens: cachedTokens,
            CacheWriteTokens: cacheWriteTokens,
            ErrorCode: null,
            SafeErrorSummary: null,
            ReasoningText: string.IsNullOrEmpty(reasoningText) ? null : reasoningText);
    }

    internal static bool TryParseJsonFallbackStep(string raw, out AgentToolCall? toolCall, out string? finalText)
    {
        toolCall = null;
        finalText = null;
        var trimmed = raw.Trim();
        var start = trimmed.IndexOf('{');
        var end = trimmed.LastIndexOf('}');
        if (start < 0 || end <= start) return false;
        try
        {
            using var doc = JsonDocument.Parse(trimmed[start..(end + 1)]);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            var obj = doc.RootElement;
            if (obj.TryGetProperty("final", out var finalEl) && finalEl.ValueKind == JsonValueKind.String)
            {
                finalText = finalEl.GetString();
                return true;
            }
            if (obj.TryGetProperty("tool", out var toolEl) && toolEl.ValueKind == JsonValueKind.String)
            {
                var name = toolEl.GetString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name)) return false;
                var argsJson = obj.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Object
                    ? argsEl.GetRawText()
                    : trimmed[start..(end + 1)];
                toolCall = new AgentToolCall("json_" + Guid.NewGuid().ToString("N")[..8], name.Trim(), argsJson);
                return true;
            }
        }
        catch (JsonException) { }
        return false;
    }

    private static string AppendJsonToolInstructions(string systemPrompt, IReadOnlyList<AgentToolSchema> tools)
    {
        if (tools.Count == 0) return systemPrompt;
        var sb = new StringBuilder(systemPrompt);
        sb.AppendLine().AppendLine("[JSON 工具协议（回退模式）]");
        sb.AppendLine("调用工具时输出单行 JSON：{\"tool\":\"工具名\",\"args\":{...}}；完成任务输出：{\"final\":\"结论\"}。");
        foreach (var tool in tools)
        {
            sb.Append("- ").Append(tool.Name).Append(": ").Append(tool.Description)
                .Append(" schema=").AppendLine(tool.ParametersJsonSchema);
        }
        return sb.ToString();
    }

    private static bool ShouldFallbackToJson(int? status, string? faultCode)
        => string.Equals(faultCode, "upstream_tools_unsupported", StringComparison.Ordinal)
           || (!string.Equals(faultCode, "upstream_stream_unsupported", StringComparison.Ordinal) && status is 400 or 404 or 422 or 501);

    private static bool ShouldFallbackToBuffered(int? status, string? faultCode)
        => status is 400 or 404 or 422 or 501
           || string.Equals(faultCode, "upstream_stream_unsupported", StringComparison.Ordinal)
           || string.Equals(faultCode, "model_malformed_response", StringComparison.Ordinal);

    private static string? DetectUnsupportedToolsError(string body)
        => (body.Contains("tool", StringComparison.OrdinalIgnoreCase)
            || body.Contains("function", StringComparison.OrdinalIgnoreCase))
           && !body.Contains("stream", StringComparison.OrdinalIgnoreCase)
            ? "upstream_tools_unsupported"
            : null;

    private static string? DetectUnsupportedStreamingError(string body)
        => body.Contains("stream", StringComparison.OrdinalIgnoreCase)
            ? "upstream_stream_unsupported"
            : null;

    private static JsonNode ParseObjectOrDefault(string schemaJson)
    {
        if (string.IsNullOrWhiteSpace(schemaJson)) return new JsonObject { ["type"] = "object" };
        try { return JsonNode.Parse(schemaJson) ?? new JsonObject { ["type"] = "object" }; }
        catch (JsonException) { return new JsonObject { ["type"] = "object" }; }
    }

    private static (int Prompt, int Completion, int? Cached, int? CacheWrite) ReadUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            return (0, 0, null, null);
        var prompt = usage.TryGetProperty("prompt_tokens", out var p) && p.TryGetInt32(out var pv) ? Math.Max(0, pv) : 0;
        var completion = usage.TryGetProperty("completion_tokens", out var c) && c.TryGetInt32(out var cv) ? Math.Max(0, cv) : 0;
        int? cached = usage.TryGetProperty("prompt_tokens_details", out var ptd) && ptd.ValueKind == JsonValueKind.Object
            && ptd.TryGetProperty("cached_tokens", out var ct) && ct.TryGetInt32(out var ctv) ? Math.Max(0, ctv) : null;
        int? cacheWrite = usage.TryGetProperty("cache_write_tokens", out var cwt) && cwt.TryGetInt32(out var cwv) ? Math.Max(0, cwv) : null;
        return (prompt, completion, cached, cacheWrite);
    }

    private static AgentModelResponse Failure(
        ToolProtocolMode protocol, string fallbackReason, string errorCode, string safeSummary,
        int promptTokens = 0, int completionTokens = 0)
        => new(false, protocol, fallbackReason, null, Array.Empty<AgentToolCall>(), promptTokens, completionTokens, null, null, errorCode, safeSummary);
}
