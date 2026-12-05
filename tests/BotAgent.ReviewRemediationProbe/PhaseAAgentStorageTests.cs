extern alias StorageModule;

using System.Diagnostics;
using System.Text;
using BotAgent.Adapters.Time;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;
using Microsoft.Data.Sqlite;
using StorageDatabase = StorageModule::BotAgent.Adapters.Persistence.AppDatabase;
using StorageImporter = StorageModule::BotAgent.Adapters.Persistence.LegacyAgentSessionImporter;
using StorageRepo = StorageModule::BotAgent.Adapters.Persistence.AgentSessionRepository;

namespace BotAgent.ReviewRemediationProbe;

internal static class PhaseAAgentStorageTests
{
    private const string ChildArgument = "--phaseA-v15-import";
    private const string ChildMarker = "PHASEA_STORAGE passed=6 failed=0";

    public static async Task<int?> TryRunChildAsync(string[] args)
    {
        if (args.Length != 1 || args[0] != ChildArgument) return null;
        var root = Path.Combine(Path.GetTempPath(), "botagent-phaseA-v15-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var passed = 0;
        void Check(bool ok, string label) { if (!ok) throw new InvalidOperationException(label); passed++; }
        try
        {
            ClockBindings.InitializeStorage();
            var dbPath = Path.Combine(root, "botagent.db");
            var jsonPath = Path.Combine(root, "agent-sessions.json");
            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                conn.Open();
                StorageDatabase.Exec(conn, """
                    CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
                    CREATE TABLE conversations(id TEXT PRIMARY KEY, source_key TEXT NOT NULL UNIQUE, kind TEXT NOT NULL, name TEXT NOT NULL, unread INTEGER NOT NULL DEFAULT 0, next_seq INTEGER NOT NULL DEFAULT 1, updated_unix INTEGER NOT NULL);
                    CREATE TABLE messages(source_key TEXT NOT NULL, seq INTEGER NOT NULL, role TEXT NOT NULL, text TEXT NOT NULL, time_unix INTEGER NOT NULL, sender_name TEXT, sender_id INTEGER, qq_message_id INTEGER, recalled INTEGER NOT NULL DEFAULT 0, images TEXT, archived INTEGER NOT NULL DEFAULT 0, PRIMARY KEY(source_key, seq));
                    CREATE TABLE agent_tasks(id TEXT PRIMARY KEY, state INTEGER NOT NULL, error_code TEXT NOT NULL DEFAULT '', source_key TEXT NOT NULL, session_id TEXT NOT NULL, target TEXT NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL, duration_ms INTEGER, tool_calls INTEGER NOT NULL DEFAULT 0, cancel_requested INTEGER NOT NULL DEFAULT 0, result_chars INTEGER NOT NULL DEFAULT 0, result_truncated INTEGER NOT NULL DEFAULT 0, boot_seq INTEGER NOT NULL DEFAULT 0);
                    INSERT INTO agent_tasks VALUES('t-v15', 3, '', 'group:10001', 's-srv', 'server', '2026-12-01T00:00:00Z', '2026-12-01T00:01:00Z', 100, 1, 0, 12, 0, 1);
                    PRAGMA user_version = 15;
                    """);
            }

            var bigResult = new string('B', 40000);
            File.WriteAllText(jsonPath, $$"""
                {
                  "chats": {
                    "group:10001": {
                      "current": { "server": "s-srv", "host": "h-old" },
                      "sessions": [
                        {
                          "id": "s-srv",
                          "name": "老服务器会话",
                          "autoNamed": false,
                          "backend": "server",
                          "turns": 1,
                          "createdAt": "2026-12-01T00:00:00Z",
                          "updatedAt": "2026-12-01T00:05:00Z",
                          "history": [{ "role": "user", "text": "你好" }, { "role": "assistant", "text": "收到" }],
                          "runs": [{ "id": "r1", "at": "2026-12-01T00:04:00Z", "prompt": "check", "ok": true, "durationMs": 500, "toolCalls": 1, "result": "{{bigResult}}" }]
                        },
                        {
                          "id": "s-dup-id",
                          "name": "群1重复ID会话",
                          "autoNamed": false,
                          "backend": "server",
                          "turns": 0,
                          "createdAt": "2026-12-01T00:00:00Z",
                          "updatedAt": "2026-12-01T00:01:00Z",
                          "history": [],
                          "runs": []
                        },
                        {
                          "id": "h-old",
                          "name": "Retired Host",
                          "backend": "host",
                          "turns": 2,
                          "createdAt": "2026-11-01T00:00:00Z",
                          "updatedAt": "2026-11-01T00:00:00Z",
                          "history": [],
                          "runs": []
                        }
                      ]
                    },
                    "group:10002": {
                      "current": { "server": "s-dup-id" },
                      "sessions": [
                        {
                          "id": "s-dup-id",
                          "name": "群2同ID会话",
                          "autoNamed": false,
                          "backend": "server",
                          "turns": 0,
                          "createdAt": "2026-12-01T00:00:00Z",
                          "updatedAt": "2026-12-01T00:02:00Z",
                          "history": [{ "role": "user", "text": "跨群" }],
                          "runs": []
                        }
                      ]
                    }
                  }
                }
                """);

            StorageDatabase.Initialize(dbPath);
            Check(StorageDatabase.Scalar<long>("PRAGMA user_version") == 19, "v15 upgrades through v16–v18 to v19 cleanly");
            Check(StorageDatabase.Scalar<long>("SELECT COUNT(*) FROM agent_tasks WHERE id='t-v15'") == 1, "existing agent_tasks row preserved across v16 upgrade");

            var t0 = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
            StorageImporter.ImportIfNeeded(jsonPath, t0);
            Check(!File.Exists(jsonPath) && File.Exists(jsonPath + ".migrated"), "agent-sessions.json moved to .migrated backup");
            var repo = new StorageRepo();
            var chatAccess = new AgentAccessContext(AgentScopeKind.ChatAgent, "group:10001", IsOwner: false);
            var chatAccess2 = new AgentAccessContext(AgentScopeKind.ChatAgent, "group:10002", IsOwner: false);
            var sessions = repo.ListSessions(chatAccess, AgentScopeKind.ChatAgent, "group:10001");
            var sessions2 = repo.ListSessions(chatAccess2, AgentScopeKind.ChatAgent, "group:10002");
            Check(sessions.Count == 2 && sessions.Any(s => s.SessionId == "s-srv" && s.IsCurrent)
                && sessions2.Count == 1 && sessions2[0].IsCurrent && sessions2[0].SessionId != "s-srv",
                "server sessions imported across multiple chats even with colliding legacy IDs, skipping host");
            var page = repo.ReadRolloutPage(chatAccess, "s-srv", -1, null, 50);
            Check(page.Items.Count == 3 && page.Items[2].Truncated && page.Items[2].ContentBytes == 40000
                && Encoding.UTF8.GetByteCount(page.Items[2].ContentText) <= AgentRetentionPolicy.MaxToolOutputBytes,
                "legacy runs imported with 32 KiB truncation and original ContentBytes recorded");

            // Idempotent re-import: writing a dummy file must NOT re-import after DoneKey is recorded.
            File.WriteAllText(jsonPath, """{"chats":{"group:10001":{"sessions":[{"id":"dup","backend":"server"}]}}}""");
            StorageImporter.ImportIfNeeded(jsonPath, t0);
            Check(repo.ListSessions(chatAccess, AgentScopeKind.ChatAgent, "group:10001").Count == 2, "meta flag prevents duplicate import");

            Console.WriteLine($"PHASEA_STORAGE passed={passed} failed=0");
            await Task.CompletedTask;
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"PHASEA_STORAGE passed={passed} failed=1 {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        var repo = new StorageRepo();
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        var chat = new AgentAccessContext(AgentScopeKind.ChatAgent, "group:99100", IsOwner: false);

        check(StorageDatabase.Scalar<long>("SELECT COUNT(*) FROM pragma_table_info('agent_tasks')") == 14,
            "Phase A keeps agent_tasks at exact 14-column shape");

        var ws = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "pa-ws-1",
            ScopeKind = AgentScopeKind.WorkspaceOwner,
            ScopeKey = "workspace:owner",
            Title = "WS PhaseA",
        }, now);
        var cg = repo.CreateSession(chat, new AgentSessionRecord
        {
            SessionId = "pa-cg-1",
            ScopeKind = AgentScopeKind.ChatAgent,
            ScopeKey = "group:99100",
            Title = "Chat PhaseA",
            IsCurrent = true,
        }, now);

