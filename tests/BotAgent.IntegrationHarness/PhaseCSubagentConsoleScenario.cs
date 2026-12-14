using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace BotAgent.IntegrationHarness;

public static partial class Program
{
    private static async Task RunPhaseCUnifiedWorkspaceAndSearchScenarioAsync()
    {
        Section("S173 Phase C WorkConsole 统一 AgentSession · Rollout 分页 · 受权检索与 Compact/Fork");

        var openAiPort = FreePort(17973);
        var botWsPort = FreePort(13173);
        var panelPort = FreePort(18373);
        const string adminToken = SyntheticZbaAdminToken;
        var dataDir = NewDataDir("s173");

        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();
        openAi.EnqueueReply("""{"suitability":90,"reply":"S173 Legacy Workspace Reply"}""");
        openAi.EnqueueReply("S173_SESSION_RESULT");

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
            ["BOTAGENT_SPLIT_REPLIES"] = "0",
            ["BOTAGENT_STICKERS"] = "0",
            ["BOTAGENT_HEALTH_PORT"] = panelPort.ToString(),
            ["BOTAGENT_ZBA_TOKEN"] = adminToken,
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        using var bot = StartBot(BuildEnv());
        await WaitForPortAsync(panelPort, cts.Token, bot);

        Check("★ 真宿主升级至 v20 且创建 agent_subagents 表与 trg_agent_subagents_no_nesting 触发器",
            DbProbe.Count(dataDir, "PRAGMA user_version;") == 20
            && DbProbe.Count(dataDir, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='agent_subagents';") == 1
            && DbProbe.Count(dataDir, "SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name='trg_agent_subagents_no_nesting';") == 1);

        var root = $"http://127.0.0.1:{panelPort}/zba/v1";
        using var http = new HttpClient();

        // 1. Legacy workspace send mirrors cleanly to unified AgentSession
        var legacySend = await ZbaAsync(http, "POST", root + "/workspace/messages/send", adminToken,
            """{"idempotencyKey":"s173-ws-legacy-1","text":"legacy mirror hello","mode":"chat"}""");
        Check("★ 旧 /zba/v1/workspace/messages/send 保持兼容且双写同步统一会话",
            legacySend.Status == 200
            && DbProbe.Count(dataDir, "SELECT COUNT(*) FROM agent_sessions WHERE scope_kind='workspace_owner';") >= 1
            && DbProbe.Count(dataDir, "SELECT COUNT(*) FROM agent_rollout_entries WHERE content_text LIKE '%legacy mirror hello%';") >= 1);

        // 2. Create workspace session + run prompt + wait rollout
        var create = await ZbaAsync(http, "POST", root + "/agent/sessions", adminToken,
            """{"title":"S173 Console","idempotencyKey":"s173-create-01"}""");
        var sessionId = JsonDocument.Parse(create.Body).RootElement.GetProperty("sessionId").GetString()!;
        Check("★ POST /zba/v1/agent/sessions 创建持久 WorkConsole 会话", create.Status == 200 && !string.IsNullOrEmpty(sessionId));

        var prompt = await ZbaAsync(http, "POST", root + $"/agent/sessions/{sessionId}/prompt", adminToken,
            """{"text":"S173_QUERY_TARGET analyze","idempotencyKey":"s173-prompt-01"}""");
        Check("★ POST /zba/v1/agent/sessions/{id}/prompt 启动执行", prompt.Status == 200);

        await WaitUntilAsync(() =>
            DbProbe.Count(dataDir, $"SELECT COUNT(*) FROM agent_rollout_entries WHERE session_id='{sessionId}' AND kind='assistant_message';") >= 1,
            TimeSpan.FromSeconds(25));

        var rollout = await ZbaAsync(http, "GET", root + $"/agent/sessions/{sessionId}/rollout?limit=50", adminToken);
        Check("★ GET /rollout 返回用户与助手条目",
            rollout.Status == 200 && rollout.Body.Contains("S173_SESSION_RESULT", StringComparison.Ordinal),
            $"status={rollout.Status} body={rollout.Body}");

        var searchOk = await ZbaAsync(http, "POST", root + "/agent/sessions/search", adminToken,
            """{"query":"S173_QUERY_TARGET","scopeKind":"workspace_owner","limit":50}""");
        var searchDenied = await ZbaAsync(http, "POST", root + "/agent/sessions/search", adminToken,
            """{"query":"S173_QUERY_TARGET","scopeKind":"chat_agent","limit":50}""");
        Check("★ POST /search 命中 workspace:owner 并拒绝 chat_agent (403 scope_not_allowed)",
            searchOk.Status == 200 && searchOk.Body.Contains(sessionId, StringComparison.Ordinal)
            && searchDenied.Status == 403 && searchDenied.Body.Contains("scope_not_allowed", StringComparison.Ordinal));

        // 3. Compact & Fork
        var cmp = await ZbaAsync(http, "POST", root + $"/agent/sessions/{sessionId}/compact", adminToken,
            """{"idempotencyKey":"s173-cmp-01"}""");
        var frk = await ZbaAsync(http, "POST", root + $"/agent/sessions/{sessionId}/fork", adminToken,
            """{"title":"S173 Forked","idempotencyKey":"s173-frk-01"}""");
        Check("★ Compact 与 Fork 在真宿主 ZBA 下正常运行",
            cmp.Status == 200 && cmp.Body.Contains("compaction_summary", StringComparison.Ordinal)
            && frk.Status == 200 && frk.Body.Contains("S173 Forked", StringComparison.Ordinal));

        // 4. Phase 1 FullAccess persistence, PATCH approval-mode, default-approval-mode, Fork, & Fail-Closed guards
        var patchFa = await ZbaAsync(http, "PATCH", root + $"/agent/sessions/{sessionId}/approval-mode", adminToken,
            """{"approvalMode":"full_access","idempotencyKey":"s173-fa-01"}""");
        var listAfterFa = await ZbaAsync(http, "GET", root + "/agent/sessions", adminToken);
        var forkFa = await ZbaAsync(http, "POST", root + $"/agent/sessions/{sessionId}/fork", adminToken,
            """{"title":"S173 Forked FullAccess","idempotencyKey":"s173-frk-fa"}""");
        var badModeRes = await ZbaAsync(http, "PATCH", root + $"/agent/sessions/{sessionId}/approval-mode", adminToken,
            """{"approvalMode":"root","idempotencyKey":"s173-fa-bad"}""");
        var setDefFa = await ZbaAsync(http, "PATCH", root + "/agent/sessions/default-approval-mode", adminToken,
            """{"approvalMode":"full_access","idempotencyKey":"s173-def-fa"}""");
        var createInherited = await ZbaAsync(http, "POST", root + "/agent/sessions", adminToken,
            """{"title":"S173 DefaultInherited","idempotencyKey":"s173-create-def"}""");
        var resetDef = await ZbaAsync(http, "PATCH", root + "/agent/sessions/default-approval-mode", adminToken,
            """{"approvalMode":"tool_level","idempotencyKey":"s173-def-tl"}""");
        var badDefRead = await ZbaAsync(http, "PATCH", root + "/agent/sessions/default-approval-mode", "read-invalid-tok",
            """{"approvalMode":"full_access","idempotencyKey":"s173-def-401"}""");

        Check("★ Phase 1 免审批持久化、Fork 继承、默认策略与 Fail-Closed (400/401) 全绿且保持 Schema v20",
            patchFa.Status == 200
            && JsonDocument.Parse(patchFa.Body).RootElement.GetProperty("approvalMode").GetString() == "full_access"
            && listAfterFa.Status == 200
            && listAfterFa.Body.Contains($"\"sessionId\":\"{sessionId}\"", StringComparison.Ordinal)
            && forkFa.Status == 200
            && JsonDocument.Parse(forkFa.Body).RootElement.GetProperty("approvalMode").GetString() == "full_access"
            && badModeRes.Status == 400 && badModeRes.Body.Contains("invalid_approval_mode", StringComparison.Ordinal)
            && setDefFa.Status == 200 && setDefFa.Body.Contains("full_access", StringComparison.Ordinal)
            && createInherited.Status == 200
            && JsonDocument.Parse(createInherited.Body).RootElement.GetProperty("approvalMode").GetString() == "full_access"
            && resetDef.Status == 200 && resetDef.Body.Contains("tool_level", StringComparison.Ordinal)
            && badDefRead.Status == 401
            && DbProbe.Count(dataDir, "PRAGMA user_version;") == 20);
    }

    private static async Task RunPhaseCQueueArchiveAndEventsScenarioAsync()
    {
        Section("S174 Phase C 输入队列编辑/升级/重排 · Archive/Restore · 无正文事件");

        var openAiPort = FreePort(17974);
        var botWsPort = FreePort(13174);
        var panelPort = FreePort(18374);
        const string adminToken = SyntheticZbaAdminToken;
        var dataDir = NewDataDir("s174");

        using var openAi = new MockOpenAi(openAiPort);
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
            ["BOTAGENT_HEALTH_PORT"] = panelPort.ToString(),
            ["BOTAGENT_ZBA_TOKEN"] = adminToken,
        });
        await WaitForPortAsync(panelPort, cts.Token, bot);

