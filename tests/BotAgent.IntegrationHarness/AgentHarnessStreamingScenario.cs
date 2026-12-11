using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BotAgent.IntegrationHarness;

public static partial class Program
{
    private static async Task RunAgentHarnessStreamingAndDirProbeScenarioAsync()
    {
        Section("S179 Harness Phase 2 · Bearer-SSE 实时思维链/工具推流 · afterSeq 补齐 · 目录探针与热切换");

        var openAiPort = FreePort(17979);
        var botWsPort = FreePort(13179);
        var panelPort = FreePort(18379);
        const string adminToken = SyntheticZbaAdminToken;
        const string readToken = SyntheticZbaReadToken;
        var dataDir = NewDataDir("s179");
        var workRoot = Path.Combine(dataDir, "workroot");
        var demoProj = Path.Combine(workRoot, "demo-proj");
        var sshDir = Path.Combine(workRoot, ".ssh");
        var opsBackupsDir = Path.Combine(workRoot, "ops", "backups");
        Directory.CreateDirectory(Path.Combine(demoProj, ".git"));
        Directory.CreateDirectory(sshDir);
        Directory.CreateDirectory(opsBackupsDir);
        File.WriteAllText(Path.Combine(demoProj, "hello.txt"), "HELLO_FROM_DEMO_PROJ");
        File.WriteAllText(Path.Combine(workRoot, "root-secret.txt"), "SHOULD_NOT_APPEAR");
        File.WriteAllText(Path.Combine(sshDir, "id_ed25519"), "PRIVATE_KEY_PLACEHOLDER");

        using var openAi = new MockOpenAi(openAiPort);
        openAi.SseChunksSelector = payload =>
        {
            var messages = payload?["messages"]?.AsArray();
            var hasToolResult = messages?.Any(m => m?["role"]?.GetValue<string>() == "tool") == true;
            if (!hasToolResult)
            {
                return
                [
                    """{"id":"cmpl-1","object":"chat.completion.chunk","model":"mock-model","choices":[{"index":0,"delta":{"role":"assistant","reasoning_content":"Inspecting demo-proj "}}]}""",
                    """{"id":"cmpl-1","object":"chat.completion.chunk","model":"mock-model","choices":[{"index":0,"delta":{"reasoning_content":"hello file."}}]}""",
                    """{"id":"cmpl-1","object":"chat.completion.chunk","model":"mock-model","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_s179_read","type":"function","function":{"name":"read","arguments":"{\"path\":\"hello.txt\"}"}}]}}]}""",
                    """{"id":"cmpl-1","object":"chat.completion.chunk","model":"mock-model","choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":30,"completion_tokens":15,"total_tokens":45}}"""
                ];
            }

            return
            [
                """{"id":"cmpl-2","object":"chat.completion.chunk","model":"mock-model","choices":[{"index":0,"delta":{"role":"assistant","reasoning_content":"Read succeeded, summarizing."}}]}""",
                """{"id":"cmpl-2","object":"chat.completion.chunk","model":"mock-model","choices":[{"index":0,"delta":{"content":"S179_"}}]}""",
                """{"id":"cmpl-2","object":"chat.completion.chunk","model":"mock-model","choices":[{"index":0,"delta":{"content":"STREAM_OK"}}]}""",
                """{"id":"cmpl-2","object":"chat.completion.chunk","model":"mock-model","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":40,"completion_tokens":12,"total_tokens":52}}"""
            ];
        };
        openAi.Start();

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        using var bot = StartBot(new Dictionary<string, string>
        {
            ["BOTAGENT_DATA_DIR"] = dataDir,
            ["BOTAGENT_API_KEY"] = "sk-mock",
            ["BOTAGENT_BASE_URL"] = openAi.BaseUrl,
            ["BOTAGENT_MODEL"] = "mock-model",
            ["BOTAGENT_QQ_ONEBOT_PROTOCOL"] = "ReverseWebSocket",
            ["BOTAGENT_QQ_ONEBOT_URL"] = $"http://0.0.0.0:{botWsPort}",
            ["BOTAGENT_QQ_UIN"] = "10001",
            ["BOTAGENT_WHITELIST"] = "10005",
            ["BOTAGENT_AGENT_SERVER"] = "1",
            ["BOTAGENT_AGENT_SERVER_TOOLS"] = "read,write,bash",
            ["BOTAGENT_AGENT_SERVER_WORKDIR"] = workRoot,
            ["BOTAGENT_SPLIT_REPLIES"] = "0",
            ["BOTAGENT_STICKERS"] = "0",
            ["BOTAGENT_HEALTH_PORT"] = panelPort.ToString(),
            ["BOTAGENT_ZBA_TOKEN"] = adminToken,
            ["BOTAGENT_ZBA_READ_TOKEN"] = readToken,
        });
        await WaitForPortAsync(panelPort, cts.Token, bot);

        var root = $"http://127.0.0.1:{panelPort}/zba/v1";
        using var http = new HttpClient();

        // 1. Directory probe (Read 403, sensitive .ssh & folded ops/./backups & UNC 403 path_forbidden, files excluded, demo-proj marked)
        var dirReadDenied = await ZbaAsync(http, "GET", $"{root}/agent/directories?targetId=local.container", readToken);
        var dirOk = await ZbaAsync(http, "GET",
            $"{root}/agent/directories?targetId=local.container&path={Uri.EscapeDataString(workRoot)}", adminToken);
        var dirSshDenied = await ZbaAsync(http, "GET",
            $"{root}/agent/directories?targetId=local.container&path={Uri.EscapeDataString(sshDir)}", adminToken);
        var dirDotBakDenied = await ZbaAsync(http, "GET",
            $"{root}/agent/directories?targetId=local.container&path={Uri.EscapeDataString(Path.Combine(workRoot, "ops", ".", "backups"))}", adminToken);
        var dirUncDenied = await ZbaAsync(http, "GET",
            $"{root}/agent/directories?targetId=local.container&path={Uri.EscapeDataString(@"\\example.com\share\proj")}", adminToken);
        Check("★ GET /zba/v1/agent/directories 校验只读拒绝 403、敏感目录/折叠路径/UNC 拦截 403、绝不返回文件且标出工作区",
            dirReadDenied.Status == 403
            && dirOk.Status == 200
            && dirOk.Body.Contains("\"name\":\"demo-proj\"", StringComparison.Ordinal)
            && dirOk.Body.Contains("\"hasWorkspaceMarker\":true", StringComparison.Ordinal)
            && !dirOk.Body.Contains(".ssh", StringComparison.Ordinal)
            && !dirOk.Body.Contains("root-secret.txt", StringComparison.Ordinal)
            && dirSshDenied.Status == 403
            && dirSshDenied.Body.Contains("path_forbidden", StringComparison.Ordinal)
            && dirDotBakDenied.Status == 403
            && dirDotBakDenied.Body.Contains("path_forbidden", StringComparison.Ordinal)
            && dirUncDenied.Status == 403
            && dirUncDenied.Body.Contains("path_forbidden", StringComparison.Ordinal),
            $"dirRead={dirReadDenied.Status} dirOk={dirOk.Status} dirSsh={dirSshDenied.Status} dotBak={dirDotBakDenied.Status} unc={dirUncDenied.Status}");

        // 2. Create session & idle hot-switch cwd to demo-proj
        var createRes = await ZbaAsync(http, "POST", $"{root}/agent/sessions", adminToken,
            """{"title":"S179 Stream Session","idempotencyKey":"s179-create-01"}""");
        var sessionId = JsonDocument.Parse(createRes.Body).RootElement.GetProperty("sessionId").GetString()!;
        var targetBody = JsonSerializer.Serialize(new { targetId = "local.container", cwd = demoProj, idempotencyKey = "s179-target-01" });
        var switchRes = await ZbaAsync(http, "PATCH", $"{root}/agent/sessions/{sessionId}/target", adminToken, targetBody);
        Check("★ 空闲会话热切换 cwd 成功并回传新工作目录",
            createRes.Status == 200 && switchRes.Status == 200 && switchRes.Body.Contains("demo-proj", StringComparison.Ordinal));

        // 3. Bearer-SSE Fail-Closed endpoint checks (no token 401, query token ignored/rejected, Read 403, bad afterSeq 400, unknown 404)
        using var noTokenResp = await http.GetAsync($"{root}/agent/sessions/{sessionId}/stream?token={Uri.EscapeDataString(adminToken)}", cts.Token);
        var streamRead = await ZbaAsync(http, "GET", $"{root}/agent/sessions/{sessionId}/stream", readToken);
        var streamQueryTok = await ZbaAsync(http, "GET", $"{root}/agent/sessions/{sessionId}/stream?token={Uri.EscapeDataString(adminToken)}", adminToken);
        var streamBadSeq = await ZbaAsync(http, "GET", $"{root}/agent/sessions/{sessionId}/stream?afterSeq=-5", adminToken);
        var streamMissing = await ZbaAsync(http, "GET", $"{root}/agent/sessions/ws-nonexistent/stream", adminToken);
        Check("★ GET /agent/sessions/{id}/stream Fail-Closed 拦截（401 无头/URL 令牌、403 Read、400 query/afterSeq、404 未知会话）",
            (int)noTokenResp.StatusCode == 401
            && streamRead.Status == 403
            && streamQueryTok.Status == 400
            && streamBadSeq.Status == 400
            && streamMissing.Status == 404,
            $"noTok={(int)noTokenResp.StatusCode} read={streamRead.Status} qTok={streamQueryTok.Status} badSeq={streamBadSeq.Status} missing={streamMissing.Status}");

        // 4. Open real HTTP Bearer-SSE connection before prompt, then stream two-step run (reasoning + read tool + answer)
        using var sseReq = new HttpRequestMessage(HttpMethod.Get, $"{root}/agent/sessions/{sessionId}/stream?afterSeq=0");
        sseReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        using var sseResp = await http.SendAsync(sseReq, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Check("★ Bearer-SSE 建立连接返回 200 text/event-stream",
            (int)sseResp.StatusCode == 200
            && sseResp.Content.Headers.ContentType?.MediaType == "text/event-stream");

        await using var sseStream = await sseResp.Content.ReadAsStreamAsync(cts.Token);
        using var sseReader = new StreamReader(sseStream);
        var readyJson = await WaitForSseEventAsync(sseReader, "ready", TimeSpan.FromSeconds(10), cts.Token);
        using (var readyDoc = JsonDocument.Parse(readyJson))
        {
            var r = readyDoc.RootElement;
            Check("★ SSE ready 握手包含 streamEpoch / latestSeq / replayGap / seqReset / activeRunId 元数据",
                r.GetProperty("ok").GetBoolean()
                && r.TryGetProperty("streamEpoch", out var ep) && ep.ValueKind == JsonValueKind.String
                && r.TryGetProperty("latestSeq", out var ls) && ls.ValueKind == JsonValueKind.Number
                && r.TryGetProperty("replayGap", out _)
                && r.TryGetProperty("seqReset", out _)
                && r.TryGetProperty("activeRunId", out _));
        }

        var promptRes = await ZbaAsync(http, "POST", $"{root}/agent/sessions/{sessionId}/prompt", adminToken,
            """{"text":"Please read hello.txt and reply","idempotencyKey":"s179-prompt-01"}""");
        Check("★ POST /prompt 启动双步流式推理与工具运行", promptRes.Status == 200);

        var liveFrames = await ReadSseFramesUntilAsync(sseReader, "run_completed", TimeSpan.FromSeconds(25), cts.Token);
        var kinds = liveFrames.Select(f => f.Kind).ToHashSet(StringComparer.Ordinal);
        var monotonicSeq = true;
        for (var i = 1; i < liveFrames.Count; i++)
        {
            if (liveFrames[i].Seq <= liveFrames[i - 1].Seq) { monotonicSeq = false; break; }
        }
        var toolCompleted = liveFrames.FirstOrDefault(f => f.Kind == "tool_call_completed");
        var assistantText = string.Concat(liveFrames.Where(f => f.Kind == "assistant_delta").Select(f => f.Text));
        var reasoningText = string.Concat(liveFrames.Where(f => f.Kind == "reasoning_delta").Select(f => f.Text));

        Check("★ SSE 实时推流收到完整生命周期事件且 Seq 严格递增",
            monotonicSeq
            && kinds.Contains("run_started")
            && kinds.Contains("step_started")
            && kinds.Contains("reasoning_delta")
            && kinds.Contains("reasoning_done")
            && kinds.Contains("tool_call_delta")
            && kinds.Contains("tool_call_started")
            && kinds.Contains("tool_call_completed")
            && kinds.Contains("assistant_delta")
            && kinds.Contains("assistant_done")
            && kinds.Contains("run_completed")
            && toolCompleted is { Ok: true, ToolName: "read" }
            && reasoningText.Contains("Inspecting demo-proj", StringComparison.Ordinal)
            && assistantText == "S179_STREAM_OK",
            $"count={liveFrames.Count} kinds={string.Join(",", kinds)} assistant={assistantText}");

        // 5. Verify reasoning persistence in /rollout + SQLite v19
        await WaitUntilAsync(() =>
            DbProbe.Count(dataDir, $"SELECT COUNT(*) FROM agent_rollout_entries WHERE session_id='{sessionId}' AND kind='assistant_message';") >= 1,
            TimeSpan.FromSeconds(15));
        var rolloutRes = await ZbaAsync(http, "GET", $"{root}/agent/sessions/{sessionId}/rollout?limit=50", adminToken);
        Check("★ /rollout 零迁移持久化还原 kind=reasoning 与 assistant_message 且保持 Schema v20",
            rolloutRes.Status == 200
            && rolloutRes.Body.Contains("\"kind\":\"reasoning\"", StringComparison.Ordinal)
            && rolloutRes.Body.Contains("Inspecting demo-proj hello file.", StringComparison.Ordinal)
            && rolloutRes.Body.Contains("S179_STREAM_OK", StringComparison.Ordinal)
            && DbProbe.Count(dataDir, "PRAGMA user_version;") == 20);

        // 6. Verify afterSeq reconnect tail replay from 512-frame bounded ring
        var midSeq = liveFrames[liveFrames.Count / 2].Seq;
        using var replayReq = new HttpRequestMessage(HttpMethod.Get, $"{root}/agent/sessions/{sessionId}/stream?afterSeq={midSeq}");
        replayReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        using var replayResp = await http.SendAsync(replayReq, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        await using var replayStream = await replayResp.Content.ReadAsStreamAsync(cts.Token);
        using var replayReader = new StreamReader(replayStream);
        await WaitForSseEventAsync(replayReader, "ready", TimeSpan.FromSeconds(10), cts.Token);
        var replayed = await ReadSseFramesUntilAsync(replayReader, "run_completed", TimeSpan.FromSeconds(10), cts.Token);
        var expectedTail = liveFrames.Where(f => f.Seq > midSeq).Select(f => f.Seq).ToArray();
        var actualTail = replayed.Select(f => f.Seq).ToArray();
        Check("★ 断线重连 ?afterSeq 精确补齐剩余事件且无重复/漏帧",
            expectedTail.Length > 0 && expectedTail.SequenceEqual(actualTail),
            $"expected=[{string.Join(",", expectedTail)}] actual=[{string.Join(",", actualTail)}]");

        // 7. Round1 BE P1-3 & P1-4: High-volume burst (>= 80 frames > old SseClientQueueCapacity=64) replays in one SSE connection without eviction,
        // and stale afterSeq=99999 triggers seqReset=true full replay.
        var burstChunks = new List<string>(82);
        for (var i = 0; i < 80; i++)
        {
            burstChunks.Add($$$"""{"id":"cmpl-burst","object":"chat.completion.chunk","model":"mock-model","choices":[{"index":0,"delta":{"content":"b{{{i}}};"}}]}""");
        }
        burstChunks.Add("""{"id":"cmpl-burst","object":"chat.completion.chunk","model":"mock-model","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":20,"completion_tokens":80,"total_tokens":100}}""");
        openAi.SseChunkDelayMs = 45;
        openAi.SseChunksSelector = _ => burstChunks;

        var burstPromptRes = await ZbaAsync(http, "POST", $"{root}/agent/sessions/{sessionId}/prompt", adminToken,
            """{"text":"Emit 80 burst chunks","idempotencyKey":"s179-prompt-burst-02"}""");
        Check("★ 启动高频 80 分片流式响应以填满 >= 75 帧环形回放", burstPromptRes.Status == 200);

        await WaitUntilAsync(() =>
            DbProbe.Count(dataDir, $"SELECT COUNT(*) FROM agent_rollout_entries WHERE session_id='{sessionId}' AND kind='assistant_message';") >= 2,
            TimeSpan.FromSeconds(25));

        using var burstReplayReq = new HttpRequestMessage(HttpMethod.Get, $"{root}/agent/sessions/{sessionId}/stream?afterSeq=0");
        burstReplayReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        using var burstReplayResp = await http.SendAsync(burstReplayReq, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        await using var burstStream = await burstReplayResp.Content.ReadAsStreamAsync(cts.Token);
        using var burstReader = new StreamReader(burstStream);
        await WaitForSseEventAsync(burstReader, "ready", TimeSpan.FromSeconds(10), cts.Token);
        var burstFrames = await ReadSseFramesUntilSeqCountAsync(burstReader, minExpectedRunCompletedCount: 2, TimeSpan.FromSeconds(15), cts.Token);

        using var resetReq = new HttpRequestMessage(HttpMethod.Get, $"{root}/agent/sessions/{sessionId}/stream?afterSeq=99999");
        resetReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        using var resetResp = await http.SendAsync(resetReq, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        await using var resetStream = await resetResp.Content.ReadAsStreamAsync(cts.Token);
        using var resetReader = new StreamReader(resetStream);
        var resetReadyRaw = await WaitForSseEventAsync(resetReader, "ready", TimeSpan.FromSeconds(10), cts.Token);
        using var resetReadyDoc = JsonDocument.Parse(resetReadyRaw);
        var resetFlag = resetReadyDoc.RootElement.TryGetProperty("seqReset", out var sr) && sr.GetBoolean();
        var resetFrames = await ReadSseFramesUntilSeqCountAsync(resetReader, minExpectedRunCompletedCount: 2, TimeSpan.FromSeconds(15), cts.Token);

        using var epochResetReq = new HttpRequestMessage(HttpMethod.Get, $"{root}/agent/sessions/{sessionId}/stream?afterSeq=5&epoch=stale:epoch");
        epochResetReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        using var epochResetResp = await http.SendAsync(epochResetReq, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        await using var epochResetStream = await epochResetResp.Content.ReadAsStreamAsync(cts.Token);
        using var epochResetReader = new StreamReader(epochResetStream);
        var epochResetReadyRaw = await WaitForSseEventAsync(epochResetReader, "ready", TimeSpan.FromSeconds(10), cts.Token);
        using var epochResetReadyDoc = JsonDocument.Parse(epochResetReadyRaw);
        var epochResetFlag = epochResetReadyDoc.RootElement.TryGetProperty("seqReset", out var esr) && esr.GetBoolean();
        var epochResetFrames = await ReadSseFramesUntilSeqCountAsync(epochResetReader, minExpectedRunCompletedCount: 2, TimeSpan.FromSeconds(15), cts.Token);

        Check("★ >= 75 帧单次 SSE 回放零溢出断流，?afterSeq=99999 与陈旧 ?epoch= 均触发 seqReset 全量补齐",
            burstFrames.Count >= 75
            && resetFlag
            && resetFrames.Count == burstFrames.Count
            && epochResetFlag
            && epochResetFrames.Count == burstFrames.Count,
            $"burstCount={burstFrames.Count} resetFlag={resetFlag} resetCount={resetFrames.Count} epochResetFlag={epochResetFlag} epochResetCount={epochResetFrames.Count}");
    }

    private sealed record ObservedSseFrame(long Seq, string Kind, string? Text, string? ToolName, bool? Ok);

    private static async Task<string> WaitForSseEventAsync(StreamReader reader, string targetEvent, TimeSpan timeout, CancellationToken ct)
    {
        using var limitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limitCts.CancelAfter(timeout);
        string? currentEvent = null;
        string? currentData = null;
        while (!limitCts.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(limitCts.Token);
            if (line is null) throw new InvalidOperationException("sse_closed_before_" + targetEvent);
            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                currentEvent = line["event:".Length..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                currentData = line["data:".Length..].Trim();
            }
            else if (line.Length == 0 && string.Equals(currentEvent, targetEvent, StringComparison.Ordinal))
            {
                return currentData ?? "{}";
            }
        }
        throw new TimeoutException("timed_out_waiting_" + targetEvent);
    }

    private static async Task<List<ObservedSseFrame>> ReadSseFramesUntilSeqCountAsync(
        StreamReader reader, int minExpectedRunCompletedCount, TimeSpan timeout, CancellationToken ct)
    {
        var list = new List<ObservedSseFrame>();
        var completedSeen = 0;
        using var limitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limitCts.CancelAfter(timeout);
        string? eventName = null;
        string? dataJson = null;

        while (!limitCts.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(limitCts.Token);
            if (line is null) break;
            if (line.Length == 0)
            {
                if (!string.IsNullOrEmpty(eventName) && !string.IsNullOrEmpty(dataJson))
                {
                    using var doc = JsonDocument.Parse(dataJson);
                    var r = doc.RootElement;
                    var seq = r.GetProperty("seq").GetInt64();
                    var kind = r.GetProperty("kind").GetString() ?? eventName;
                    var text = r.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                    var tool = r.TryGetProperty("toolName", out var tn) && tn.ValueKind == JsonValueKind.String ? tn.GetString() : null;
                    bool? ok = r.TryGetProperty("ok", out var okEl) && okEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? okEl.GetBoolean()
                        : null;
                    list.Add(new ObservedSseFrame(seq, kind, text, tool, ok));
                    if (string.Equals(kind, "run_completed", StringComparison.Ordinal))
                    {
                        completedSeen++;
                        if (completedSeen >= minExpectedRunCompletedCount) break;
                    }
                }
                eventName = null;
                dataJson = null;
                continue;
            }
            if (line.StartsWith(':')) continue;
            if (line.StartsWith("event:", StringComparison.Ordinal)) eventName = line["event:".Length..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal)) dataJson = line["data:".Length..].Trim();
        }
        return list;
    }

    private static async Task<List<ObservedSseFrame>> ReadSseFramesUntilAsync(
        StreamReader reader, string terminalKind, TimeSpan timeout, CancellationToken ct)
    {
        var list = new List<ObservedSseFrame>();
        using var limitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limitCts.CancelAfter(timeout);
        string? eventName = null;
        string? dataJson = null;

        while (!limitCts.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(limitCts.Token);
            if (line is null) break;
            if (line.Length == 0)
            {
                if (!string.IsNullOrEmpty(eventName) && !string.IsNullOrEmpty(dataJson))
                {
                    using var doc = JsonDocument.Parse(dataJson);
                    var root = doc.RootElement;
                    var seq = root.GetProperty("seq").GetInt64();
                    var kind = root.GetProperty("kind").GetString() ?? eventName;
                    var text = root.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                    var tool = root.TryGetProperty("toolName", out var tn) && tn.ValueKind == JsonValueKind.String ? tn.GetString() : null;
                    bool? ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? okEl.GetBoolean()
                        : null;
                    list.Add(new ObservedSseFrame(seq, kind, text, tool, ok));
                    if (string.Equals(kind, terminalKind, StringComparison.Ordinal))
                    {
                        break;
                    }
                }
                eventName = null;
                dataJson = null;
                continue;
            }
            if (line.StartsWith(':')) continue;
            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                eventName = line["event:".Length..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                dataJson = line["data:".Length..].Trim();
            }
        }
        return list;
    }
}
