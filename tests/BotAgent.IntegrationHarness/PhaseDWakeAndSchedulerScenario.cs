using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace BotAgent.IntegrationHarness;

public static partial class Program
{
    private static async Task RunPhaseDWakeLifecycleAndRestartReplayScenarioAsync()
    {
        Section("S176 Phase D Wake Endpoint 全生命周期 · ZBA 令牌隔离 · 跨重启幂等 · 轮换与归档拒收");

        var openAiPort = FreePort(17976);
        var botWsPort = FreePort(13176);
        var panelPort = FreePort(18376);
        const string adminToken = SyntheticZbaAdminToken;
        var dataDir = NewDataDir("s176");

        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();
        openAi.EnqueueReply("S176_WAKE_OK_1");
        openAi.EnqueueReply("S176_WAKE_OK_2");

        Dictionary<string, string> BuildEnv() => new()
        {
            ["BOTAGENT_DATA_DIR"] = dataDir,
            ["BOTAGENT_API_KEY"] = "sk-mock",
            ["BOTAGENT_BASE_URL"] = openAi.BaseUrl,
            ["BOTAGENT_MODEL"] = "mock-model",
            ["BOTAGENT_QQ_ONEBOT_PROTOCOL"] = "ReverseWebSocket",
            ["BOTAGENT_QQ_ONEBOT_URL"] = $"http://0.0.0.0:{botWsPort}",
            ["BOTAGENT_QQ_UIN"] = "10001",
            ["BOTAGENT_WHITELIST"] = "10005",
            ["BOTAGENT_HEALTH_PORT"] = panelPort.ToString(),
            ["BOTAGENT_ZBA_TOKEN"] = adminToken,
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        string sessionId;
        string endpointId;
        string secret1;

        using (var bot = StartBot(BuildEnv()))
        {
            await WaitForPortAsync(panelPort, cts.Token, bot);
            var root = $"http://127.0.0.1:{panelPort}/zba/v1";
            using var http = new HttpClient();

            var createSess = await ZbaAsync(http, "POST", root + "/agent/sessions", adminToken,
                """{"title":"S176 Wake Session","idempotencyKey":"s176-sess-1"}""");
            Check("★ 创建 WorkConsole 根会话成功", createSess.Status == 200, createSess.Body);
            sessionId = JsonDocument.Parse(createSess.Body).RootElement.GetProperty("sessionId").GetString()!;

            var createWake = await ZbaAsync(http, "POST", root + "/wakes", adminToken,
                $$"""{"targetSessionId":"{{sessionId}}","displayName":"BuildMonitor","authMode":"bearer","rateLimitPerMin":20,"coalesceWindowMs":0,"idempotencyKey":"s176-wake-c1"}""");
            Check("★ 创建 Wake 端点默认停用且一次性返回高熵密钥",
                createWake.Status == 200
                && !JsonDocument.Parse(createWake.Body).RootElement.GetProperty("endpoint").GetProperty("enabled").GetBoolean(),
                createWake.Body);
            var wakeRoot = JsonDocument.Parse(createWake.Body).RootElement;
            endpointId = wakeRoot.GetProperty("endpoint").GetProperty("endpointId").GetString()!;
            secret1 = wakeRoot.GetProperty("secret").GetString()!;

            // Verify GET /wakes never echoes plaintext secret
            var listed = await ZbaAsync(http, "GET", root + "/wakes", adminToken);
            Check("★ GET /wakes 绝不回显明文 Secret",
                listed.Status == 200 && !listed.Body.Contains(secret1, StringComparison.Ordinal));

            // Disabled by default -> 403; ZBA AdminToken -> 403 zba_token_forbidden_on_wake
            var trigDisabled = await ZbaAsync(http, "POST", root + $"/wakes/{endpointId}/trigger", secret1,
                """{"text":"early event"}""");
            var trigAdmin = await ZbaAsync(http, "POST", root + $"/wakes/{endpointId}/trigger", adminToken,
                """{"text":"wrong token type"}""");
            Check("★ Wake 默认停用返回 403 且拒绝 ZBA Admin 令牌 (zba_token_forbidden_on_wake)",
                trigDisabled.Status == 403
                && trigAdmin.Status == 403
                && trigAdmin.Body.Contains("zba_token_forbidden_on_wake", StringComparison.Ordinal),
                $"dis={trigDisabled.Status}, admin={trigAdmin.Body}");

            // Enable endpoint
            var enable = await ZbaAsync(http, "PATCH", root + $"/wakes/{endpointId}", adminToken,
                """{"enabled":true,"idempotencyKey":"s176-wake-en"}""");
            Check("★ PATCH /wakes/{id} 启用端点成功", enable.Status == 200);

            var badSecretTrig = await ZbaAsync(http, "POST", root + $"/wakes/{endpointId}/trigger", "wk_invalid_token",
                """{"text":"bad"}""");
            Check("★ 错误 Endpoint Secret 返回 401", badSecretTrig.Status == 401);

            var trig1 = await ZbaHeadersAsync(http, "POST", root + $"/wakes/{endpointId}/trigger", secret1,
                """{"text":"Deploy #42 green"}""",
                new Dictionary<string, string> { ["X-Wake-Event-Id"] = "s176-evt-42" });
            Check("★ Bearer 触发 Wake 端点返回 200 accepted",
                trig1.Status == 200 && trig1.Body.Contains("accepted", StringComparison.Ordinal), trig1.Body);

            await WaitUntilAsync(() =>
                DbProbe.Count(dataDir, $"SELECT COUNT(*) FROM agent_rollout_entries WHERE session_id='{sessionId}' AND kind='assistant_message';") >= 1,
                TimeSpan.FromSeconds(25));

            var events = await ZbaAsync(http, "GET", root + "/events?after=0&limit=100", adminToken);
            Check("★ /zba/v1/events 广播无正文 agent.wake.accepted 事件",
                events.Status == 200
                && events.Body.Contains("agent.wake.accepted", StringComparison.Ordinal)
                && !events.Body.Contains("Deploy #42 green", StringComparison.Ordinal),
                events.Body);
        }

        // Restart host -> verify cross-restart idempotency & SQLite v19 zero-plaintext invariant
        var rolloutBeforeRestart = DbProbe.Count(dataDir, $"SELECT COUNT(*) FROM agent_rollout_entries WHERE session_id='{sessionId}';");

        using (var botRestarted = StartBot(BuildEnv()))
        {
            await WaitForPortAsync(panelPort, cts.Token, botRestarted);
            var root = $"http://127.0.0.1:{panelPort}/zba/v1";
            using var http = new HttpClient();

            var replayAfterRestart = await ZbaHeadersAsync(http, "POST", root + $"/wakes/{endpointId}/trigger", secret1,
                """{"text":"Deploy #42 green"}""",
                new Dictionary<string, string> { ["X-Wake-Event-Id"] = "s176-evt-42" });
            Check("★ 重启后重放相同 X-Wake-Event-Id 返回 200 replayed 且不重复入库/执行",
                replayAfterRestart.Status == 200
                && replayAfterRestart.Body.Contains("replayed", StringComparison.Ordinal)
                && DbProbe.Count(dataDir, $"SELECT COUNT(*) FROM agent_rollout_entries WHERE session_id='{sessionId}';") == rolloutBeforeRestart,
                replayAfterRestart.Body);

            // Rotate secret -> old fails 401, new succeeds 200
            var rotated = await ZbaAsync(http, "POST", root + $"/wakes/{endpointId}/rotate-secret", adminToken,
                """{"idempotencyKey":"s176-rot-1"}""");
            var secret2 = JsonDocument.Parse(rotated.Body).RootElement.GetProperty("secret").GetString()!;
            var oldCheck = await ZbaAsync(http, "POST", root + $"/wakes/{endpointId}/trigger", secret1,
                """{"text":"using old"}""");
            var newCheck = await ZbaHeadersAsync(http, "POST", root + $"/wakes/{endpointId}/trigger", secret2,
                """{"text":"using new"}""",
                new Dictionary<string, string> { ["X-Wake-Event-Id"] = "s176-evt-43" });
            Check("★ 密钥轮换后旧密钥立即 401 失效，新密钥 200 生效",
                rotated.Status == 200 && oldCheck.Status == 401 && newCheck.Status == 200);

            await WaitUntilAsync(() =>
                DbProbe.Count(dataDir, $"SELECT COUNT(*) FROM agent_rollout_entries WHERE session_id='{sessionId}' AND kind='assistant_message';") >= 2,
                TimeSpan.FromSeconds(25));

            // Archive session -> trigger returns 409 session_archived
            var arc = await ZbaAsync(http, "POST", root + $"/agent/sessions/{sessionId}/archive", adminToken,
                """{"idempotencyKey":"s176-arc-1"}""");
            var afterArcTrig = await ZbaAsync(http, "POST", root + $"/wakes/{endpointId}/trigger", secret2,
                """{"text":"after archive"}""");
            Check("★ 会话归档级联停用 Wake 端点，合法密钥触发返回 409 session_archived",
                arc.Status == 200 && afterArcTrig.Status == 409
                && afterArcTrig.Body.Contains("session_archived", StringComparison.Ordinal),
                afterArcTrig.Body);
        }

        Check("★ 真实数据库升级至 PRAGMA user_version = 20 且 agent_wake_endpoints 零明文 Secret",
            DbProbe.Count(dataDir, "PRAGMA user_version;") == 20
            && DbProbe.Count(dataDir, $"SELECT COUNT(*) FROM agent_wake_endpoints WHERE endpoint_id='{endpointId}' AND instr(secret_sha256, 'wk_')=0;") == 1);
    }

    private static async Task RunPhaseDSchedulerDecouplingAndHmacWakeScenarioAsync()
    {
        Section("S177 Phase D Scheduler 三元解耦 · QQ 官方投递拦截 · HMAC-SHA256 Wake 验签与 429 限流");

        var openAiPort = FreePort(17977);
        var botWsPort = FreePort(13177);
        var panelPort = FreePort(18377);
        const string adminToken = SyntheticZbaAdminToken;
        var dataDir = NewDataDir("s177");

        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();
        openAi.EnqueueReply("S177_HMAC_OK");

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
            ["BOTAGENT_HEALTH_PORT"] = panelPort.ToString(),
            ["BOTAGENT_ZBA_TOKEN"] = adminToken,
        });

