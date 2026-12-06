extern alias StorageModule;

using System.Net;
using System.Text.Json;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Model;
using BotAgent.Domain.Ports;
using BotAgent.Headless.Adapters.Execution;
using Microsoft.Data.Sqlite;
using StorageDatabase = StorageModule::BotAgent.Adapters.Persistence.AppDatabase;
using StorageEnvRepo = StorageModule::BotAgent.Adapters.Persistence.AgentEnvSnapshotStore;
using StorageSessionRepo = StorageModule::BotAgent.Adapters.Persistence.AgentSessionRepository;
using StorageSuspensionRepo = StorageModule::BotAgent.Adapters.Persistence.AgentToolSuspensionStore;

namespace BotAgent.ReviewRemediationProbe;

internal static class PhaseBStorageExecutionTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        VerifyV17ConstraintsAndCascade(check);
        await VerifyLocalContainerExecutionTargetAsync(check);
        await VerifyAgentModelClientFallbackAsync(check);
    }

    private static void VerifyV17ConstraintsAndCascade(Action<bool, string> check)
    {
        var now = new DateTimeOffset(2026, 12, 4, 17, 0, 0, TimeSpan.Zero);
        var sessions = new StorageSessionRepo();
        var suspensions = new StorageSuspensionRepo();
        var envSnapshots = new StorageEnvRepo();
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        var session = sessions.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-b-v17", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner", Cwd = "/tmp"
        }, now);

        var bindingJson = new ExecutionBinding("local.container", "/tmp", "bash", 1, "/tmp").ToJson();
        var susp = suspensions.CreateWaiting(new ToolSuspensionState
        {
            SuspensionId = "susp-v17-1", SessionId = session.SessionId, RunId = "r1", StepIndex = 1,
            ApprovalRequestId = "REQ777", ToolCallId = "tc1", ToolId = "write",
            ArgsDigest = ToolSuspensionState.ComputeArgsDigest("{}"), ArgsJson = "{}",
            ExecutionBindingJson = bindingJson, PolicyVersion = 2, ExpiresUnix = now.AddSeconds(60).ToUnixTimeSeconds(),
        }, now);

        var snap = envSnapshots.Record(new EnvironmentSnapshot
        {
            SnapshotId = "env-v17-1", SessionId = session.SessionId, TargetId = "local.container",
            Cwd = "/tmp", FingerprintSha256 = "abc123", CompactionEpoch = 0, SkillsCount = 1, RolloutSeq = 0,
        }, now);

        var suspCols = StorageDatabase.Query("PRAGMA table_info(agent_tool_suspensions);", r => r.GetString(1));
        check(!suspCols.Any(c => c.Contains("hmac", StringComparison.OrdinalIgnoreCase) || c.Contains("signature", StringComparison.OrdinalIgnoreCase))
            && susp.State == ToolSuspensionStatus.Waiting
            && envSnapshots.GetLatest(session.SessionId, 0)?.SnapshotId == snap.SnapshotId,
            "v17 agent_tool_suspensions stores zero HMAC secrets and round-trips with agent_env_snapshots");

        bool Rejects(string sql)
        {
            try
            {
                using var conn = StorageDatabase.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                cmd.ExecuteNonQuery();
                return false;
            }
            catch (SqliteException) { return true; }
        }

        check(Rejects("INSERT INTO agent_tool_suspensions(suspension_id,session_id,run_id,step_index,approval_request_id,tool_call_id,tool_id,args_digest,execution_binding_json,policy_version,granularity,state,expires_unix,created_unix) VALUES('x','s-b-v17','r1',1,'REQ777','tc2','write','d','{}',1,'tool_level','waiting',10,1);")
            && Rejects("INSERT INTO agent_tool_suspensions(suspension_id,session_id,run_id,step_index,approval_request_id,tool_call_id,tool_id,args_digest,execution_binding_json,policy_version,granularity,state,expires_unix,created_unix) VALUES('x2','s-b-v17','r1',1,'REQ888','tc2','write','d','{}',1,'tool_level','bogus',10,1);"),
            "v17 UNIQUE approval_request_id and state CHECK enforce fail-closed integrity");

        sessions.UpdateStatus(owner, session.SessionId, AgentSessionStatus.Archived, now);
        StorageDatabase.Write(conn => StorageDatabase.Exec(conn, "DELETE FROM agent_sessions WHERE session_id='s-b-v17';"));
        check(suspensions.GetBySuspensionId(susp.SuspensionId) is null && envSnapshots.GetLatest(session.SessionId, 0) is null,
            "v17 ON DELETE CASCADE cleans agent_tool_suspensions and agent_env_snapshots");
    }

    private static async Task VerifyLocalContainerExecutionTargetAsync(Action<bool, string> check)
    {
        var workDir = Path.Combine(Path.GetTempPath(), "botagent-exec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var procMgr = new BoundedAsyncProcessManager();
        using var target = new LocalContainerExecutionTarget(() => workDir, processes: procMgr);
        try
        {
            var binding = await target.BindAsync(workDir);
            var w1 = await target.WriteFileAsync(binding, "note.txt", "alpha beta alpha");
            var r1 = await target.ReadFileAsync(binding, "note.txt", 100);
            var eAmb = await target.EditFileAsync(binding, "note.txt", "alpha", "gamma", replaceAll: false);
            var eMiss = await target.EditFileAsync(binding, "note.txt", "missing", "gamma", replaceAll: false);
            var eOne = await target.EditFileAsync(binding, "note.txt", "beta", "BETA", replaceAll: false);
            var eAll = await target.EditFileAsync(binding, "note.txt", "alpha", "OMEGA", replaceAll: true);
            var r2 = await target.ReadFileAsync(binding, "note.txt", 100);

            check(w1.Ok && r1.Ok && r1.Content == "alpha beta alpha"
                && !eAmb.Ok && eAmb.ErrorCode == "edit_target_ambiguous"
                && !eMiss.Ok && eMiss.ErrorCode == "edit_target_not_found"
                && eOne.Ok && eAll.Ok && r2.Content == "OMEGA BETA OMEGA",
                "LocalContainerExecutionTarget write/read/edit_file enforces unique/all/not-found semantics");

            var echoCmd = OperatingSystem.IsWindows()
                ? "powershell -NoProfile -Command \"$input | ForEach-Object { $_ }\""
                : "cat";
            var start = await target.StartCommandAsync(binding, echoCmd, workDir, TimeSpan.FromMilliseconds(150), background: true);
            check(start.Ok && !start.Completed && start.ProcessHandleId is not null,
                $"StartCommandAsync background returns live process handle (ok={start.Ok}, comp={start.Completed}, err={start.ErrorCode})");

            var io = await target.WriteStdinAsync(binding, start.ProcessHandleId!, "hello-stdin" + Environment.NewLine, closeStdin: true, TimeSpan.FromSeconds(10));
            check(io.Ok && io.Exited && io.ExitCode == 0 && io.Stdout.Contains("hello-stdin", StringComparison.Ordinal),
                $"WriteStdinAsync delivers input, drains bounded stdout, and reclaims on exit (ok={io.Ok}, exited={io.Exited}, code={io.ExitCode}, outLen={io.Stdout.Length}, err={io.ErrorCode}, stderr={io.Stderr})");

            // P1-3: synchronous timeouts kill & reclaim all slots (17 timeouts > MaxConcurrentProcesses=16)
            var sleepCmd = OperatingSystem.IsWindows() ? "ping -n 6 127.0.0.1 >nul" : "sleep 3";
            var allReclaimed = true;
            for (var i = 0; i < BoundedAsyncProcessManager.MaxConcurrentProcesses + 1; i++)
            {
                var syncTo = await target.StartCommandAsync(binding, sleepCmd, workDir, TimeSpan.FromMilliseconds(80), background: false);
                if (syncTo.Ok || syncTo.ErrorCode != "command_timeout" || syncTo.ProcessHandleId is not null)
                {
                    allReclaimed = false;
                    break;
                }
            }
            check(allReclaimed && procMgr.ActiveCount == 0 && procMgr.CurrentGlobalBufferBytes == 0,
                $"P1-3 Synchronous command timeouts kill & reclaim process slots (active={procMgr.ActiveCount}, buf={procMgr.CurrentGlobalBufferBytes})");
        }
        finally
        {
            target.Dispose();
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    private static async Task VerifyAgentModelClientFallbackAsync(Action<bool, string> check)
    {
        var count = 0;
        var fetcher = new FakeModelFetcher((_, _) =>
        {
            count++;
            if (count == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"tools parameter is unsupported\"}}")
                });
            }
            var body = JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { role = "assistant", content = "{\"final\":\"fallback succeeded\"}" } } },
                usage = new { prompt_tokens = 12, completion_tokens = 6 }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        });

        var client = new BotAgent.Model.AgentModelClient(
            fetcher,
            () => new ModelProviderRoute("p1", "https://example.invalid/v1", "mock", "sk-mock"));
        var res = await client.CompleteAgentTurnAsync(new AgentModelRequest(
            "p1", "sys",
            [new AgentRolloutEntry { SessionId = "s", EntryId = "e1", Kind = AgentRolloutKind.UserInput, Role = AgentRolloutRole.User, ContentText = "hi", SourceSessionId = "s" }],
            [new AgentToolSchema("read", "read", "{}", false)],
            ToolProtocolMode.NativeTools, 256, 0.2, null, null));

        check(res.Ok && res.EffectiveProtocol == ToolProtocolMode.JsonFallback
            && res.FallbackReason == "upstream_tools_unsupported_http_400"
            && res.AssistantText == "fallback succeeded" && count == 2,
            "AgentModelClient transparently falls back to observable JSON protocol on upstream tool rejection");
    }

    private sealed class FakeModelFetcher(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : BotAgent.Model.Net.IModelHttpFetcher
    {
        public TimeSpan Timeout => TimeSpan.FromSeconds(10);
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct = default) => send(request, ct);
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, HttpCompletionOption completionOption, CancellationToken ct = default) => send(request, ct);
        public Task<HttpResponseMessage> GetAsync(string url, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<HttpResponseMessage> GetAsync(Uri url, HttpCompletionOption completionOption, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<HttpResponseMessage> GetAsync(string url, HttpCompletionOption completionOption, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<HttpResponseMessage> PostAsync(string url, HttpContent content, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