        // 32 KiB truncation + full content_bytes + CAS active run
        var bigToolOut = string.Concat(Enumerable.Repeat("测", 15000)); // 45000 UTF-8 bytes
        repo.AppendRollout(ws.SessionId, new AgentRolloutEntry { SessionId = ws.SessionId, EntryId = "e-u1", Kind = AgentRolloutKind.UserInput, Role = AgentRolloutRole.User, ContentText = "find phaseA keyword in workspace", SourceSessionId = ws.SessionId }, now);
        var toolEntry = repo.AppendRollout(ws.SessionId, new AgentRolloutEntry { SessionId = ws.SessionId, EntryId = "e-t1", Kind = AgentRolloutKind.ToolResult, Role = AgentRolloutRole.Tool, ToolName = "bash", ContentText = bigToolOut, SourceSessionId = ws.SessionId }, now.AddSeconds(1));
        check(toolEntry.Truncated && toolEntry.ContentBytes == 45000 && Encoding.UTF8.GetByteCount(toolEntry.ContentText) <= AgentRetentionPolicy.MaxToolOutputBytes,
            "SQLite AppendRollout enforces 32 KiB tool cap and preserves full ContentBytes");

        repo.AppendRollout(cg.SessionId, new AgentRolloutEntry { SessionId = cg.SessionId, EntryId = "e-c1", Kind = AgentRolloutKind.UserInput, Role = AgentRolloutRole.User, ContentText = "secret group phaseA text", SourceSessionId = cg.SessionId }, now);