        await WaitForPortAsync(panelPort, cts.Token, bot);
        var root = $"http://127.0.0.1:{panelPort}/zba/v1";
        using var http = new HttpClient();

        var createSess = await ZbaAsync(http, "POST", root + "/agent/sessions", adminToken,
            """{"title":"S177 Exec Session","idempotencyKey":"s177-sess-1"}""");
        var sessionId = JsonDocument.Parse(createSess.Body).RootElement.GetProperty("sessionId").GetString()!;

        // 1. Save decoupled scheduled job (origin != execution != delivery)
        var fireAt = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds();
        var saveDec = await ZbaAsync(http, "POST", root + "/scheduler/save", adminToken,
            $$"""
            {
              "expectedRevision": 0,
              "idempotencyKey": "s177-sched-1",
              "jobId": "job-s177-dec",
              "scopeKey": "private:10005",
              "kind": "once_reminder",
              "text": "decoupled report",
              "enabled": true,
              "nextFireUnix": {{fireAt}},
              "originScopeKey": "private:10005",
              "executionSessionId": "{{sessionId}}",
              "deliveryTargetKey": "workspace:owner"
            }
            """);
        Check("★ /zba/v1/scheduler/save 持久化来源/执行/投递三元解耦字段",
            saveDec.Status == 200
            && saveDec.Body.Contains("\"originScopeKey\":\"private:10005\"", StringComparison.Ordinal)
            && saveDec.Body.Contains($"\"executionSessionId\":\"{sessionId}\"", StringComparison.Ordinal)
            && saveDec.Body.Contains("\"deliveryTargetKey\":\"workspace:owner\"", StringComparison.Ordinal),
            saveDec.Body);

