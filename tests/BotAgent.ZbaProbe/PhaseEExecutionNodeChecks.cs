using System.Text;
using System.Text.Json;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Management;
using BotAgent.Panel;

namespace BotAgent.ZbaProbe;

internal static class PhaseEExecutionNodeChecks
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var backend = new InMemoryExecutionNodeZbaBackend();
        var options = new ZbaOptions { AdminToken = "e-admin-tok", ReadToken = "e-read-tok" };
        var endpoint = new ZbaEndpoint(backend, options, () => Program.FixedNow, "v2.4-test", "zi-phase-e", null);

        Task<ZbaResponse> Send(string method, string path, string? token, string? json = null, string? idempKey = null)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (token is not null) headers["Authorization"] = "Bearer " + token;
            if (idempKey is not null) headers["Idempotency-Key"] = idempKey;
            var body = json is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(json);
            return endpoint.ProcessAsync(new ZbaRequest(method, path, string.Empty, headers, body, "203.0.113.10")).AsTask();
        }

        // 1. OpenAPI exports all 5 /zba/v1/execution-nodes* paths & schemas
        var oa = await Send("GET", "/zba/v1/openapi.json", "e-read-tok");
        var oaRoot = JsonDocument.Parse(oa.Body).RootElement;
        var paths = oaRoot.GetProperty("paths");
        var schemas = oaRoot.GetProperty("components").GetProperty("schemas");
        check(oa.Status == 200
            && paths.TryGetProperty("/zba/v1/execution-nodes", out _)
            && paths.TryGetProperty("/zba/v1/execution-nodes/pairings", out _)
            && paths.TryGetProperty("/zba/v1/execution-nodes/{nodeId}", out _)
            && paths.TryGetProperty("/zba/v1/execution-nodes/{nodeId}/kill", out _)
            && paths.TryGetProperty("/zba/v1/execution-nodes/kill-all", out _)
            && schemas.TryGetProperty("ZbaExecutionNodeListResponse", out _)
            && schemas.TryGetProperty("ZbaExecutionNodePairingResponse", out _),
            "Phase E OpenAPI exports all 5 /zba/v1/execution-nodes* routes and schemas");

        // 2. Disabled by default: Read allowed with enabled=false, Admin pairing denied with 403
        var disabledList = await Send("GET", "/zba/v1/execution-nodes", "e-read-tok");
        var disabledPairing = await Send("POST", "/zba/v1/execution-nodes/pairings", "e-admin-tok",
            """{"nodeId":"dev-1","ttlSeconds":120}""", idempKey: "e-pair-disabled");
        check(disabledList.Status == 200
            && !JsonDocument.Parse(disabledList.Body).RootElement.GetProperty("enabled").GetBoolean()
            && disabledPairing.Status == 403
            && Encoding.UTF8.GetString(disabledPairing.Body).Contains("execution_nodes_disabled", StringComparison.Ordinal),
            "Phase E GET returns enabled=false and POST /pairings fails closed (403 execution_nodes_disabled) when disabled");

        // 3. RBAC + Idempotency-Key enforcement when enabled
        backend.Enabled = true;
        check((await Send("POST", "/zba/v1/execution-nodes/pairings", "e-read-tok",
            """{"nodeId":"dev-1"}""", idempKey: "e-read-pair")).Status == 403,
            "Phase E ReadToken denied on POST /execution-nodes/pairings (403)");
        check((await Send("POST", "/zba/v1/execution-nodes/pairings", "e-admin-tok",
            """{"nodeId":"dev-1"}""")).Status == 400,
            "Phase E missing Idempotency-Key rejected on pairings (400)");

        // 4. Issue pairing -> toggle API -> kill single -> kill-all
        var issued = await Send("POST", "/zba/v1/execution-nodes/pairings", "e-admin-tok",
            """{"nodeId":"dev-1","ttlSeconds":120}""", idempKey: "e-pair-01");
        var issuedDoc = JsonDocument.Parse(issued.Body).RootElement;
        var replayed = await Send("POST", "/zba/v1/execution-nodes/pairings", "e-admin-tok",
            """{"nodeId":"dev-1","ttlSeconds":120}""", idempKey: "e-pair-01");
        check(issued.Status == 200
            && !string.IsNullOrEmpty(issuedDoc.GetProperty("pairingToken").GetString())
            && replayed.Status == 200
            && string.IsNullOrEmpty(JsonDocument.Parse(replayed.Body).RootElement.GetProperty("pairingToken").GetString()),
            "Phase E pairing returns one-time pairingToken once and redacts it on idempotent replay");

        var patched = await Send("PATCH", "/zba/v1/execution-nodes/dev-1", "e-admin-tok",
            """{"apiEnabled":false}""", idempKey: "e-patch-01");
        var killed = await Send("POST", "/zba/v1/execution-nodes/dev-1/kill", "e-admin-tok", "{}", idempKey: "e-kill-01");
        var killedAll = await Send("POST", "/zba/v1/execution-nodes/kill-all", "e-admin-tok", "{}", idempKey: "e-killall-01");
        check(patched.Status == 200
            && !JsonDocument.Parse(patched.Body).RootElement.GetProperty("apiEnabled").GetBoolean()
            && killed.Status == 200
            && JsonDocument.Parse(killed.Body).RootElement.GetProperty("killedCount").GetInt32() == 1
            && killedAll.Status == 200,
            "Phase E PATCH, POST /{nodeId}/kill, and POST /kill-all behave cleanly");
    }

    private sealed class InMemoryExecutionNodeZbaBackend : IZbaBackend
    {
        private readonly SyntheticZbaBackend _inner = new();
        private readonly Dictionary<string, ZbaExecutionNodePairingResponse> _pairings = new(StringComparer.Ordinal);
        private readonly HashSet<string> _disabledNodes = new(StringComparer.Ordinal);
        private bool _connected = true;
        public bool Enabled { get; set; }

        public ValueTask<ZbaHealth> GetHealthAsync(CancellationToken ct = default) => _inner.GetHealthAsync(ct);
        public ValueTask<ZbaStatus> GetStatusAsync(ConfigurationCaller c, CancellationToken ct = default) => _inner.GetStatusAsync(c, ct);
        public ValueTask<ZbaSessionPage> ListSessionsAsync(ConfigurationCaller c, string s, int l, string? cur, CancellationToken ct = default) => _inner.ListSessionsAsync(c, s, l, cur, ct);
        public ValueTask<ZbaSessionEnsureResult> EnsureSessionAsync(ConfigurationCaller c, string s, CancellationToken ct = default) => _inner.EnsureSessionAsync(c, s, ct);
        public ValueTask<ConfigurationReadResult> ReadConfigurationAsync(ConfigurationCaller c, ConfigurationReadKind k, CancellationToken ct = default) => _inner.ReadConfigurationAsync(c, k, ct);
        public ValueTask<ConfigurationSaveResult> SaveConfigurationAsync(ConfigurationCaller c, ZbaConfigurationSaveRequest r, CancellationToken ct = default) => _inner.SaveConfigurationAsync(c, r, ct);
        public ValueTask<ConfigurationFindResult> FindConfigurationAsync(ConfigurationCaller c, ConfigurationOperationKey k, CancellationToken ct = default) => _inner.FindConfigurationAsync(c, k, ct);
        public ValueTask<ManagedPage> ListCapabilitiesAsync(ConfigurationCaller c, ManagedPageRequest r, CancellationToken ct = default) => _inner.ListCapabilitiesAsync(c, r, ct);
        public ValueTask<ManagedInspectResult> InspectCapabilityAsync(ConfigurationCaller c, ManagedObjectKey k, CancellationToken ct = default) => _inner.InspectCapabilityAsync(c, k, ct);
        public ValueTask<ManagedValidationResult> ValidateCapabilityAsync(ConfigurationCaller c, ZbaConfigurationValidationRequest r, CancellationToken ct = default) => _inner.ValidateCapabilityAsync(c, r, ct);
        public ValueTask<ManagedOperationResult> ExecuteCapabilityAsync(ConfigurationCaller c, ManagedExecuteRequest r, CancellationToken ct = default) => _inner.ExecuteCapabilityAsync(c, r, ct);
        public ValueTask<ManagedOperationResult> QueryCapabilityAsync(ConfigurationCaller c, ManagedOperationKey k, CancellationToken ct = default) => _inner.QueryCapabilityAsync(c, k, ct);
        public ValueTask<ManagedCancellationResult> CancelCapabilityAsync(ConfigurationCaller c, ManagedOperationKey k, CancellationToken ct = default) => _inner.CancelCapabilityAsync(c, k, ct);
        public ValueTask<ZbaTaskAccepted> SubmitTaskAsync(ConfigurationCaller c, ZbaTaskSubmission s, string k, CancellationToken ct = default) => _inner.SubmitTaskAsync(c, s, k, ct);
        public ValueTask<ZbaTaskPage> ListTasksAsync(ConfigurationCaller c, int l, string? cur, CancellationToken ct = default) => _inner.ListTasksAsync(c, l, cur, ct);
        public ValueTask<ZbaTaskSummary?> GetTaskAsync(ConfigurationCaller c, string id, CancellationToken ct = default) => _inner.GetTaskAsync(c, id, ct);
        public ValueTask<ZbaTaskResult?> GetTaskResultAsync(ConfigurationCaller c, string id, CancellationToken ct = default) => _inner.GetTaskResultAsync(c, id, ct);
        public ValueTask<ZbaTaskFindResult> FindTaskAsync(ConfigurationCaller c, string k, CancellationToken ct = default) => _inner.FindTaskAsync(c, k, ct);
        public ValueTask<ZbaTaskCancelResult> CancelTaskAsync(ConfigurationCaller c, string id, CancellationToken ct = default) => _inner.CancelTaskAsync(c, id, ct);
        public ValueTask<IReadOnlyList<ZbaApprovalSummary>> ListApprovalsAsync(ConfigurationCaller c, CancellationToken ct = default) => _inner.ListApprovalsAsync(c, ct);
        public ValueTask<ZbaApprovalDecisionResult> DecideApprovalAsync(ConfigurationCaller c, string id, bool a, CancellationToken ct = default) => _inner.DecideApprovalAsync(c, id, a, ct);
        public ValueTask<ZbaEventPage> ReadEventsAsync(ConfigurationCaller c, long a, int l, CancellationToken ct = default) => _inner.ReadEventsAsync(c, a, l, ct);
        public ValueTask<ZbaPluginCatalog> ListPluginCatalogAsync(ConfigurationCaller c, string? q, string? cat, CancellationToken ct = default) => _inner.ListPluginCatalogAsync(c, q, cat, ct);
        public ValueTask<ZbaInstalledPlugins> ListInstalledPluginsAsync(ConfigurationCaller c, CancellationToken ct = default) => _inner.ListInstalledPluginsAsync(c, ct);
        public ValueTask<ZbaPluginSourceResolution> ResolvePluginSourceAsync(ConfigurationCaller c, string u, CancellationToken ct = default) => _inner.ResolvePluginSourceAsync(c, u, ct);
        public ValueTask<ZbaPluginOperationResult> InstallPluginAsync(ConfigurationCaller c, ZbaPluginMutationRequest r, CancellationToken ct = default) => _inner.InstallPluginAsync(c, r, ct);
        public ValueTask<ZbaPluginOperationResult> UpdatePluginAsync(ConfigurationCaller c, ZbaPluginMutationRequest r, CancellationToken ct = default) => _inner.UpdatePluginAsync(c, r, ct);
        public ValueTask<ZbaPluginOperationResult> UninstallPluginAsync(ConfigurationCaller c, string id, ZbaPluginUninstallRequest r, CancellationToken ct = default) => _inner.UninstallPluginAsync(c, id, r, ct);
        public ValueTask<ZbaPluginOperationResult> FindPluginOperationAsync(ConfigurationCaller c, string k, CancellationToken ct = default) => _inner.FindPluginOperationAsync(c, k, ct);
        public ValueTask<ZbaPluginSettings> ReadPluginSettingsAsync(ConfigurationCaller c, string id, CancellationToken ct = default) => _inner.ReadPluginSettingsAsync(c, id, ct);
        public ValueTask<ZbaPluginSettings> SavePluginSettingsAsync(ConfigurationCaller c, string id, ZbaPluginSettingsSaveRequest r, CancellationToken ct = default) => _inner.SavePluginSettingsAsync(c, id, r, ct);
        public ValueTask<ZbaProviderModels> ListProviderModelsAsync(ConfigurationCaller c, string k, CancellationToken ct = default) => _inner.ListProviderModelsAsync(c, k, ct);

        public ValueTask<ZbaExecutionNodeListResponse> ListExecutionNodesAsync(ConfigurationCaller caller, CancellationToken ct = default)
        {
            if (!Enabled)
                return ValueTask.FromResult(new ZbaExecutionNodeListResponse(false, string.Empty, []));
            var list = new[]
            {
                new ZbaExecutionNodeSummary("dev-1", "node:dev-1", _connected, 1, !_disabledNodes.Contains("dev-1"), "Linux", "Arm64", "sh", "/work", 0, Program.FixedNow, Program.FixedNow),
            };
            return ValueTask.FromResult(new ZbaExecutionNodeListResponse(true, new string('a', 64), list));
        }

        public ValueTask<ZbaExecutionNodePairingResponse> CreateExecutionNodePairingAsync(
            ConfigurationCaller caller, ZbaExecutionNodePairingRequest request, string idempotencyKey, CancellationToken ct = default)
        {
            if (!Enabled)
                throw new ZbaBackendException(403, "execution_nodes_disabled", "disabled");
            if (_pairings.TryGetValue(idempotencyKey, out var cached))
                return ValueTask.FromResult(cached with { PairingToken = string.Empty });
            var res = new ZbaExecutionNodePairingResponse("pair-1", request.NodeId, "pair-tok-once", new string('a', 64), Program.FixedNow.AddSeconds(120));
            _pairings[idempotencyKey] = res with { PairingToken = string.Empty };
            return ValueTask.FromResult(res);
        }

        public ValueTask<ZbaExecutionNodeSummary> UpdateExecutionNodeAsync(
            ConfigurationCaller caller, string nodeId, ZbaExecutionNodePatchRequest request, string idempotencyKey, CancellationToken ct = default)
        {
            if (!Enabled) throw new ZbaBackendException(403, "execution_nodes_disabled", "disabled");
            if (request.ApiEnabled == false) _disabledNodes.Add(nodeId);
            else if (request.ApiEnabled == true) _disabledNodes.Remove(nodeId);
            return ValueTask.FromResult(new ZbaExecutionNodeSummary(nodeId, $"node:{nodeId}", _connected, 1, !_disabledNodes.Contains(nodeId), "Linux", "Arm64", "sh", "/work", 0, Program.FixedNow, Program.FixedNow));
        }

        public ValueTask<ZbaExecutionNodeKillResponse> KillExecutionNodeAsync(
            ConfigurationCaller caller, string nodeId, string idempotencyKey, CancellationToken ct = default)
        {
            if (!Enabled) throw new ZbaBackendException(403, "execution_nodes_disabled", "disabled");
            _connected = false;
            return ValueTask.FromResult(new ZbaExecutionNodeKillResponse(true, 1, 1, nodeId));
        }

        public ValueTask<ZbaExecutionNodeKillResponse> KillAllExecutionNodesAsync(
            ConfigurationCaller caller, string idempotencyKey, CancellationToken ct = default)
            => ValueTask.FromResult(new ZbaExecutionNodeKillResponse(true, _connected ? 1 : 0, 0));
    }
}