        // Scope isolation in SearchRollout
        var hits = repo.SearchRollout(owner, "phaseA", null, 50);
        check(hits.Count == 1 && hits[0].SessionId == ws.SessionId && !hits.Any(h => h.SessionId == cg.SessionId),
            "SearchRollout searches workspace:owner only and never leaks chat_agent");

        // ModelAttempt separation & retention pruning
        repo.RecordAttempt(new AgentModelAttempt { AttemptId = "att-old", SessionId = ws.SessionId, RunId = "r1", StepIndex = 1, AttemptIndex = 1, ProtocolMode = ToolProtocolMode.JsonFallback, FallbackReason = "probe", Status = AgentModelAttemptStatus.Failed, ErrorCode = "timeout", SafeErrorSummary = "timeout", CreatedUnix = now.AddDays(-20).ToUnixTimeSeconds() }, now.AddDays(-20));
        repo.RecordAttempt(new AgentModelAttempt { AttemptId = "att-new", SessionId = ws.SessionId, RunId = "r1", StepIndex = 1, AttemptIndex = 2, ProtocolMode = ToolProtocolMode.NativeTools, Status = AgentModelAttemptStatus.Succeeded, CreatedUnix = now.ToUnixTimeSeconds() }, now);
        check(repo.ReadRolloutPage(owner, ws.SessionId, -1, null, 50).Items.Count == 2 && repo.ListAttempts(owner, ws.SessionId).Count == 2,
            "ModelAttempts are stored separately from Rollout entries");

        // Compaction + Fork + Input Queue
        var cmp = repo.CommitCompaction(ws.SessionId, "cmp-pa-1", "Summary after step 2", 2, now.AddSeconds(5));
        check(cmp.CompactionEpoch == 1 && repo.ReadRolloutPage(owner, ws.SessionId, 0, null, 50).Items.Count == 2,
            "SQLite compaction advances epoch while keeping pre-compaction entries traceable");