        // Reject official deliveryTargetKey (QQ Official passive boundary)
        var saveOfficial = await ZbaAsync(http, "POST", root + "/scheduler/save", adminToken,
            $$"""
            {
              "expectedRevision": 1,
              "idempotencyKey": "s177-sched-bad",
              "jobId": "job-s177-official",
              "scopeKey": "workspace:owner",
              "kind": "once_reminder",
              "text": "must fail",
              "enabled": true,
              "nextFireUnix": {{fireAt}},
              "deliveryTargetKey": "official:openid-10001"
            }
            """);
        Check("★ Scheduler 拒绝将 deliveryTargetKey 指向 QQ 官方主动外发",
            saveOfficial.Status == 400 && saveOfficial.Body.Contains("passive_trigger_required", StringComparison.Ordinal),
            saveOfficial.Body);

        // 2. HMAC-SHA256 wake endpoint + replay protection + rate limit (rateLimitPerMin = 1)
        var createHmac = await ZbaAsync(http, "POST", root + "/wakes", adminToken,
            $$"""{"targetSessionId":"{{sessionId}}","displayName":"HmacS177","authMode":"hmac_sha256","rateLimitPerMin":1,"coalesceWindowMs":0,"idempotencyKey":"s177-hmac-c"}""");
        var hDoc = JsonDocument.Parse(createHmac.Body).RootElement;
        var hmacEpId = hDoc.GetProperty("endpoint").GetProperty("endpointId").GetString()!;
        var hmacSecret = hDoc.GetProperty("secret").GetString()!;

