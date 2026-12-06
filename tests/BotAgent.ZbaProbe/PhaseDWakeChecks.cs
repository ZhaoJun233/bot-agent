using System.Text;
using System.Text.Json;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Management;
using BotAgent.Panel;

namespace BotAgent.ZbaProbe;

internal static class PhaseDWakeChecks
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var backend = new InMemoryWakeZbaBackend();
        var options = new ZbaOptions { AdminToken = "d-admin-tok", ReadToken = "d-read-tok" };
        var endpoint = new ZbaEndpoint(backend, options, () => Program.FixedNow, "v2.3-test", "zi-phase-d", null);

        Task<ZbaResponse> Send(string method, string path, string? token, string? json = null, string? idempKey = null, Dictionary<string, string>? extraHeaders = null)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (token is not null) headers["Authorization"] = "Bearer " + token;
            if (idempKey is not null) headers["Idempotency-Key"] = idempKey;
            if (extraHeaders is not null)
            {
                foreach (var kv in extraHeaders) headers[kv.Key] = kv.Value;
            }
            var body = json is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(json);
            return endpoint.ProcessAsync(new ZbaRequest(method, path, string.Empty, headers, body, "203.0.113.10")).AsTask();
        }

        // 1. OpenAPI exports all 6 /zba/v1/wakes* paths & schemas
        var oa = await Send("GET", "/zba/v1/openapi.json", "d-read-tok");
        var oaRoot = JsonDocument.Parse(oa.Body).RootElement;
        var paths = oaRoot.GetProperty("paths");
        var schemas = oaRoot.GetProperty("components").GetProperty("schemas");
        check(oa.Status == 200
            && paths.TryGetProperty("/zba/v1/wakes", out _)
            && paths.TryGetProperty("/zba/v1/wakes/{id}", out _)
            && paths.TryGetProperty("/zba/v1/wakes/{id}/rotate-secret", out _)
            && paths.TryGetProperty("/zba/v1/wakes/{id}/trigger", out _)
            && schemas.TryGetProperty("ZbaWakeCreateResponse", out _)
            && schemas.TryGetProperty("ZbaWakeTriggerResponse", out _),
            "Phase D OpenAPI exports all 6 /zba/v1/wakes* routes and schemas");

        // 2. Admin-only management & Idempotency-Key guard
        check((await Send("GET", "/zba/v1/wakes", "d-read-tok")).Status == 403,
            "Phase D ReadToken denied on GET /zba/v1/wakes (403)");
        check((await Send("POST", "/zba/v1/wakes", "d-admin-tok",
            """{"targetSessionId":"ws-1","displayName":"H1","authMode":"bearer"}""")).Status == 400,
            "Phase D missing Idempotency-Key rejected on create (400)");

        // 3. Create returns disabled by default & one-time secret; list never returns plaintext secret
        var created = await Send("POST", "/zba/v1/wakes", "d-admin-tok",
            """{"targetSessionId":"ws-1","displayName":"H1","authMode":"bearer"}""", idempKey: "d-create-1");
        var createdText = Encoding.UTF8.GetString(created.Body);
        var createdDoc = JsonDocument.Parse(createdText).RootElement;
        var epId = createdDoc.GetProperty("endpoint").GetProperty("endpointId").GetString()!;
        var rawSecret = createdDoc.GetProperty("secret").GetString()!;
        check(created.Status == 200
            && createdDoc.GetProperty("endpoint").GetProperty("enabled").GetBoolean() == false
            && rawSecret.StartsWith("wk_", StringComparison.Ordinal),
            "Phase D POST /wakes creates disabled-by-default endpoint and returns one-time secret");

        var list = await Send("GET", "/zba/v1/wakes", "d-admin-tok");
        var listText = Encoding.UTF8.GetString(list.Body);
        check(list.Status == 200
            && !listText.Contains(rawSecret, StringComparison.Ordinal)
            && listText.Contains("wk_****", StringComparison.Ordinal),
            "Phase D GET /wakes never leaks plaintext secret");

        // 4. Trigger rejects ZBA AdminToken & ReadToken (via Authorization: Bearer AND X-Wake-Secret), rejects oversized payload (413), disabled (403), then accepts endpoint secret (200)
        var zbaTokenTrigger = await Send("POST", $"/zba/v1/wakes/{epId}/trigger", "d-admin-tok", """{"text":"hi"}""");
        var zbaReadTrigger = await Send("POST", $"/zba/v1/wakes/{epId}/trigger", "d-read-tok", """{"text":"hi"}""");
        var zbaHeaderAdminTrigger = await Send("POST", $"/zba/v1/wakes/{epId}/trigger", null, """{"text":"hi"}""",
            extraHeaders: new Dictionary<string, string> { ["X-Wake-Secret"] = "d-admin-tok" });
        var zbaHeaderReadTrigger = await Send("POST", $"/zba/v1/wakes/{epId}/trigger", null, """{"text":"hi"}""",
            extraHeaders: new Dictionary<string, string> { ["x-wake-secret"] = "d-read-tok" });
        check(zbaTokenTrigger.Status == 403
            && Encoding.UTF8.GetString(zbaTokenTrigger.Body).Contains("zba_token_forbidden_on_wake")
            && zbaReadTrigger.Status == 403
            && zbaHeaderAdminTrigger.Status == 403
            && Encoding.UTF8.GetString(zbaHeaderAdminTrigger.Body).Contains("zba_token_forbidden_on_wake")
            && zbaHeaderReadTrigger.Status == 403
            && Encoding.UTF8.GetString(zbaHeaderReadTrigger.Body).Contains("zba_token_forbidden_on_wake"),
            "Phase D /wakes/{id}/trigger rejects ZBA AdminToken and ReadToken across Bearer and X-Wake-Secret (403 zba_token_forbidden_on_wake)");

        var tooLarge = await Send("POST", $"/zba/v1/wakes/{epId}/trigger", rawSecret,
            "{\"text\":\"" + new string('a', WakePolicy.MaxPayloadBytes + 16) + "\"}");
        check(tooLarge.Status == 413, "Phase D /wakes/{id}/trigger rejects oversized payload (413)");

        var trigDisabled = await Send("POST", $"/zba/v1/wakes/{epId}/trigger", rawSecret, """{"text":"hi"}""");
        check(trigDisabled.Status == 403, "Phase D disabled wake trigger returns 403");

        var enabledResp = await Send("PATCH", $"/zba/v1/wakes/{epId}", "d-admin-tok",
            """{"enabled":true}""", idempKey: "d-patch-1");
        check(enabledResp.Status == 200, "Phase D PATCH /wakes/{id} enables wake endpoint");

        var wrongSecret = await Send("POST", $"/zba/v1/wakes/{epId}/trigger", "wk_wrong_secret", """{"text":"hi"}""");
        var okTrigger = await Send("POST", $"/zba/v1/wakes/{epId}/trigger", rawSecret, """{"text":"hi"}""");
        check(wrongSecret.Status == 401 && okTrigger.Status == 200
            && JsonDocument.Parse(okTrigger.Body).RootElement.GetProperty("accepted").GetBoolean(),
            "Phase D /wakes/{id}/trigger enforces independent endpoint secret (401 invalid, 200 valid)");

        // 5. Rotate & Delete
        var rot = await Send("POST", $"/zba/v1/wakes/{epId}/rotate-secret", "d-admin-tok", "{}", idempKey: "d-rotate-01");
        check(rot.Status == 200, $"Phase D rotate-secret returns 200 (status={rot.Status}, body={Encoding.UTF8.GetString(rot.Body)})");
        var newSecret = JsonDocument.Parse(rot.Body).RootElement.GetProperty("secret").GetString()!;
        var oldAfterRot = await Send("POST", $"/zba/v1/wakes/{epId}/trigger", rawSecret, """{"text":"hi"}""");
        var newAfterRot = await Send("POST", $"/zba/v1/wakes/{epId}/trigger", newSecret, """{"text":"hi"}""");
        var del = await Send("DELETE", $"/zba/v1/wakes/{epId}", "d-admin-tok", idempKey: "d-delete-01");
        check(rot.Status == 200 && newSecret != rawSecret
            && oldAfterRot.Status == 401 && newAfterRot.Status == 200 && del.Status == 200,
            "Phase D rotate-secret invalidates old secret immediately and DELETE removes wake endpoint");
    }

    private sealed class InMemoryWakeZbaBackend : IZbaBackend
    {
        private readonly SyntheticZbaBackend _inner = new();
        private bool _enabled;
        private string _secret = "wk_initial_secret_0123456789abcdef";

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
        public ValueTask<ZbaEventPage> ReadEventsAsync(ConfigurationCaller c, long after, int limit, CancellationToken ct = default) => _inner.ReadEventsAsync(c, after, limit, ct);
        public ValueTask<ZbaPluginCatalog> ListPluginCatalogAsync(ConfigurationCaller c, string? q, string? cat, CancellationToken ct = default) => _inner.ListPluginCatalogAsync(c, q, cat, ct);
        public ValueTask<ZbaInstalledPlugins> ListInstalledPluginsAsync(ConfigurationCaller c, CancellationToken ct = default) => _inner.ListInstalledPluginsAsync(c, ct);
        public ValueTask<ZbaPluginSourceResolution> ResolvePluginSourceAsync(ConfigurationCaller c, string u, CancellationToken ct = default) => _inner.ResolvePluginSourceAsync(c, u, ct);
        public ValueTask<ZbaPluginOperationResult> InstallPluginAsync(ConfigurationCaller c, ZbaPluginMutationRequest r, CancellationToken ct = default) => _inner.InstallPluginAsync(c, r, ct);
        public ValueTask<ZbaPluginOperationResult> UpdatePluginAsync(ConfigurationCaller c, ZbaPluginMutationRequest r, CancellationToken ct = default) => _inner.UpdatePluginAsync(c, r, ct);
        public ValueTask<ZbaPluginOperationResult> UninstallPluginAsync(ConfigurationCaller c, string id, ZbaPluginUninstallRequest r, CancellationToken ct = default) => _inner.UninstallPluginAsync(c, id, r, ct);
        public ValueTask<ZbaPluginOperationResult> FindPluginOperationAsync(ConfigurationCaller c, string k, CancellationToken ct = default) => _inner.FindPluginOperationAsync(c, k, ct);
        public ValueTask<ZbaPluginSettings> ReadPluginSettingsAsync(ConfigurationCaller c, string id, CancellationToken ct = default) => _inner.ReadPluginSettingsAsync(c, id, ct);
        public ValueTask<ZbaPluginSettings> SavePluginSettingsAsync(ConfigurationCaller c, string id, ZbaPluginSettingsSaveRequest r, CancellationToken ct = default) => _inner.SavePluginSettingsAsync(c, id, r, ct);
        public ValueTask<ZbaProviderModels> ListProviderModelsAsync(ConfigurationCaller c, string pk, CancellationToken ct = default) => _inner.ListProviderModelsAsync(c, pk, ct);

        private ZbaWakeEndpointSummary Summary() => new(
            "wk-d1", "ws-1", "H1", "bearer", "wk_****", _enabled, 10, 3000, 32, null, 0, Program.FixedNow, Program.FixedNow);

        public ValueTask<ZbaWakeListResponse> ListWakesAsync(ConfigurationCaller c, string? targetSessionId, CancellationToken ct = default)
            => ValueTask.FromResult(new ZbaWakeListResponse([Summary()]));

        public ValueTask<ZbaWakeCreateResponse> CreateWakeAsync(ConfigurationCaller c, ZbaWakeCreateRequest r, string k, CancellationToken ct = default)
            => ValueTask.FromResult(new ZbaWakeCreateResponse(Summary(), _secret));

        public ValueTask<ZbaWakeEndpointSummary> UpdateWakeAsync(ConfigurationCaller c, string id, ZbaWakeUpdateRequest r, string k, CancellationToken ct = default)
        {
            if (r.Enabled.HasValue) _enabled = r.Enabled.Value;
            return ValueTask.FromResult(Summary());
        }

        public ValueTask<ZbaWakeDeleteResponse> DeleteWakeAsync(ConfigurationCaller c, string id, string k, CancellationToken ct = default)
            => ValueTask.FromResult(new ZbaWakeDeleteResponse(true, id));

        public ValueTask<ZbaWakeRotateSecretResponse> RotateWakeSecretAsync(ConfigurationCaller c, string id, string k, CancellationToken ct = default)
        {
            _secret = "wk_rotated_secret_0123456789abcdef";
            return ValueTask.FromResult(new ZbaWakeRotateSecretResponse(Summary(), _secret));
        }

        public ValueTask<(int HttpStatus, string Code, string? BatchId)> TriggerWakeAsync(
            string endpointId, string rawBody, IReadOnlyDictionary<string, string> headers, CancellationToken ct = default)
        {
            if (!_enabled) return ValueTask.FromResult((403, "wake_disabled", (string?)null));
            var ok = headers.TryGetValue("Authorization", out var auth) && auth == "Bearer " + _secret;
            return ValueTask.FromResult(ok ? (200, "accepted", (string?)"wb-1") : (401, "wake_unauthorized", (string?)null));
        }
    }
}
