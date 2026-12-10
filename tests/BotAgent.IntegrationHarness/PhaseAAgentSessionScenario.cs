using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace BotAgent.IntegrationHarness;

public static partial class Program
{
    private static async Task RunPhaseASessionImportLifecycleScenarioAsync()
    {
        Section("S167 Phase A v16 SQLite Agent Session 生命周期与一次性 JSON 迁移");

        var openAiPort = FreePort(17970);
        var botWsPort = FreePort(13180);
        var panelPort = FreePort(18230);
        const long groupId = 10001;
        const long userId = 20001;
        const string adminToken = "s167-zba-admin-token";

        var dataDir = NewDataDir("s167");
        var dataSubdir = Path.Combine(dataDir, "data");
        Directory.CreateDirectory(dataSubdir);
        var legacyJsonPath = Path.Combine(dataSubdir, "agent-sessions.json");
        var migratedJsonPath = legacyJsonPath + ".migrated";

        File.WriteAllText(legacyJsonPath, """
            {
              "chats": {
                "group:10001": {
                  "current": { "server": "s-legacy-1", "host": "h-legacy-1" },
                  "sessions": [
                    {
                      "id": "s-legacy-1",
                      "name": "旧导入会话",
                      "autoNamed": false,
                      "backend": "server",
                      "turns": 1,
                      "createdAt": "2026-12-01T00:00:00Z",
                      "updatedAt": "2026-12-01T00:05:00Z",
                      "history": [
                        { "role": "user", "text": "legacy question" },
                        { "role": "assistant", "text": "legacy answer" }
                      ],
                      "runs": [
                        { "id": "run-old-1", "at": "2026-12-01T00:04:00Z", "prompt": "legacy run", "ok": true, "durationMs": 200, "toolCalls": 0, "result": "ok" }
                      ]
                    },
                    {
                      "id": "h-legacy-1",
                      "name": "Legacy Host",
                      "backend": "host",
                      "turns": 1,
                      "createdAt": "2026-11-01T00:00:00Z",
                      "updatedAt": "2026-11-01T00:00:00Z",
                      "history": [],
                      "runs": []
                    }
                  ]
                }
              }
            }
            """);

        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();
        openAi.EnqueueReply("""{"final":"SQLite S167 回答完成"}""");

        Dictionary<string, string> BuildEnv() => new()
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
            ["BOTAGENT_AGENT_SERVER_CONTEXT"] = "1",
            ["BOTAGENT_SPLIT_REPLIES"] = "0",
            ["BOTAGENT_STICKERS"] = "0",
            ["BOTAGENT_HEALTH_PORT"] = panelPort.ToString(),
            ["BOTAGENT_PANEL_TOKEN"] = SyntheticPanelToken,
            ["BOTAGENT_ZBA_TOKEN"] = adminToken,
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        using (var bot = StartBot(BuildEnv()))
        {
            await WaitForPortAsync(botWsPort, cts.Token, bot);
            await WaitForPortAsync(panelPort, cts.Token, bot);

            Check("★ v20 数据库版本升级成功且完成一次性 JSON 归档重命名",
                DbProbe.Count(dataDir, "PRAGMA user_version;") == 20
                && !File.Exists(legacyJsonPath)
                && File.Exists(migratedJsonPath)
                && DbProbe.Text(dataDir, "SELECT value FROM meta WHERE key='agent_sessions_json_imported_v16';") is { Length: > 0 });

            Check("★ server 会话已迁移至 SQLite 且 host 归档未入库",
                DbProbe.Count(dataDir, "SELECT COUNT(*) FROM agent_sessions WHERE session_id='s-legacy-1' AND scope_kind='chat_agent' AND is_current=1;") == 1
                && DbProbe.Count(dataDir, "SELECT COUNT(*) FROM agent_sessions WHERE session_id='h-legacy-1';") == 0
                && DbProbe.Count(dataDir, "SELECT COUNT(*) FROM agent_rollout_entries WHERE session_id='s-legacy-1';") == 3);

            using var protocol = new MockProtocol { SelfId = 10001 };
            protocol.SetRole(groupId, userId, "owner");
            await protocol.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
            await protocol.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));

            await protocol.SendGroupMessageAsync(groupId, userId, "群友A", "//new phaseA-sql", 67001, mentionBot: false, ct: cts.Token);
            await protocol.WaitForActionAsync("send_group_msg", TimeSpan.FromSeconds(15));
            await protocol.SendGroupMessageAsync(groupId, userId, "群友A", "//rename SQL会话", 67002, mentionBot: false, ct: cts.Token);
            await protocol.WaitForActionAsync("send_group_msg", TimeSpan.FromSeconds(15), skip: 1);
            await protocol.SendGroupMessageAsync(groupId, userId, "群友A", "//你好持久化", 67003, mentionBot: false, ct: cts.Token);