        var root = $"http://127.0.0.1:{panelPort}/zba/v1";
        using var http = new HttpClient();

        var create = await ZbaAsync(http, "POST", root + "/agent/sessions", adminToken,
            """{"title":"S174 Queue","idempotencyKey":"s174-create-01"}""");
        var sid = JsonDocument.Parse(create.Body).RootElement.GetProperty("sessionId").GetString()!;

        var q1 = await ZbaAsync(http, "POST", root + $"/agent/sessions/{sid}/inputs", adminToken,
            """{"kind":"followup","text":"S174_PRIVATE_QUEUE_FIRST","idempotencyKey":"s174-queue-1"}""");
        var q2 = await ZbaAsync(http, "POST", root + $"/agent/sessions/{sid}/inputs", adminToken,
            """{"kind":"followup","text":"S174_PRIVATE_QUEUE_SECOND","idempotencyKey":"s174-queue-2"}""");
        var in1 = JsonDocument.Parse(q1.Body).RootElement.GetProperty("inputId").GetString()!;
        var in2 = JsonDocument.Parse(q2.Body).RootElement.GetProperty("inputId").GetString()!;

        var patch = await ZbaAsync(http, "PATCH", root + $"/agent/sessions/{sid}/inputs/{in2}", adminToken,
            """{"text":"S174_EDITED_STEER","promoteToSteer":true,"idempotencyKey":"s174-patch-01"}""");
        var reorder = await ZbaAsync(http, "POST", root + $"/agent/sessions/{sid}/inputs/reorder", adminToken,
            JsonSerializer.Serialize(new { orderedInputIds = new[] { in2, in1 }, idempotencyKey = "s174-reorder-01" }));
        using var delReq = new HttpRequestMessage(HttpMethod.Delete, root + $"/agent/sessions/{sid}/inputs/{in1}");
        delReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", adminToken);
        delReq.Headers.TryAddWithoutValidation("Idempotency-Key", "s174-del-01");
        using var del = await http.SendAsync(delReq, cts.Token);
        Check("★ 队列 FollowUp 编辑/升级 Steer、重排与取消全部成功",
            patch.Status == 200 && patch.Body.Contains("S174_EDITED_STEER")
            && reorder.Status == 200 && (int)del.StatusCode == 200);

