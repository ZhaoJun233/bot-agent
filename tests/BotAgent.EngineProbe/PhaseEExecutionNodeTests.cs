using System.Text.Json;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Permissions;
using BotAgent.Domain.Ports;
using BotAgent.Engine.Agent;
using BotAgent.Services.Agent;

namespace BotAgent.EngineProbe;

internal static class PhaseEExecutionNodeTests
{
    public static async Task RunAsync()
    {
        await VerifySwitchTargetPermissionsAndPersistenceAsync();
        await VerifyMidTurnSwitchRefreshesSnapshotAndPreservesHandleAffinityAsync();
    }

    private static async Task VerifySwitchTargetPermissionsAndPersistenceAsync()
    {
        var now = new DateTimeOffset(2026, 12, 5, 11, 0, 0, TimeSpan.Zero);
        var repo = new PhaseAAgentSessionTests.InMemoryAgentSessionRepository();
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        var subCtx = new AgentAccessContext(AgentScopeKind.Subagent, "workspace:owner", IsOwner: false, CallerSessionId: "sub-1");

        var ws = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "ws-e1",
            ScopeKind = AgentScopeKind.WorkspaceOwner,
            ScopeKey = "workspace:owner",
            TargetId = "local.container",
            Cwd = "/data",
        }, now);
        var subSession = repo.CreateSession(subCtx, new AgentSessionRecord
        {
            SessionId = "sub-1",
            ScopeKind = AgentScopeKind.Subagent,
            ScopeKey = "workspace:owner",
            ParentSessionId = "ws-e1",
            TargetId = "local.container",
            Cwd = "/data",
        }, now);

        var local = new FakeNamedTarget("local.container", "Linux 6.8 local", "bash");
        var remote = new FakeNamedTarget("node:dev-1", "Linux 6.12 remote-node", "sh");
        var reg = new MultiTargetRegistry(local, remote);
        var binding = await local.BindAsync("/data");

        // Subagent denied
        var subTool = new SwitchTargetTool(subSession, subCtx, reg, repo, () => now);
        Require(!subTool.TryPrepare(new AgentToolCall("s1", "switch_target", "{\"target_id\":\"node:dev-1\"}"), binding, out _, out var subErr)
            && subErr == "switch_target_forbidden",
            "Subagent blocked from invoking switch_target");

        // Unknown target rejected
        var ownerTool = new SwitchTargetTool(ws, owner, reg, repo, () => now);
        Require(ownerTool.TryPrepare(new AgentToolCall("s2", "switch_target", "{\"target_id\":\"node:missing\"}"), binding, out var normMissing, out _),
            "TryPrepare accepts syntactically valid target_id");
        var missRes = await ownerTool.ExecuteAsync(new AgentToolCall("s2", "switch_target", normMissing), binding, CancellationToken.None);
        Require(!missRes.Ok && missRes.ErrorCode == "execution_target_not_found",
            "Unknown target_id fails closed with execution_target_not_found");

        // Valid switch updates persisted session target_id and cwd
        Require(ownerTool.TryPrepare(new AgentToolCall("s3", "switch_target", "{\"target_id\":\"node:dev-1\",\"cwd\":\"/work/app\"}"), binding, out var normOk, out _),
            "TryPrepare accepts valid switch_target arguments");
        var okRes = await ownerTool.ExecuteAsync(new AgentToolCall("s3", "switch_target", normOk), binding, CancellationToken.None);
        var updated = repo.GetSession(owner, "ws-e1")!;
        Require(okRes.Ok && updated.TargetId == "node:dev-1" && updated.Cwd == "/work/app",
            "SwitchTargetTool persists updated TargetId and Cwd into repository");
    }

    private static async Task VerifyMidTurnSwitchRefreshesSnapshotAndPreservesHandleAffinityAsync()
    {
        var now = new DateTimeOffset(2026, 12, 5, 11, 10, 0, TimeSpan.Zero);
        var repo = new PhaseAAgentSessionTests.InMemoryAgentSessionRepository();
        var envRepo = new FakeEnvSnapshotRepo();
        var suspRepo = new FakeSuspensionRepo();
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);
        var ws = repo.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "ws-e2",
            ScopeKind = AgentScopeKind.WorkspaceOwner,
            ScopeKey = "workspace:owner",
            TargetId = "local.container",
            Cwd = "/data",
        }, now);

        var local = new FakeNamedTarget("local.container", "Linux 6.8 local", "bash");
        var remote = new FakeNamedTarget("node:dev-1", "Ubuntu Remote ARM64", "sh");
        var reg = new MultiTargetRegistry(local, remote);
        var affinity = new ProcessHandleAffinityMap();

        // Step 1: start bg process on local.container AND switch_target to node:dev-1
        // Step 2: run bash on node:dev-1 AND write_stdin on local handle (must preserve local.container affinity!)
        // Step 3: finish
        var model = new ScriptedModel(
        [
            new AgentModelResponse(true, ToolProtocolMode.NativeTools, "", null,
            [
                new AgentToolCall("t1", "exec_command", "{\"command\":\"sleep 1\",\"background\":true,\"wait_ms\":10}"),
                new AgentToolCall("t2", "switch_target", "{\"target_id\":\"node:dev-1\",\"cwd\":\"/remote/ws\"}"),
            ], 10, 10, null, null, null, null),
            new AgentModelResponse(true, ToolProtocolMode.NativeTools, "", null,
            [
                new AgentToolCall("t3", "bash", "{\"command\":\"uname -a\"}"),
                new AgentToolCall("t4", "write_stdin", "{\"process_handle_id\":\"h-local.container-1\",\"stdin\":\"hi\",\"close_stdin\":true}"),
            ], 10, 10, null, null, null, null),
            new AgentModelResponse(true, ToolProtocolMode.NativeTools, "", "switched-ok", [], 5, 5, null, null, null, null),
        ]);

        var approvals = new ApprovalStore();
        var toolApprovals = new ToolApprovalCoordinator(suspRepo, repo, approvals, () => now);
        var envBuilder = new EnvironmentSnapshotBuilder(envRepo, repo, () => now, () => ["/data", "/remote/ws"]);
        var loop = new AgentExecutionLoop(repo, model, reg, envBuilder, toolApprovals, () => now, () => false);

        var tools = BuiltinExecutionTools.CreateAll(reg, handleAffinity: affinity).ToList();
        tools.Add(new SwitchTargetTool(ws, owner, reg, repo, () => now));

        var result = await loop.RunTurnAsync(ws, "run-e2", "sys", tools, new AgentLoopOptions());
        var rollout = repo.ReadRolloutPage(owner, ws.SessionId, 0, null, 100).Items;
        var envEntries = rollout.Where(e => e.Kind == AgentRolloutKind.EnvSnapshot).ToList();

        Require(result.Ok && result.Summary == "switched-ok", "AgentExecutionLoop completes after mid-turn switch_target");
        Require(local.StartedCommands.Count == 1 && local.WriteStdinCalls.Count == 1
            && remote.StartedCommands.Count == 1 && remote.WriteStdinCalls.Count == 0,
            "Handle affinity routes write_stdin to originating local.container while new bash routes to node:dev-1");
        Require(envEntries.Count == 2
            && envEntries[0].ContentText.Contains("local.container", StringComparison.Ordinal)
            && envEntries[1].ContentText.Contains("node:dev-1", StringComparison.Ordinal)
            && envEntries[1].ContentText.Contains("Ubuntu Remote ARM64", StringComparison.Ordinal),
            "Mid-turn target switch records new EnvironmentSnapshot with remote IExecutionTargetMetadata OS description");
    }

    private sealed class MultiTargetRegistry(params IExecutionTarget[] items) : IExecutionTargetRegistry
    {
        public bool TryGet(string targetId, out IExecutionTarget? target)
        {
            target = items.FirstOrDefault(i => string.Equals(i.TargetId, targetId, StringComparison.Ordinal));
            return target is not null;
        }

        public IReadOnlyList<ExecutionTargetDescriptor> ListDescriptors()
            => items.Select(i => new ExecutionTargetDescriptor(i.TargetId, "test", i.TargetId, true, true)).ToArray();
    }

    private sealed class FakeNamedTarget(string id, string osDesc, string shell) : IExecutionTarget, IExecutionTargetMetadata
    {
        private int _seq;
        public string TargetId { get; } = id;
        public string OsDescription { get; } = osDesc;
        public List<string> StartedCommands { get; } = [];
        public List<string> WriteStdinCalls { get; } = [];

        public ExecutionTargetCapabilities Capabilities => new(true, true, true, true, true, false);

        public ValueTask<ExecutionBinding> BindAsync(string requestedCwd, CancellationToken ct = default)
            => ValueTask.FromResult(new ExecutionBinding(TargetId, string.IsNullOrWhiteSpace(requestedCwd) ? "/data" : requestedCwd, shell, 1, "/"));

        public ValueTask<TargetFileReadResult> ReadFileAsync(ExecutionBinding binding, string path, int maxChars, CancellationToken ct = default)
            => ValueTask.FromResult(new TargetFileReadResult(true, "ok", 2, false, null));

        public ValueTask<TargetFileWriteResult> WriteFileAsync(ExecutionBinding binding, string path, string content, CancellationToken ct = default)
            => ValueTask.FromResult(new TargetFileWriteResult(true, content.Length, null));

        public ValueTask<TargetFileWriteResult> EditFileAsync(ExecutionBinding binding, string path, string oldText, string newText, bool replaceAll, CancellationToken ct = default)
            => ValueTask.FromResult(new TargetFileWriteResult(true, 2, null));

        public ValueTask<TargetProcessStartResult> StartCommandAsync(ExecutionBinding binding, string command, string? workDirOverride, TimeSpan waitTimeout, bool background, CancellationToken ct = default)
        {
            StartedCommands.Add(command);
            if (background)
            {
                var hid = $"h-{TargetId}-{Interlocked.Increment(ref _seq)}";
                return ValueTask.FromResult(new TargetProcessStartResult(true, hid, null, "started", string.Empty, false, false, null));
            }
            return ValueTask.FromResult(new TargetProcessStartResult(true, null, 0, TargetId + ":ok", string.Empty, true, false, null));
        }

        public ValueTask<TargetProcessIoResult> WriteStdinAsync(ExecutionBinding binding, string processHandleId, string? stdinText, bool closeStdin, TimeSpan waitTimeout, CancellationToken ct = default)
        {
            WriteStdinCalls.Add(processHandleId);
            return ValueTask.FromResult(new TargetProcessIoResult(true, true, 0, "done", string.Empty, false, null));
        }

        public ValueTask<bool> TerminateProcessAsync(ExecutionBinding binding, string processHandleId, CancellationToken ct = default)
            => ValueTask.FromResult(true);

        public ValueTask<WorkspaceDiscoveryResult> DiscoverWorkspaceAsync(ExecutionBinding binding, IReadOnlyList<string> allowlistedRoots, CancellationToken ct = default)
            => ValueTask.FromResult(new WorkspaceDiscoveryResult([], null, string.Empty, false, null));
    }

    private sealed class FakeEnvSnapshotRepo : IEnvSnapshotRepository
    {
        private readonly Dictionary<string, EnvironmentSnapshot> _latest = new(StringComparer.Ordinal);
        public EnvironmentSnapshot? GetLatest(string sessionId, int compactionEpoch)
            => _latest.TryGetValue($"{sessionId}:{compactionEpoch}", out var s) ? s : null;
        public EnvironmentSnapshot Record(EnvironmentSnapshot snapshot, DateTimeOffset now)
            => _latest[$"{snapshot.SessionId}:{snapshot.CompactionEpoch}"] = snapshot;
        public IReadOnlyList<EnvironmentSnapshot> ListBySession(string sessionId, int limit = 20)
            => _latest.Values.Where(v => string.Equals(v.SessionId, sessionId, StringComparison.Ordinal)).Take(limit).ToArray();
    }

    private sealed class FakeSuspensionRepo : IToolSuspensionRepository
    {
        public ToolSuspensionState CreateWaiting(ToolSuspensionState state, DateTimeOffset now) => state;
        public ToolSuspensionState? GetByApprovalRequestId(string approvalRequestId) => null;
        public ToolSuspensionState? GetBySuspensionId(string suspensionId) => null;
        public IReadOnlyList<ToolSuspensionState> ListWaiting(int limit = 100) => [];
        public IReadOnlyList<ToolSuspensionState> ListBySession(string sessionId, int limit = 50) => [];
        public bool TryTransitionState(string suspensionId, ToolSuspensionStatus expected, ToolSuspensionStatus next, DateTimeOffset now) => false;
        public int ExpireOverdue(DateTimeOffset now) => 0;
        public int ReconcileRestartStates(DateTimeOffset now) => 0;
    }

    private sealed class ScriptedModel(IReadOnlyList<AgentModelResponse> responses) : IAgentModelClient
    {
        private int _idx;
        public Task<AgentModelResponse> CompleteAgentTurnAsync(AgentModelRequest request, CancellationToken ct = default)
            => Task.FromResult(responses[Math.Min(_idx++, responses.Count - 1)]);
    }

    private static void Require(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("ASSERTION FAILED: " + label);
    }
}