        await ZbaAsync(http, "PATCH", root + $"/wakes/{hmacEpId}", adminToken,
            """{"enabled":true,"idempotencyKey":"s177-hmac-en"}""");

        const string payload = """{"text":"Signed Alert"}""";
        static string Sign(string sec, string ts, string body)
            => "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(sec), Encoding.UTF8.GetBytes(ts + "." + body)));

        var staleTs = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds().ToString();
        var staleResp = await ZbaHeadersAsync(http, "POST", root + $"/wakes/{hmacEpId}/trigger", null, payload,
            new Dictionary<string, string> { ["X-Wake-Timestamp"] = staleTs, ["X-Wake-Signature"] = Sign(hmacSecret, staleTs, payload) });
        Check("★ HMAC-SHA256 过期时间戳返回 401 wake_timestamp_expired",
            staleResp.Status == 401 && staleResp.Body.Contains("wake_timestamp_expired", StringComparison.Ordinal),
            staleResp.Body);

        var okTs = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var okResp = await ZbaHeadersAsync(http, "POST", root + $"/wakes/{hmacEpId}/trigger", null, payload,
            new Dictionary<string, string> { ["X-Wake-Timestamp"] = okTs, ["X-Wake-Signature"] = Sign(hmacSecret, okTs, payload), ["X-Wake-Event-Id"] = "s177-h-1" });
        Check("★ 有效 HMAC-SHA256 签名触发 Wake 成功", okResp.Status == 200, okResp.Body);

        var overRateResp = await ZbaHeadersAsync(http, "POST", root + $"/wakes/{hmacEpId}/trigger", null, """{"text":"Over limit"}""",
            new Dictionary<string, string> { ["X-Wake-Timestamp"] = okTs, ["X-Wake-Signature"] = Sign(hmacSecret, okTs, """{"text":"Over limit"}"""), ["X-Wake-Event-Id"] = "s177-h-2" });
        Check("★ 超出每分钟速率限制返回 429 wake_rate_limited",
            overRateResp.Status == 429 && overRateResp.Body.Contains("wake_rate_limited", StringComparison.Ordinal),
            overRateResp.Body);
    }

    private static async Task<(int Status, string Body)> ZbaHeadersAsync(
        HttpClient http, string method, string url, string? token, string? json, Dictionary<string, string>? extraHeaders = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (token is not null) request.Headers.Authorization = new("Bearer", token);
        if (extraHeaders is not null)
        {
            foreach (var kv in extraHeaders) request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        }
        if (json is not null)
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }
}