        var forked = repo.ForkDetached(owner, ws.SessionId, "pa-ws-fork", "Forked", 1, now.AddSeconds(6));
        check(!forked.IsCurrent && forked.ForkedFromSessionId == ws.SessionId && repo.ReadRolloutPage(owner, forked.SessionId, -1, null, 50).Items.Count == 1,
            "SQLite ForkDetached creates isolated detached copy");

        var (q1, r1) = repo.EnqueueInput(new AgentInputQueueItem { InputId = "qi-1", SessionId = ws.SessionId, Kind = AgentInputKind.FollowUp, IdempotencyKey = "k-1", ContentDigest = "d1", PayloadJson = "{\"text\":\"one\"}", SourceKind = "web" }, now);
        var (q2, r2) = repo.EnqueueInput(new AgentInputQueueItem { InputId = "qi-2", SessionId = ws.SessionId, Kind = AgentInputKind.FollowUp, IdempotencyKey = "k-1", ContentDigest = "d1", PayloadJson = "{\"text\":\"one\"}", SourceKind = "web" }, now);
        check(!r1 && r2 && q1.InputId == q2.InputId && repo.TryPromoteToSteer(owner, ws.SessionId, q1.InputId, now),
            "InputQueue enforces ux_agent_input_idempotency and supports steer promotion");

        var (qc1, rc1) = repo.EnqueueInput(new AgentInputQueueItem { InputId = "qi-cancel-1", SessionId = ws.SessionId, Kind = AgentInputKind.Prompt, IdempotencyKey = "k-retry", ContentDigest = "d1", PayloadJson = "{\"text\":\"retry\"}", SourceKind = "web" }, now);
        var canceledOk = repo.TryCancelPendingInput(owner, ws.SessionId, qc1.InputId, now);
        var (qc2, rc2) = repo.EnqueueInput(new AgentInputQueueItem { InputId = "qi-cancel-2", SessionId = ws.SessionId, Kind = AgentInputKind.Prompt, IdempotencyKey = "k-retry", ContentDigest = "d1", PayloadJson = "{\"text\":\"retry\"}", SourceKind = "web" }, now);
        check(!rc1 && canceledOk && !rc2 && qc2.InputId == "qi-cancel-2",
            "P1-2 SQLite TryCancelPendingInput frees IdempotencyKey so subsequent retry is not poisoned");

        // Q8 retention prune: old attempts pruned, old chat rollout pruned keeping compaction summary, workspace untouched
        repo.AppendRollout(cg.SessionId, new AgentRolloutEntry { SessionId = cg.SessionId, EntryId = "e-cold", Kind = AgentRolloutKind.UserInput, Role = AgentRolloutRole.User, ContentText = "old chat line", SourceSessionId = cg.SessionId, CreatedUnix = now.AddDays(-45).ToUnixTimeSeconds() }, now.AddDays(-45));
        repo.CommitCompaction(cg.SessionId, "cmp-cg-1", "keep latest chat summary", 2, now.AddDays(-40));
        var (delAtt, delRoll, wsBytes) = repo.PruneRetention(now);
        check(delAtt >= 1 && delRoll >= 1 && wsBytes > 0 && !AgentRetentionPolicy.IsWorkspaceSoftLimitExceeded(wsBytes),
            "Q8 PruneRetention deletes >14d attempts and >30d chat rows while preserving compaction summary & workspace");

        // Restart reconcile
        check(repo.TrySetActiveRun(ws.SessionId, null, "run-stuck", now), "TrySetActiveRun binds active run");
        var rec = repo.ReconcileRestartStates(now.AddMinutes(1));
        check(rec >= 1 && repo.GetSession(owner, ws.SessionId)!.ActiveRunId is null, "ReconcileRestartStates clears active runs");

        // Isolated v15 -> v16 + JSON import child test
        var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add(typeof(Program).Assembly.Location);
        psi.ArgumentList.Add(ChildArgument);
        using var proc = Process.Start(psi)!;
        var outText = await proc.StandardOutput.ReadToEndAsync();
        await proc.WaitForExitAsync();
        check(proc.ExitCode == 0 && outText.Contains(ChildMarker, StringComparison.Ordinal),
            "Isolated child verifies v15->v16 upgrade and one-time agent-sessions.json import");
    }
}
