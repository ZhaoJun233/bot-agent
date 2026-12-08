extern alias StorageModule;

using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Model;
using BotAgent.Domain.Ports;
using BotAgent.Headless.Adapters.Execution;
using BotAgent.Panel;
using BotAgent.Services;
using BotAgent.Services.Settings;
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
        VerifyReasoningRolloutBridge(check);
        await VerifyLocalContainerExecutionTargetAsync(check);
        await VerifyLocalDirectoryProbeAndHostTargetSwitchAsync(check);
        await VerifyAgentModelClientFallbackAsync(check);
    }

    private static void VerifyReasoningRolloutBridge(Action<bool, string> check)
    {
        var now = new DateTimeOffset(2026, 12, 7, 11, 0, 0, TimeSpan.Zero);
        var sessions = new StorageSessionRepo();
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        var session = sessions.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-p1-reason", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner", Cwd = "/tmp"
        }, now);

        try
        {
            var oversizedReasoning = new string('R', AgentRetentionPolicy.MaxToolOutputBytes + 2048);
            var appended = sessions.AppendRollout(session.SessionId, new AgentRolloutEntry
            {
                SessionId = session.SessionId,
                EntryId = "r-entry-1",
                Kind = AgentRolloutKind.Reasoning,
                Role = AgentRolloutRole.Assistant,
                RunId = "run-r1",
                ContentText = oversizedReasoning,
                SourceSessionId = session.SessionId,
            }, now);
            sessions.AppendRollout(session.SessionId, new AgentRolloutEntry
            {
                SessionId = session.SessionId,
                EntryId = "u-entry-1",
                Kind = AgentRolloutKind.UserInput,
                Role = AgentRolloutRole.User,
                RunId = "run-r1",
                ContentText = "search_needle_user_msg",
                SourceSessionId = session.SessionId,
            }, now);

            var page = sessions.ReadRolloutPage(owner, session.SessionId, -1, null, 20);
            var forked = sessions.ForkDetached(owner, session.SessionId, "s-p1-reason-fork", "Forked", page.HeadSeq, now);
            var forkedPage = sessions.ReadRolloutPage(owner, forked.SessionId, -1, null, 20);
            var hits = sessions.SearchRollout(owner, "RRRR", [session.SessionId], 20);

            check(appended.Kind == AgentRolloutKind.Reasoning
                && appended.Truncated
                && Encoding.UTF8.GetByteCount(appended.ContentText) == AgentRetentionPolicy.MaxToolOutputBytes
                && page.Items.Any(e => e.EntryId == "r-entry-1" && e.Kind == AgentRolloutKind.Reasoning)
                && forkedPage.Items.Any(e => e.Kind == AgentRolloutKind.Reasoning)
                && hits.Count == 0,
                "Harness Phase 1 SQLite Reasoning rollout persists without schema error, caps at 32 KiB, survives fork, and is excluded from search");
        }
        finally
        {
            StorageDatabase.Write(conn =>
            {
                StorageDatabase.Exec(conn, "DELETE FROM agent_sessions WHERE session_id IN ('s-p1-reason', 's-p1-reason-fork');");
            });
        }
    }

    private static async Task VerifyLocalDirectoryProbeAndHostTargetSwitchAsync(Action<bool, string> check)
    {
        var probeRoot = Path.Combine(Path.GetTempPath(), "botagent-dirprobe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(probeRoot);
        var gitProj = Path.Combine(probeRoot, "alpha-git-repo");
        var plainDir = Path.Combine(probeRoot, "00-plain");
        var sshDir = Path.Combine(probeRoot, ".ssh");
        var kubeDir = Path.Combine(probeRoot, ".kube");
        var opsSecretsDir = Path.Combine(probeRoot, "ops", "secrets");
        Directory.CreateDirectory(Path.Combine(gitProj, ".git"));
        Directory.CreateDirectory(plainDir);
        Directory.CreateDirectory(sshDir);
        Directory.CreateDirectory(kubeDir);
        Directory.CreateDirectory(opsSecretsDir);
        await File.WriteAllTextAsync(Path.Combine(probeRoot, "secret-regular-file.txt"), "top-secret");

        for (var i = 0; i < 85; i++)
        {
            Directory.CreateDirectory(Path.Combine(probeRoot, $"z-extra-{i:D2}"));
        }

        using var procMgr = new BoundedAsyncProcessManager();
        using var localTarget = new LocalContainerExecutionTarget(() => probeRoot, processes: procMgr);
        try
        {
            var listed = await localTarget.ListDirectoriesAsync(probeRoot);
            check(listed.Ok
                && listed.Directories.Count == 80
                && listed.Directories[0].Name == "alpha-git-repo"
                && listed.Directories[0].HasWorkspaceMarker
                && !listed.Directories.Any(d => d.Name == "secret-regular-file.txt")
                && !listed.Directories.Any(d => d.Name is ".ssh" or ".kube" or ".gnupg" or ".aws"),
                "Harness Phase 1 LocalContainerExecutionTarget.ListDirectoriesAsync filters secrets, hides files, prioritizes workspace markers, and caps at 80");

            var nullRes = await localTarget.ListDirectoriesAsync(probeRoot + "\0bad");
            var sshRes = await localTarget.ListDirectoriesAsync(sshDir);
            var opsSecRes = await localTarget.ListDirectoriesAsync(opsSecretsDir);
            check(!nullRes.Ok && nullRes.ErrorCode == "invalid_path"
                && !sshRes.Ok && sshRes.ErrorCode == "path_forbidden"
                && !opsSecRes.Ok && opsSecRes.ErrorCode == "path_forbidden",
                "Harness Phase 1 directory probe rejects invalid characters and direct sensitive paths fail-closed");

            // Wire real ZbaHostBackend + ExecutionTargetRegistry + AgentSessionRepository
            var now = new DateTimeOffset(2026, 12, 7, 11, 15, 0, TimeSpan.Zero);
            var box = new SettingsBox(new AppSettings());
            var hotReload = new SettingsHotReload(box, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!);
            var authType = typeof(SettingsHotReload).GetNestedType("ConfigurationRequestAuthorization", BindingFlags.NonPublic)!;
            var auth = Activator.CreateInstance(authType, nonPublic: true)!;
            typeof(SettingsHotReload).GetField("_configurationAuthorization", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(hotReload, auth);

            var headlessAsm = typeof(LocalContainerExecutionTarget).Assembly;
            var eventBufferType = headlessAsm.GetType("BotAgent.Adapters.Panel.Zba.ZbaEventBuffer", throwOnError: true)!;
            var events = Activator.CreateInstance(
                eventBufferType,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                null,
                [null, false],
                null)!;
            var backendType = headlessAsm.GetType("BotAgent.Adapters.Panel.Zba.ZbaHostBackend", throwOnError: true)!;
            var backendCtor = backendType.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)[0];
            var ctorArgs = new object?[backendCtor.GetParameters().Length];
            ctorArgs[0] = box;
            ctorArgs[1] = hotReload;
            ctorArgs[8] = (Func<bool>)(() => true);
            ctorArgs[9] = (Func<DateTimeOffset>)(() => now);
            ctorArgs[10] = now;
            ctorArgs[11] = "2.4.0-test";
            ctorArgs[12] = events;
            var backendObj = backendCtor.Invoke(ctorArgs);
            var backend = (IZbaBackend)backendObj;

            var registry = new ExecutionTargetRegistry();
            registry.Register(localTarget, "local", "Local Container");
            var sessions = new StorageSessionRepo();
            backendType.GetMethod("AttachAgentSessions", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(backendObj, [sessions, null, null, null, null]);
            backendType.GetMethod("AttachExecutionNodes", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(backendObj, [null, registry]);

            var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
            sessions.CreateSession(owner, new AgentSessionRecord
            {
                SessionId = "s-p1-idle", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner", Cwd = probeRoot
            }, now);
            sessions.CreateSession(owner, new AgentSessionRecord
            {
                SessionId = "s-p1-busy", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner", Cwd = probeRoot, ActiveRunId = "run-live"
            }, now);
            sessions.CreateSession(owner, new AgentSessionRecord
            {
                SessionId = "s-p1-sub", ScopeKind = AgentScopeKind.Subagent, ScopeKey = "workspace:owner", ParentSessionId = "s-p1-idle"
            }, now);

            var admin = new ConfigurationCaller("zba", "p1-admin", "bot",
                ConfigurationAccess.ReadOverview | ConfigurationAccess.ReadEditable |
                ConfigurationAccess.SaveConfiguration | ConfigurationAccess.EditAllowedSecrets |
                ConfigurationAccess.ValidateConfiguration);
            var switched = await backend.UpdateAgentSessionTargetAsync(
                admin, "s-p1-idle", new ZbaAgentSessionTargetRequest("local.container", gitProj), "k-p1-1");
            var replayed = await backend.UpdateAgentSessionTargetAsync(
                admin, "s-p1-idle", new ZbaAgentSessionTargetRequest("local.container", gitProj), "k-p1-1");
            var persisted = sessions.GetSession(owner, "s-p1-idle");

            var busyRejected = false;
            try { await backend.UpdateAgentSessionTargetAsync(admin, "s-p1-busy", new ZbaAgentSessionTargetRequest("local.container", gitProj), "k-p1-2"); }
            catch (ZbaBackendException ex) when (ex.Status == 409 && ex.Code == "session_busy") { busyRejected = true; }

            var subRejected = false;
            try { await backend.UpdateAgentSessionTargetAsync(admin, "s-p1-sub", new ZbaAgentSessionTargetRequest("local.container", gitProj), "k-p1-3"); }
            catch (ZbaBackendException ex) when (ex.Status == 403 && ex.Code == "scope_not_allowed") { subRejected = true; }

            var conflictRejected = false;
            try { await backend.UpdateAgentSessionTargetAsync(admin, "s-p1-idle", new ZbaAgentSessionTargetRequest("local.container", plainDir), "k-p1-1"); }
            catch (ZbaBackendException ex) when (ex.Status == 409 && ex.Code == "idempotency_conflict") { conflictRejected = true; }

            var hostDirForbidden = false;
            try { await backend.ListAgentDirectoriesAsync(admin, "local.container", sshDir); }
            catch (ZbaBackendException ex) when (ex.Status == 403 && ex.Code == "path_forbidden") { hostDirForbidden = true; }

            check(switched.Cwd == gitProj && replayed.Cwd == gitProj && persisted?.Cwd == gitProj
                && busyRejected && subRejected && conflictRejected && hostDirForbidden,
                "Harness Phase 1 ZbaHostBackend persists idle target switch via UpdateTarget and enforces 409 busy / 403 scope / 409 conflict / 403 path_forbidden");
        }
        finally
        {
            StorageDatabase.Write(conn => StorageDatabase.Exec(conn, "DELETE FROM agent_sessions WHERE session_id IN ('s-p1-idle', 's-p1-busy', 's-p1-sub');"));
            if (Directory.Exists(probeRoot)) Directory.Delete(probeRoot, recursive: true);
        }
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
