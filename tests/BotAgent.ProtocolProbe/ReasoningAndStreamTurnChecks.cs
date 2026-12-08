using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Model;
using BotAgent.Domain.Ports;
using BotAgent.Model;
using BotAgent.Model.Protocols;

internal static class ReasoningAndStreamTurnChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        VerifyNonStreamingReasoningNormalization(check);
        await VerifyStreamingReasoningNormalizationAsync(check);
        VerifyThinkTagStreamSplitter(check);
        await VerifyAgentModelClientStreamAndReasoningAsync(check);
    }

    private static void VerifyNonStreamingReasoningNormalization(Action<bool, string> check)
    {
        var openaiChat = ModelProtocolAdapter.NormalizeResponse(
            ModelProtocol.OpenAiChat,
            """{"choices":[{"message":{"role":"assistant","content":"OK","reasoning_content":"step-chat"}}]}""");
        var azureChat = ModelProtocolAdapter.NormalizeResponse(
            ModelProtocol.AzureOpenAi,
            """{"choices":[{"message":{"role":"assistant","content":[{"type":"thought","text":"step-az"},{"type":"text","text":"OK"}]}}]}""");
        var responses = ModelProtocolAdapter.NormalizeResponse(
            ModelProtocol.OpenAiResponses,
            """{"output":[{"type":"reasoning","summary":[{"type":"summary_text","text":"step-resp"}]},{"type":"message","content":[{"type":"output_text","text":"OK"}]}]}""");
        var anthropic = ModelProtocolAdapter.NormalizeResponse(
            ModelProtocol.AnthropicMessages,
            """{"content":[{"type":"thinking","thinking":"step-ant"},{"type":"text","text":"OK"}]}""");
        var gemini = ModelProtocolAdapter.NormalizeResponse(
            ModelProtocol.GeminiGenerateContent,
            """{"candidates":[{"content":{"parts":[{"thought":true,"text":"step-gem"},{"text":"OK"}]}}]}""");
        var ollama = ModelProtocolAdapter.NormalizeResponse(
            ModelProtocol.Ollama,
            """{"message":{"thinking":"step-oll","content":"OK"},"done":true}""");

        check(ReadReasoning(openaiChat) == "step-chat", "OpenAiChat non-stream normalizes reasoning_content");
        check(ReadReasoning(azureChat) == "step-az", "AzureOpenAi non-stream normalizes content thought block");
        check(ReadReasoning(responses) == "step-resp", "OpenAiResponses non-stream normalizes reasoning item");
        check(ReadReasoning(anthropic) == "step-ant", "AnthropicMessages non-stream normalizes thinking block");
        check(ReadReasoning(gemini) == "step-gem", "Gemini non-stream normalizes thought=true part");
        check(ReadReasoning(ollama) == "step-oll", "Ollama non-stream normalizes message.thinking");
    }

    private static string? ReadReasoning(string normalizedJson)
    {
        var node = JsonNode.Parse(normalizedJson);
        return node?["choices"]?[0]?["message"]?["reasoning"]?.GetValue<string>();
    }

    private static async Task VerifyStreamingReasoningNormalizationAsync(Action<bool, string> check)
    {
        var cases = new (ModelProtocol Protocol, string Wire, string Expected)[]
        {
            (ModelProtocol.OpenAiChat, """{"choices":[{"delta":{"reasoning_content":"r-chat"}}]}""", "r-chat"),
            (ModelProtocol.AzureOpenAi, """{"choices":[{"delta":{"reasoning_content":"r-az"}}]}""", "r-az"),
            (ModelProtocol.OpenAiResponses, """{"type":"response.reasoning_summary_text.delta","delta":"r-resp"}""", "r-resp"),
            (ModelProtocol.AnthropicMessages, """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"r-ant"}}""", "r-ant"),
            (ModelProtocol.GeminiGenerateContent, """{"candidates":[{"content":{"parts":[{"thought":true,"text":"r-gem"}]}}]}""", "r-gem"),
            (ModelProtocol.Ollama, """{"message":{"thinking":"r-oll","content":""},"done":false}""", "r-oll"),
        };

        foreach (var (protocol, wire, expected) in cases)
        {
            var chunks = await StreamingChecks.Decode(protocol, wire);
            var got = chunks[0]["choices"]?[0]?["delta"]?["reasoning"]?.GetValue<string>();
            check(got == expected, $"{protocol} streaming decodes delta.reasoning");
        }
    }

    private static void VerifyThinkTagStreamSplitter(Action<bool, string> check)
    {
        var r = new StringBuilder();
        var a = new StringBuilder();
        var splitter = new ThinkTagStreamSplitter();
        foreach (var chunk in new[] { "  <THI", "NK>step-1", " </th", "ink>final ", "answer" })
        {
            splitter.Push(chunk, (isReasoning, text) => { if (isReasoning) r.Append(text); else a.Append(text); });
        }
        splitter.Flush((isReasoning, text) => { if (isReasoning) r.Append(text); else a.Append(text); });
        check(r.ToString() == "step-1 " && a.ToString() == "final answer",
            "ThinkTagStreamSplitter splits cross-frame <think>...</think> case-insensitively");

        var rMid = new StringBuilder();
        var aMid = new StringBuilder();
        var midSplitter = new ThinkTagStreamSplitter();
        midSplitter.Push("prose before <think>literal</think> end", (isReasoning, text) =>
        {
            if (isReasoning) rMid.Append(text); else aMid.Append(text);
        });
        midSplitter.Flush((isReasoning, text) => { if (isReasoning) rMid.Append(text); else aMid.Append(text); });
        check(rMid.Length == 0 && aMid.ToString() == "prose before <think>literal</think> end",
            "ThinkTagStreamSplitter does not strip literal <think> tags appearing mid-prose");

        var rEof = new StringBuilder();
        var aEof = new StringBuilder();
        var eofSplitter = new ThinkTagStreamSplitter();
        eofSplitter.Push("<think>unclosed</th", (isReasoning, text) => { if (isReasoning) rEof.Append(text); else aEof.Append(text); });
        eofSplitter.Flush((isReasoning, text) => { if (isReasoning) rEof.Append(text); else aEof.Append(text); });
        check(rEof.ToString() == "unclosed</th" && aEof.Length == 0,
            "ThinkTagStreamSplitter flushes trailing unclosed buffer as reasoning on EOF");

        // Round1 BE P2-2: Nested <think> tags inside reasoning and consecutive <think> blocks
        var rNested = new StringBuilder();
        var aNested = new StringBuilder();
        var nestedSplitter = new ThinkTagStreamSplitter();
        foreach (var ch in new[] { "<think>分析 <thi", "nk>x</th", "ink> 边界继续", "</think>", "<thi", "nk>段2</think>最终<think>保留</think>正文" })
        {
            nestedSplitter.Push(ch, (isReasoning, text) => { if (isReasoning) rNested.Append(text); else aNested.Append(text); });
        }
        nestedSplitter.Flush((isReasoning, text) => { if (isReasoning) rNested.Append(text); else aNested.Append(text); });
        check(rNested.ToString() == "分析 <think>x</think> 边界继续段2" && aNested.ToString() == "最终<think>保留</think>正文",
            "Round1 BE P2-2 ThinkTagStreamSplitter tracks nested <think> depth and multiple consecutive <think> blocks");
    }

    private static async Task VerifyAgentModelClientStreamAndReasoningAsync(Action<bool, string> check)
    {
        // 1. Live SSE stream with reasoning_content, content, multi-chunk tool_calls, usage merge, and skips RolloutKind.Reasoning in outgoing messages
        string? seenRequestJson = null;
        var sseFetcher = new FakeHttp(async (req, _) =>
        {
            seenRequestJson = await req.Content!.ReadAsStringAsync();
            var sse = string.Join("\n\n", new[]
            {
                "data: " + """{"choices":[{"delta":{"reasoning_content":"Inspecting "}}]}""",
                "data: " + """{"choices":[{"delta":{"reasoning_content":"files"}}]}""",
                "data: " + """{"choices":[{"delta":{"content":"Done"}}]}""",
                "data: " + """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"tc_1","type":"function","function":{"name":"read","arguments":"{\"p\":"}}]}}]}""",
                "data: " + """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"a\"}"}}]}}]}""",
                "data: " + """{"choices":[{"delta":{},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":20,"completion_tokens":8,"prompt_tokens_details":{"cached_tokens":5}}}""",
                "data: [DONE]",
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse + "\n\n", Encoding.UTF8, "text/event-stream"),
            };
        });

        var streamClient = new AgentModelClient(sseFetcher, () => new ModelProviderRoute("p1", "https://example.com/v1", "gpt-reason", "sk-test"));
        var chunks = new List<AgentModelStreamChunk>();
        var rollout = new[]
        {
            new AgentRolloutEntry { SessionId = "s1", EntryId = "e1", Kind = AgentRolloutKind.UserInput, Role = AgentRolloutRole.User, ContentText = "hello", SourceSessionId = "s1" },
            new AgentRolloutEntry { SessionId = "s1", EntryId = "e2", Kind = AgentRolloutKind.Reasoning, Role = AgentRolloutRole.Assistant, ContentText = "SECRET_PRIOR_REASONING", SourceSessionId = "s1" },
        };
        var streamReq = new AgentModelRequest("p1", "sys", rollout, [new AgentToolSchema("read", "read", "{}", false)], ToolProtocolMode.NativeTools, 512, 0.2, null, null);
        var streamRes = await streamClient.StreamAgentTurnAsync(streamReq, c => { chunks.Add(c); return ValueTask.CompletedTask; });

        check(streamRes.Ok
            && streamRes.ReasoningText == "Inspecting files"
            && streamRes.AssistantText == "Done"
            && streamRes.ToolCalls.Count == 1
            && streamRes.ToolCalls[0].CallId == "tc_1"
            && streamRes.ToolCalls[0].ToolName == "read"
            && streamRes.ToolCalls[0].ArgumentsJson == """{"p":"a"}"""
            && streamRes.PromptTokens == 20
            && streamRes.CompletionTokens == 8
            && streamRes.CachedPromptTokens == 5
            && chunks.Count(c => c.Kind == AgentModelStreamChunkKind.ReasoningDelta) == 2
            && chunks.Count(c => c.Kind == AgentModelStreamChunkKind.AssistantDelta) == 1
            && chunks.Count(c => c.Kind == AgentModelStreamChunkKind.ToolCallDelta) == 2,
            "AgentModelClient.StreamAgentTurnAsync streams reasoning/content/tool_calls deltas and merges usage");

        check(seenRequestJson is not null && !seenRequestJson.Contains("SECRET_PRIOR_REASONING", StringComparison.Ordinal)
            && JsonNode.Parse(seenRequestJson)!["stream"]!.GetValue<bool>(),
            "AppendRolloutMessages skips AgentRolloutKind.Reasoning and StreamAgentTurnAsync sends stream=true");

        // 2. HTTP 400 streaming unsupported -> transparent buffered fallback with recorded FallbackReason
        var fbCalls = 0;
        var fbFetcher = new FakeHttp((_, _) =>
        {
            fbCalls++;
            if (fbCalls == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"stream parameter is unsupported"}}"""),
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"role":"assistant","content":"<think>buf-think</think>buf-answer"}}],"usage":{"prompt_tokens":4,"completion_tokens":3}}""", Encoding.UTF8, "application/json"),
            });
        });
        var fbClient = new AgentModelClient(fbFetcher, () => new ModelProviderRoute("p2", "https://example.com/v1", "gpt-buf", "sk-test"));
        var fbChunks = new List<AgentModelStreamChunk>();
        var fbRes = await fbClient.StreamAgentTurnAsync(streamReq, c => { fbChunks.Add(c); return ValueTask.CompletedTask; });
        check(fbRes.Ok && fbCalls == 2
            && fbRes.FallbackReason == "upstream_stream_unsupported_http_400"
            && fbRes.ReasoningText == "buf-think"
            && fbRes.AssistantText == "buf-answer"
            && fbChunks.Any(c => c.Kind == AgentModelStreamChunkKind.ReasoningDelta && c.Text == "buf-think")
            && fbChunks.Any(c => c.Kind == AgentModelStreamChunkKind.AssistantDelta && c.Text == "buf-answer"),
            "StreamAgentTurnAsync falls back transparently to buffered mode on HTTP 400 stream rejection");

        // 3. HTTP 200 application/json response on stream=true -> immediate parse + upstream_non_streaming_json
        var jsonOnStreamFetcher = new FakeHttp((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"choices":[{"message":{"role":"assistant","reasoning":"r-json","content":"c-json"}}]}""", Encoding.UTF8, "application/json"),
        }));
        var jsonClient = new AgentModelClient(jsonOnStreamFetcher, () => new ModelProviderRoute("p3", "https://example.com/v1", "gpt-j", "sk-test"));
        var jsonChunks = new List<AgentModelStreamChunk>();
        var jsonRes = await jsonClient.StreamAgentTurnAsync(streamReq, c => { jsonChunks.Add(c); return ValueTask.CompletedTask; });
        check(jsonRes.Ok && jsonRes.FallbackReason == "upstream_non_streaming_json"
            && jsonRes.ReasoningText == "r-json" && jsonRes.AssistantText == "c-json"
            && jsonChunks.Count == 2,
            "StreamAgentTurnAsync handles 200 application/json responses with FallbackReason=upstream_non_streaming_json");

        // 4. JsonFallback streaming splits <think> live and parses {"tool":...} cleanly
        var jfFetcher = new FakeHttp((_, _) =>
        {
            var sse = string.Join("\n\n", new[]
            {
                "data: " + """{"choices":[{"delta":{"content":"<think>plan"}}]}""",
                "data: " + """{"choices":[{"delta":{"content":"</think>{\"tool\":\"lookup\",\"args\":{\"k\":\"v\"}}"}}]}""",
                "data: [DONE]",
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse + "\n\n", Encoding.UTF8, "text/event-stream"),
            });
        });
        var jfClient = new AgentModelClient(jfFetcher, () => new ModelProviderRoute("p4", "https://example.com/v1", "gpt-jf", "sk-test"));
        var jfReq = streamReq with { PreferredProtocol = ToolProtocolMode.JsonFallback };
        var jfChunks = new List<AgentModelStreamChunk>();
        var jfRes = await jfClient.StreamAgentTurnAsync(jfReq, c => { jfChunks.Add(c); return ValueTask.CompletedTask; });
        check(jfRes.Ok && jfRes.EffectiveProtocol == ToolProtocolMode.JsonFallback
            && jfRes.ReasoningText == "plan" && jfRes.AssistantText is null
            && jfRes.ToolCalls.Count == 1 && jfRes.ToolCalls[0].ToolName == "lookup"
            && jfChunks.Any(c => c.Kind == AgentModelStreamChunkKind.ReasoningDelta && c.Text == "plan")
            && jfChunks.Any(c => c.Kind == AgentModelStreamChunkKind.ToolCallDelta && c.ToolName == "lookup"),
            "StreamAgentTurnAsync in JsonFallback streams live reasoning and resolves final tool call without emitting raw JSON");

        // Round1 BE P2-3: leading delta.content whitespace arriving before native delta.reasoning_content preserves exact order
        var leadWsFetcher = new FakeHttp((_, _) =>
        {
            var sse = string.Join("\n\n", new[]
            {
                "data: " + """{"choices":[{"delta":{"content":"\n"}}]}""",
                "data: " + """{"choices":[{"delta":{"reasoning_content":"think"}}]}""",
                "data: " + """{"choices":[{"delta":{"content":"OK"}}]}""",
                "data: [DONE]",
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse + "\n\n", Encoding.UTF8, "text/event-stream"),
            });
        });
        var leadClient = new AgentModelClient(leadWsFetcher, () => new ModelProviderRoute("p5", "https://example.com/v1", "gpt-lead", "sk-test"));
        var leadChunks = new List<AgentModelStreamChunk>();
        var leadRes = await leadClient.StreamAgentTurnAsync(streamReq, c => { leadChunks.Add(c); return ValueTask.CompletedTask; });
        var streamedAssistant = string.Concat(leadChunks.Where(c => c.Kind == AgentModelStreamChunkKind.AssistantDelta).Select(c => c.Text));
        check(leadRes.Ok
            && leadRes.ReasoningText == "think"
            && leadRes.AssistantText == "\nOK"
            && streamedAssistant == "\nOK",
            "Round1 BE P2-3 StreamAgentTurnAsync flushes leading buffered content before native reasoning fast path");
    }
}