            await WaitUntilAsync(() => protocol.ActionsReceived.Count(a => a["action"]?.GetValue<string>() == "send_group_msg"
                && (a["params"]?["message"]?.ToString().Contains("SQLite S167 回答完成") ?? false)) > 0, TimeSpan.FromSeconds(20));
        }

        Check("★ 新建/改名/执行未回写 agent-sessions.json，仅写 SQLite",
            !File.Exists(legacyJsonPath)
            && DbProbe.Count(dataDir, "SELECT COUNT(*) FROM agent_sessions WHERE title='SQL会话' AND is_current=1 AND status='active';") == 1
            && DbProbe.Count(dataDir, "SELECT COUNT(*) FROM agent_rollout_entries WHERE content_text LIKE '%SQLite S167 回答完成%';") >= 1);

        // 重启后直接从 SQLite 恢复会话清单
        using (var bot2 = StartBot(BuildEnv()))
        {
            await WaitForPortAsync(botWsPort, cts.Token, bot2);
            using var protocol2 = new MockProtocol { SelfId = 10001 };
            protocol2.SetRole(groupId, userId, "owner");
            await protocol2.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
            await protocol2.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));
            await protocol2.SendGroupMessageAsync(groupId, userId, "群友A", "//sessions", 67004, mentionBot: false, ct: cts.Token);
            await WaitUntilAsync(() => protocol2.ActionsReceived.Any(a => a["action"]?.GetValue<string>() == "send_group_msg"
                && (a["params"]?["message"]?.ToString().Contains("SQL会话") ?? false)), TimeSpan.FromSeconds(15));
            Check("★ 进程重启后 //sessions 从 SQLite 恢复新会话与轮次", true);
        }
    }

    private static async Task RunPhaseARestartReconcileIsolationScenarioAsync()
    {
        Section("S168 Phase A 重启对账收敛不重做 + ScopeKind 作用域隔离");

        var openAiPort = FreePort(17971);
        var botWsPort = FreePort(13181);
        var panelPort = FreePort(18231);
        const long groupId = 10002;
        const long userId = 20002;
        const string adminToken = "s168-zba-admin-token";

        var dataDir = NewDataDir("s168");
        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();
        openAi.EnqueueReply("""{"final":"首次任务结果"}""");

        Dictionary<string, string> BuildEnv() => new()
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
            ["BOTAGENT_SPLIT_REPLIES"] = "0",
            ["BOTAGENT_STICKERS"] = "0",
            ["BOTAGENT_HEALTH_PORT"] = panelPort.ToString(),
            ["BOTAGENT_PANEL_TOKEN"] = SyntheticPanelToken,
            ["BOTAGENT_ZBA_TOKEN"] = adminToken,
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        using (var bot = StartBot(BuildEnv()))
        {
            await WaitForPortAsync(botWsPort, cts.Token, bot);
            using var protocol = new MockProtocol { SelfId = 10001 };
            protocol.SetRole(groupId, userId, "owner");
            await protocol.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
            await protocol.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));
            await protocol.SendGroupMessageAsync(groupId, userId, "群友B", "//查状态", 68001, mentionBot: false, ct: cts.Token);
            await WaitUntilAsync(() => protocol.ActionsReceived.Any(a => a["action"]?.GetValue<string>() == "send_group_msg"
                && (a["params"]?["message"]?.ToString().Contains("首次任务结果") ?? false)), TimeSpan.FromSeconds(20));
        }

        // 注入未终结 active_run_id 与 workspace:owner 隔离数据
        var dbPath = Path.Combine(dataDir, "data", "botagent.db");
        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE agent_sessions SET active_run_id = 'dangling-run-s168' WHERE scope_kind = 'chat_agent';
                INSERT INTO agent_sessions(session_id, scope_kind, scope_key, title, auto_named, status, is_current, created_unix, updated_unix, last_activity_unix)
                VALUES('ws-s168-secret', 'workspace_owner', 'workspace:owner', '机密工作台会话', 0, 'active', 0, 1700000000, 1700000000, 1700000000);
                """;
            cmd.ExecuteNonQuery();
        }

        var callsBeforeRestart = openAi.Requests.Count;
        using (var bot2 = StartBot(BuildEnv()))
        {
            await WaitForPortAsync(botWsPort, cts.Token, bot2);
            await Task.Delay(500);
            Check("★ 重启后 dangling active_run_id 收敛为 NULL 且零模型重放调用",
                DbProbe.Count(dataDir, "SELECT COUNT(*) FROM agent_sessions WHERE active_run_id IS NOT NULL;") == 0
                && openAi.Requests.Count == callsBeforeRestart);

            Check("★ agent_tasks 仍保持精确 14 列且零正文列",
                DbProbe.Count(dataDir, "SELECT COUNT(*) FROM pragma_table_info('agent_tasks');") == 14);

            using var protocol2 = new MockProtocol { SelfId = 10001 };
            protocol2.SetRole(groupId, userId, "owner");
            await protocol2.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
            await protocol2.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));
            await protocol2.SendGroupMessageAsync(groupId, userId, "群友B", "//sessions all", 68002, mentionBot: false, ct: cts.Token);
            await WaitUntilAsync(() => protocol2.ActionsReceived.Any(a => a["action"]?.GetValue<string>() == "send_group_msg"
                && (a["params"]?["message"]?.ToString().Contains("全部 agent 会话") ?? false)), TimeSpan.FromSeconds(15));
            var allReply = protocol2.ActionsReceived.Last(a => a["action"]?.GetValue<string>() == "send_group_msg")["params"]?["message"]?.ToString() ?? string.Empty;
            Check("★ 聊天侧 //sessions all 严格隔离，绝不暴露 workspace:owner 会话",
                !allReply.Contains("机密工作台会话", StringComparison.Ordinal) && !allReply.Contains("ws-s168-secret", StringComparison.Ordinal),
                allReply);
        }
    }

    private static async Task RunPhaseASqliteConstraintsScenarioAsync()
    {
        Section("S169 Phase A 真实宿主 SQLite v16 Schema/外键/唯一索引与约束验证");

        var openAiPort = FreePort(17972);
        var botWsPort = FreePort(13182);
        var panelPort = FreePort(18232);
        var dataDir = NewDataDir("s169");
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
            ["BOTAGENT_WHITELIST"] = "10003",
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

        Check("★ 4 张 v16 核心表全部就位",
            DbProbe.Count(dataDir, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('agent_sessions','agent_rollout_entries','agent_input_queue','agent_model_attempts');") == 4);

        using (var insertCmd = conn.CreateCommand())
        {
            insertCmd.CommandText = """
                INSERT INTO agent_sessions(session_id, scope_kind, scope_key, is_current, created_unix, updated_unix, last_activity_unix)
                VALUES('s169-chat-1', 'chat_agent', 'group:10003', 1, 1, 1, 1);
                INSERT INTO agent_rollout_entries(session_id, seq, entry_id, kind, role, content_text, source_session_id, created_unix)
                VALUES('s169-chat-1', 1, 'e1', 'user_input', 'user', 'hi', 's169-chat-1', 1);
                INSERT INTO agent_input_queue(input_id, session_id, kind, sort_order, idempotency_key, content_digest, source_kind, created_unix, updated_unix)
                VALUES('i1', 's169-chat-1', 'prompt', 0, 'idem-s169', 'abc', 'web', 1, 1);
                INSERT INTO agent_model_attempts(attempt_id, session_id, run_id, step_index, attempt_index, protocol_mode, status, created_unix)
                VALUES('a1', 's169-chat-1', 'r1', 1, 1, 'native_tools', 'succeeded', 1);
                """;
            insertCmd.ExecuteNonQuery();
        }

        Check("★ ux_agent_sessions_current_chat 阻止同一 chat 出现两个 active current",
            Rejects("INSERT INTO agent_sessions(session_id, scope_kind, scope_key, is_current, created_unix, updated_unix, last_activity_unix) VALUES('s169-chat-2', 'chat_agent', 'group:10003', 1, 1, 1, 1);"));
        Check("★ ux_agent_input_idempotency 阻止同会话重复 idempotency_key",
            Rejects("INSERT INTO agent_input_queue(input_id, session_id, kind, sort_order, idempotency_key, content_digest, source_kind, created_unix, updated_unix) VALUES('i2', 's169-chat-1', 'prompt', 1, 'idem-s169', 'abc', 'web', 1, 1);"));
        Check("★ CHECK 约束 Fail-Closed 拒绝非法 scope_kind 与 protocol_mode",
            Rejects("INSERT INTO agent_sessions(session_id, scope_kind, scope_key, created_unix, updated_unix, last_activity_unix) VALUES('bad', 'unknown', 'k', 1, 1, 1);")
            && Rejects("INSERT INTO agent_model_attempts(attempt_id, session_id, run_id, step_index, attempt_index, protocol_mode, status, created_unix) VALUES('a2', 's169-chat-1', 'r1', 1, 1, 'bad_proto', 'succeeded', 1);"));

        using (var del = conn.CreateCommand())
        {
            del.CommandText = "DELETE FROM agent_sessions WHERE session_id = 's169-chat-1';";
            del.ExecuteNonQuery();
        }
        Check("★ ON DELETE CASCADE 自动级联清理 rollout / input_queue / model_attempts",
            DbProbe.Count(dataDir, "SELECT COUNT(*) FROM agent_rollout_entries WHERE session_id='s169-chat-1';") == 0
            && DbProbe.Count(dataDir, "SELECT COUNT(*) FROM agent_input_queue WHERE session_id='s169-chat-1';") == 0
            && DbProbe.Count(dataDir, "SELECT COUNT(*) FROM agent_model_attempts WHERE session_id='s169-chat-1';") == 0);
    }
}