        var arc = await ZbaAsync(http, "POST", root + $"/agent/sessions/{sid}/archive", adminToken,
            """{"idempotencyKey":"s174-arc-01"}""");
        var rejectedWhileArchived = await ZbaAsync(http, "POST", root + $"/agent/sessions/{sid}/prompt", adminToken,
            """{"text":"should reject","idempotencyKey":"s174-arc-prompt"}""");
        var rst = await ZbaAsync(http, "POST", root + $"/agent/sessions/{sid}/restore", adminToken,
            """{"idempotencyKey":"s174-rst-01"}""");
        Check("★ Archive 拦截后续 Prompt (409 session_archived)，Restore 后恢复 Active",
            arc.Status == 200 && rejectedWhileArchived.Status == 409 && rst.Status == 200);

        var ev = await ZbaAsync(http, "GET", root + "/events?after=0&limit=100", adminToken);
        Check("★ ZBA 事件流包含形状事件且零泄漏输入队列正文",
            ev.Status == 200 && ev.Body.Contains("agent.queue.changed") && ev.Body.Contains("agent.session.updated")
            && !ev.Body.Contains("S174_PRIVATE_QUEUE_FIRST") && !ev.Body.Contains("S174_EDITED_STEER"));
    }

    private static async Task RunPhaseCSubagentSpawnControlAndRestartScenarioAsync()
    {
        Section("S175 Phase C 1 层异步子代理派生/控制 · DB 禁套娃 · 重启收敛");

        var openAiPort = FreePort(17975);
        var botWsPort = FreePort(13175);
        var panelPort = FreePort(18375);
        const string adminToken = SyntheticZbaAdminToken;
        var dataDir = NewDataDir("s175");

        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();
        openAi.RawMessageSelector = payload =>
        {
            var sys = payload?["messages"]?[0]?["content"]?.GetValue<string>() ?? string.Empty;
            var msgCount = payload?["messages"]?.AsArray().Count ?? 0;
            if (sys.Contains("异步子代理", StringComparison.Ordinal))
            {
                return new JsonObject { ["role"] = "assistant", ["content"] = "S175_CHILD_DONE" };
            }
            if (msgCount <= 3)
            {
                return new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = null,
                    ["tool_calls"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["id"] = "call_spawn_s175",
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = "spawn_agent",
                                ["arguments"] = """{"title":"S175 SubWorker","prompt":"Analyze workspace files","inherit_context":true}"""
                            }
                        }
                    }
                };
            }
            return new JsonObject { ["role"] = "assistant", ["content"] = "S175_PARENT_DONE" };
        };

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
        string rootId;
        using (var bot = StartBot(BuildEnv()))
        {
            await WaitForPortAsync(panelPort, cts.Token, bot);
            var root = $"http://127.0.0.1:{panelPort}/zba/v1";
            using var http = new HttpClient();

            var create = await ZbaAsync(http, "POST", root + "/agent/sessions", adminToken,
                """{"title":"S175 Root","approvalMode":"full_access","idempotencyKey":"s175-create-01"}""");
            rootId = JsonDocument.Parse(create.Body).RootElement.GetProperty("sessionId").GetString()!;

            var p = await ZbaAsync(http, "POST", root + $"/agent/sessions/{rootId}/prompt", adminToken,
                """{"text":"Delegate subagent now","idempotencyKey":"s175-prompt-01"}""");
            Check("★ S175 根会话已接收委派任务", p.Status == 200);

            await WaitUntilAsync(() =>
                DbProbe.Count(dataDir, $"SELECT COUNT(*) FROM agent_subagents WHERE parent_session_id='{rootId}' AND state='completed';") >= 1,
                TimeSpan.FromSeconds(25));

            var subs = await ZbaAsync(http, "GET", root + $"/agent/sessions/{rootId}/subagents", adminToken);
            var subItem = JsonDocument.Parse(subs.Body).RootElement.GetProperty("items")[0];
            var childId = subItem.GetProperty("childSessionId").GetString()!;
            Check("★ GET /subagents 返回已完成 1 层子代理记录且准确报告 full_access 权限模式",
                subs.Status == 200
                && subs.Body.Contains("S175 SubWorker", StringComparison.Ordinal)
                && subItem.GetProperty("approvalMode").GetString() == "full_access");

            // Round1 P1-2: direct PATCH on subagent MUST return 403 scope_not_allowed (never 500 or 200)
            var subPatchFa = await ZbaAsync(http, "PATCH", root + $"/agent/sessions/{childId}/approval-mode", adminToken,
                """{"approvalMode":"full_access","idempotencyKey":"s175-sub-patch-fa"}""");
            var subPatchTl = await ZbaAsync(http, "PATCH", root + $"/agent/sessions/{childId}/approval-mode", adminToken,
                """{"approvalMode":"tool_level","idempotencyKey":"s175-sub-patch-tl"}""");
            Check("★ 真宿主 PATCH /agent/sessions/{subId}/approval-mode 严格返回 403 scope_not_allowed",
                subPatchFa.Status == 403 && subPatchFa.Body.Contains("scope_not_allowed", StringComparison.Ordinal)
                && subPatchTl.Status == 403 && subPatchTl.Body.Contains("scope_not_allowed", StringComparison.Ordinal),
                $"fa={subPatchFa.Status}:{subPatchFa.Body} tl={subPatchTl.Status}:{subPatchTl.Body}");

            // Round1 P1-1 & P2-1: reverting parent to tool_level cascades to child AND enforces 409 idempotency fingerprint
            var revertParent = await ZbaAsync(http, "PATCH", root + $"/agent/sessions/{rootId}/approval-mode", adminToken,
                """{"approvalMode":"tool_level","idempotencyKey":"s175-parent-revert"}""");
            var subsAfterRevert = await ZbaAsync(http, "GET", root + $"/agent/sessions/{rootId}/subagents", adminToken);
            var subModeAfterRevert = JsonDocument.Parse(subsAfterRevert.Body).RootElement.GetProperty("items")[0]
                .GetProperty("approvalMode").GetString();
            var conflictIdemp = await ZbaAsync(http, "PATCH", root + $"/agent/sessions/{rootId}/approval-mode", adminToken,
                """{"approvalMode":"full_access","idempotencyKey":"s175-parent-revert"}""");
            Check("★ 真宿主父会话切回 tool_level 级联收回子代理权限，且幂等键参数冲突返回 409 idempotency_conflict",
                revertParent.Status == 200
                && subsAfterRevert.Status == 200
                && subModeAfterRevert == "tool_level"
                && conflictIdemp.Status == 409
                && conflictIdemp.Body.Contains("idempotency_conflict", StringComparison.Ordinal),
                $"revert={revertParent.Status} subMode={subModeAfterRevert} conflict={conflictIdemp.Status}:{conflictIdemp.Body}");

            var arcChild = await ZbaAsync(http, "POST", root + $"/agent/sessions/{rootId}/subagents/{childId}/control", adminToken,
                """{"action":"archive","idempotencyKey":"s175-sub-arc"}""");
            Check("★ POST /subagents/{childId}/control archive 成功", arcChild.Status == 200);
        }

        // Insert a running subagent row + trigger nesting check, then restart host to verify reconciliation
        var dbPath = Path.Combine(dataDir, "data", "botagent.db");
        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                INSERT INTO agent_sessions(session_id, scope_kind, scope_key, parent_session_id, created_unix, updated_unix, last_activity_unix)
                VALUES('s175-inflight-1', 'subagent', 'workspace:owner', '{rootId}', 1, 1, 1);
                INSERT INTO agent_sessions(session_id, scope_kind, scope_key, parent_session_id, created_unix, updated_unix, last_activity_unix)
                VALUES('s175-inflight-2', 'subagent', 'workspace:owner', '{rootId}', 1, 1, 1);
                INSERT INTO agent_sessions(session_id, scope_kind, scope_key, parent_session_id, created_unix, updated_unix, last_activity_unix)
                VALUES('s175-grandchild', 'subagent', 'workspace:owner', 's175-inflight-1', 1, 1, 1);
                INSERT INTO agent_subagents(child_session_id, parent_session_id, root_scope_kind, root_scope_key, title, state, created_unix, updated_unix)
                VALUES('s175-inflight-1', '{rootId}', 'workspace_owner', 'workspace:owner', 'RunRow', 'running', 1, 1);
                INSERT INTO agent_subagents(child_session_id, parent_session_id, root_scope_kind, root_scope_key, title, state, created_unix, updated_unix)
                VALUES('s175-inflight-2', '{rootId}', 'workspace_owner', 'workspace:owner', 'WaitRow', 'waiting_approval', 1, 1);
                """;
            cmd.ExecuteNonQuery();

            bool dbRejectedNest = false;
            try
            {
                cmd.CommandText = """
                    INSERT INTO agent_subagents(child_session_id, parent_session_id, root_scope_kind, root_scope_key, title, state, created_unix, updated_unix)
                    VALUES('s175-grandchild', 's175-inflight-1', 'workspace_owner', 'workspace:owner', 'BadNest', 'running', 1, 1);
                    """;
                cmd.ExecuteNonQuery();
            }
            catch (SqliteException ex) when (ex.Message.Contains("subagent_nesting_forbidden", StringComparison.Ordinal))
            {
                dbRejectedNest = true;
            }
            Check("★ 真实宿主数据库 trg_agent_subagents_no_nesting 拦截 2 层嵌套", dbRejectedNest);
        }

        using var botRestarted = StartBot(BuildEnv());
        await WaitForPortAsync(panelPort, cts.Token, botRestarted);

        Check("★ 重启对账收敛 agent_subagents 在途状态 (running->failed, waiting_approval->stopped)",
            DbProbe.Count(dataDir, "SELECT COUNT(*) FROM agent_subagents WHERE child_session_id='s175-inflight-1' AND state='failed';") == 1
            && DbProbe.Count(dataDir, "SELECT COUNT(*) FROM agent_subagents WHERE child_session_id='s175-inflight-2' AND state='stopped';") == 1);
    }
}
