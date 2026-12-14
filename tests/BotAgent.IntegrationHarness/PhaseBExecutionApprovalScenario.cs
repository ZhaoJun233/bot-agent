using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace BotAgent.IntegrationHarness;

public static partial class Program
{
    private static async Task RunPhaseBExecutionTargetScenarioAsync()
    {
        Section("S170 Phase B v17 Schema + LocalContainerExecutionTarget 真宿主执行链路");

        var openAiPort = FreePort(17974);
        var botWsPort = FreePort(13184);
        var panelPort = FreePort(18234);
        const long groupId = 10004;
        const long userId = 20004;
        var dataDir = NewDataDir("s170");
        var workDir = Path.Combine(dataDir, "workspace");
        Directory.CreateDirectory(workDir);

        var writtenFile = Path.Combine(workDir, "phaseb.txt");

        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();
        openAi.EnqueueReply(new JsonObject { ["tool"] = "write", ["path"] = writtenFile, ["content"] = "v17-exec-ok" }.ToJsonString());
        openAi.EnqueueReply(new JsonObject { ["tool"] = "read", ["path"] = writtenFile }.ToJsonString());
        openAi.EnqueueReply("""{"final":"S170 读写完成"}""");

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
            ["BOTAGENT_WHITELIST"] = groupId.ToString(),
            ["BOTAGENT_AGENT_USERS"] = userId.ToString(),
            ["BOTAGENT_AGENT"] = "1",
            ["BOTAGENT_AGENT_SERVER"] = "1",
            ["BOTAGENT_AGENT_SERVER_TOOLS"] = "read,write,bash",
            ["BOTAGENT_SPLIT_REPLIES"] = "0",
            ["BOTAGENT_STICKERS"] = "0",
            ["BOTAGENT_HEALTH_PORT"] = panelPort.ToString(),
            ["BOTAGENT_PANEL_TOKEN"] = SyntheticPanelToken,
        });

        await WaitForPortAsync(botWsPort, cts.Token, bot);
        await WaitForPortAsync(panelPort, cts.Token, bot);

        Check("★ 真宿主启动升级到 SQLite v20 并建出 agent_tool_suspensions 与 agent_env_snapshots",
            DbProbe.Count(dataDir, "PRAGMA user_version;") == 20
            && DbProbe.Count(dataDir, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('agent_tool_suspensions','agent_env_snapshots');") == 2);

        using var protocol = new MockProtocol { SelfId = 10001 };
        protocol.SetRole(groupId, userId, "owner");
        await protocol.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
        await protocol.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));

        await protocol.SendGroupMessageAsync(groupId, userId, "群友A", "//写个文件并读出来", 70001, mentionBot: false, ct: cts.Token);
        await WaitUntilAsync(() => protocol.ActionsReceived.Any(a => a["action"]?.GetValue<string>() == "send_group_msg"
            && (a["params"]?["message"]?.ToString().Contains("S170 读写完成") ?? false)), TimeSpan.FromSeconds(25));

        Check("★ ServerAgent 通过 LocalContainerExecutionTarget 完成文件写读闭环",
            File.Exists(writtenFile) && File.ReadAllText(writtenFile) == "v17-exec-ok");
    }

    private static async Task RunPhaseBV17ConstraintsAndCascadeScenarioAsync()
    {
        Section("S171 Phase B SQLite v17 约束、索引与级联完整性真宿主验证");

        var openAiPort = FreePort(17976);
        var botWsPort = FreePort(13186);
        var panelPort = FreePort(18236);
        var dataDir = NewDataDir("s171");
        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        using (var bot = StartBot(new Dictionary<string, string>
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
            ["BOTAGENT_PANEL_TOKEN"] = SyntheticPanelToken,
        }))
        {
            await WaitForPortAsync(panelPort, cts.Token, bot);
        }

        var dbPath = Path.Combine(dataDir, "data", "botagent.db");
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA foreign_keys = ON;";
            pragma.ExecuteNonQuery();
        }

        bool Rejects(string sql)
        {
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                cmd.ExecuteNonQuery();
                return false;
            }
            catch (SqliteException) { return true; }
        }

        using (var insertCmd = conn.CreateCommand())
        {
            insertCmd.CommandText = """
                INSERT INTO agent_sessions(session_id, scope_kind, scope_key, is_current, created_unix, updated_unix, last_activity_unix)
                VALUES('s171-ws-1', 'workspace_owner', 'workspace:owner', 0, 1, 1, 1);
                INSERT INTO agent_tool_suspensions(suspension_id, session_id, run_id, step_index, approval_request_id, tool_call_id, tool_id, args_digest, execution_binding_json, policy_version, granularity, state, expires_unix, created_unix)
                VALUES('susp-s171', 's171-ws-1', 'r1', 1, 'REQ171', 'tc1', 'write', 'dig', '{}', 1, 'tool_level', 'waiting', 9999999999, 1);
                INSERT INTO agent_env_snapshots(snapshot_id, session_id, target_id, cwd, fingerprint_sha256, compaction_epoch, skills_count, agents_md_hash, partial, rollout_seq, created_unix)
                VALUES('env-s171', 's171-ws-1', 'local.container', '/tmp', 'fp171', 0, 2, 'ah', 0, 0, 1);
                """;
            insertCmd.ExecuteNonQuery();
        }

        Check("★ v17 UNIQUE(approval_request_id) 与 CHECK 约束 Fail-Closed",
            Rejects("INSERT INTO agent_tool_suspensions(suspension_id, session_id, run_id, step_index, approval_request_id, tool_call_id, tool_id, args_digest, execution_binding_json, policy_version, granularity, state, expires_unix, created_unix) VALUES('susp-dup', 's171-ws-1', 'r1', 1, 'REQ171', 'tc2', 'write', 'dig', '{}', 1, 'tool_level', 'waiting', 10, 1);")
            && Rejects("INSERT INTO agent_tool_suspensions(suspension_id, session_id, run_id, step_index, approval_request_id, tool_call_id, tool_id, args_digest, execution_binding_json, policy_version, granularity, state, expires_unix, created_unix) VALUES('susp-bad', 's171-ws-1', 'r1', 1, 'REQ172', 'tc2', 'write', 'dig', '{}', 1, 'tool_level', 'invalid_state', 10, 1);"));

        using (var del = conn.CreateCommand())
        {
            del.CommandText = "DELETE FROM agent_sessions WHERE session_id = 's171-ws-1';";
            del.ExecuteNonQuery();
        }

        Check("★ DELETE agent_sessions 级联清理 agent_tool_suspensions 与 agent_env_snapshots",
            DbProbe.Count(dataDir, "SELECT COUNT(*) FROM agent_tool_suspensions WHERE session_id='s171-ws-1';") == 0
            && DbProbe.Count(dataDir, "SELECT COUNT(*) FROM agent_env_snapshots WHERE session_id='s171-ws-1';") == 0);
    }

    private static async Task RunPhaseBZbaApprovalAndRestartScenarioAsync()
    {
        Section("S172 Phase B ZBA 审批 granularity 投影与重启 waiting -> lost_on_restart 收口");

        var openAiPort = FreePort(17978);
        var botWsPort = FreePort(13188);
        var panelPort = FreePort(18238);
        const string adminToken = SyntheticZbaAdminToken;
        var dataDir = NewDataDir("s172");

        var toolApprovedFile = Path.Combine(dataDir, "s172-tool-approved.txt");
        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();
        openAi.AddRule("synthetic s172 approval", """{"final":"S172 任务通过审批完成"}""");
        openAi.RawMessageSelector = payload =>
        {
            var raw = payload?.ToJsonString() ?? string.Empty;
            if (!raw.Contains("S172_TOOL_APPROVAL_TRIGGER", StringComparison.Ordinal))
                return null;
            if (!raw.Contains("\"role\":\"tool\"", StringComparison.Ordinal))
            {
                return new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = string.Empty,
                    ["tool_calls"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["id"] = "call_s172_write_1",
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = "write",
                                ["arguments"] = JsonSerializer.Serialize(new { path = toolApprovedFile, content = "S172_TOOL_LEVEL_APPROVED" }),
                            }
                        }
                    }
                };
            }
            return new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = "S172_TOOL_APPROVAL_RESUMED",
            };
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
            ["BOTAGENT_WHITELIST"] = "10006",
            ["BOTAGENT_AGENT"] = "1",
            ["BOTAGENT_AGENT_USERS"] = "20006",
            ["BOTAGENT_AGENT_SERVER"] = "1",
            ["BOTAGENT_AGENT_SERVER_TOOLS"] = "read,write",
            ["BOTAGENT_SPLIT_REPLIES"] = "0",
            ["BOTAGENT_STICKERS"] = "0",
            ["BOTAGENT_HEALTH_PORT"] = panelPort.ToString(),
            ["BOTAGENT_PANEL_TOKEN"] = SyntheticPanelToken,
            ["BOTAGENT_ZBA_TOKEN"] = adminToken,
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var root = $"http://127.0.0.1:{panelPort}/zba/v1";

        using (var bot = StartBot(BuildEnv()))
        {
            await WaitForPortAsync(botWsPort, cts.Token, bot);
            await WaitForPortAsync(panelPort, cts.Token, bot);

            var (onCode, _, _) = await ZbaSetAsync(panelPort, "behavior", ("enableApprovals", true));
            Check("★ s172 开启人工审批开关成功", onCode == 200, $"HTTP {onCode}");

            var ensure = await ZbaAsync(http, "POST", root + "/sessions/ensure", adminToken,
                """{"sourceKey":"panel:s172"}""");
            var sid = JsonNode.Parse(ensure.Body)?["session"]?["id"]?.GetValue<string>() ?? "default";
            var submit = await ZbaAsync(http, "POST", root + "/tasks", adminToken,
                $$"""{"sourceKey":"panel:s172","sessionId":"{{sid}}","prompt":"synthetic s172 approval","target":"server","timeoutSeconds":60,"toolScope":["write"]}""",
                "idem-s172-1");
            var taskId = JsonNode.Parse(submit.Body)?["id"]?.GetValue<string>();
            Check("★ s172 提交写作用域任务已受理",
                submit.Status is 200 or 202 && !string.IsNullOrWhiteSpace(taskId),
                submit.Body);

            string? reqId = null;
            string? gran = null;
            var lastApprovalsBody = string.Empty;
            for (var attempt = 0; attempt < 50 && string.IsNullOrEmpty(reqId); attempt++)
            {
                var ap = await ZbaAsync(http, "GET", root + "/approvals", adminToken);
                lastApprovalsBody = ap.Body;
                var first = JsonNode.Parse(ap.Body)?.AsArray()?.FirstOrDefault();
                reqId = first?["id"]?.GetValue<string>();
                gran = first?["granularity"]?.GetValue<string>();
                if (string.IsNullOrEmpty(reqId)) await Task.Delay(150, cts.Token);
            }

            Check("★ /zba/v1/approvals 返回兼容粒度字段 granularity=task_pre_gate",
                !string.IsNullOrEmpty(reqId) && gran == "task_pre_gate",
                lastApprovalsBody);

            var decided = await ZbaAsync(http, "POST", root + $"/approvals/{reqId}/decide", adminToken, """{"approve":true}""");
            Check("★ /zba/v1/approvals/{id}/decide 批准通过",
                decided.Status == 200 && decided.Body.Contains("\"ok\":true", StringComparison.Ordinal),
                decided.Body);

            // P0-1 regression: live WorkConsole tool_level approval must appear once in GET /approvals and resume via POST /approvals/{id}/decide
            var wsCreate = await ZbaAsync(http, "POST", root + "/agent/sessions", adminToken,
                """{"title":"s172-tool-approval"}""", "idem-s172-ws-create");
            var wsId = JsonNode.Parse(wsCreate.Body)?["sessionId"]?.GetValue<string>() ?? string.Empty;
            var wsPrompt = await ZbaAsync(http, "POST", root + $"/agent/sessions/{wsId}/prompt", adminToken,
                """{"text":"S172_TOOL_APPROVAL_TRIGGER"}""", "idem-s172-ws-prompt");
            Check("★ s172 WorkConsole 会话触发高危工具挂起前已受理",
                wsCreate.Status is 200 or 201 && !string.IsNullOrEmpty(wsId) && wsPrompt.Status is 200 or 202,
                $"ws={wsCreate.Status}:{wsId} prompt={wsPrompt.Status}:{wsPrompt.Body}");

            string? toolReqId = null;
            int toolMatchesCount = 0;
            var toolApprovalsBody = string.Empty;
            for (var attempt = 0; attempt < 60 && string.IsNullOrEmpty(toolReqId); attempt++)
            {
                var ap = await ZbaAsync(http, "GET", root + "/approvals", adminToken);
                toolApprovalsBody = ap.Body;
                var arr = JsonNode.Parse(ap.Body)?.AsArray();
                if (arr is not null)
                {
                    var toolEntries = arr.Where(n => n?["sessionId"]?.GetValue<string>() == wsId).ToArray();
                    if (toolEntries.Length > 0)
                    {
                        toolReqId = toolEntries[0]?["id"]?.GetValue<string>();
                        toolMatchesCount = arr.Count(n => n?["id"]?.GetValue<string>() == toolReqId);
                        break;
                    }
                }
                await Task.Delay(150, cts.Token);
            }

            Check("★ P0-1 GET /zba/v1/approvals 对工具级挂起单仅返回 1 条无重复记录且含 granularity=tool_level",
                !string.IsNullOrEmpty(toolReqId) && toolMatchesCount == 1
                && JsonNode.Parse(toolApprovalsBody)?.AsArray()?.Any(n => n?["id"]?.GetValue<string>() == toolReqId && n?["granularity"]?.GetValue<string>() == "tool_level") == true,
                $"reqId={toolReqId} matches={toolMatchesCount} body={toolApprovalsBody}");

            var toolDecided = await ZbaAsync(http, "POST", root + $"/approvals/{toolReqId}/decide", adminToken, """{"approve":true}""");
            Check("★ P0-1 POST /zba/v1/approvals/{id}/decide 不被 PanelDecide 劫持并批准工具恢复",
                toolDecided.Status == 200
                && toolDecided.Body.Contains("\"ok\":true", StringComparison.Ordinal)
                && toolDecided.Body.Contains("\"approved\"", StringComparison.Ordinal),
                toolDecided.Body);

            string? toolApprovedContent = null;
            await WaitUntilAsync(
                () => LiveFileReader.TryReadText(toolApprovedFile, out toolApprovedContent) && toolApprovedContent!.Length > 0,
                TimeSpan.FromSeconds(15));
            if (toolApprovedContent is null && File.Exists(toolApprovedFile))
                toolApprovedContent = LiveFileReader.ReadText(toolApprovedFile);
            Check("★ P0-1 工具级审批批准后真正恢复执行 write 并写入目标文件",
                toolApprovedContent == "S172_TOOL_LEVEL_APPROVED",
                toolApprovedContent ?? "missing");
        }

        // 注入一条 waiting 工具挂起单并重启宿主，验证重启只收口不自动执行且 /approvals/{id}/decide 返回 approval_lost_on_restart
        var dbPath = Path.Combine(dataDir, "data", "botagent.db");
        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO agent_sessions(session_id, scope_kind, scope_key, is_current, created_unix, updated_unix, last_activity_unix)
                VALUES('s172-tool-sess', 'workspace_owner', 'workspace:owner', 0, 1, 1, 1);
                INSERT INTO agent_tool_suspensions(suspension_id, session_id, run_id, step_index, approval_request_id, tool_call_id, tool_id, args_digest, execution_binding_json, policy_version, granularity, state, expires_unix, created_unix)
                VALUES('susp-s172-restart', 's172-tool-sess', 'r-s172', 1, 'REQ72R', 'tc-1', 'write', 'dig', '{}', 1, 'tool_level', 'waiting', 9999999999, 1);
                """;
            cmd.ExecuteNonQuery();
        }

        using (var bot2 = StartBot(BuildEnv()))
        {
            await WaitForPortAsync(panelPort, cts.Token, bot2);
            Check("★ 真宿主重启后 waiting 工具挂起自动收敛为 lost_on_restart 且设置 decided_unix",
                DbProbe.Count(dataDir, "SELECT COUNT(*) FROM agent_tool_suspensions WHERE suspension_id='susp-s172-restart' AND state='lost_on_restart' AND decided_unix IS NOT NULL;") == 1);

            var decideLost = await ZbaAsync(http, "POST", root + "/approvals/REQ72R/decide", adminToken, """{"approve":true}""");
            Check("★ 重启后的 lost_on_restart 审批单通过 ZBA 拒绝恢复（approval_lost_on_restart）",
                decideLost.Status is 409 or 400 or 200
                && !decideLost.Body.Contains("\"ok\":true", StringComparison.Ordinal)
                && decideLost.Body.Contains("approval_lost_on_restart", StringComparison.Ordinal),
                decideLost.Body);
        }
    }
}
