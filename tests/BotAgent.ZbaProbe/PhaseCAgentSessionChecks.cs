using System.Text;
using System.Text.Json;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Management;
using BotAgent.Panel;

namespace BotAgent.ZbaProbe;

internal static class PhaseCAgentSessionChecks
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var backend = new InMemoryAgentZbaBackend();
        var options = new ZbaOptions { AdminToken = "c-admin-tok", ReadToken = "c-read-tok" };
        var endpoint = new ZbaEndpoint(backend, options, () => Program.FixedNow, "v2.2-test", "zi-phase-c", null);

        Task<ZbaResponse> Send(string method, string path, string token, string? json = null, string? query = "", string? idempKey = null)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Authorization"] = "Bearer " + token,
            };
            if (idempKey is not null) headers["Idempotency-Key"] = idempKey;
            var body = json is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(json);
            return endpoint.ProcessAsync(new ZbaRequest(method, path, query ?? string.Empty, headers, body, "203.0.113.10")).AsTask();
        }

        // 1. OpenAPI includes all /zba/v1/agent/* paths
        var oa = await Send("GET", "/zba/v1/openapi.json", "c-read-tok");
        var oaRoot = JsonDocument.Parse(oa.Body).RootElement;
        var oaJson = oaRoot.GetProperty("paths");
        var oaSchemas = oaRoot.GetProperty("components").GetProperty("schemas");
        check(oa.Status == 200
            && oaJson.TryGetProperty("/zba/v1/agent/sessions", out _)
            && oaJson.TryGetProperty("/zba/v1/agent/sessions/search", out _)
            && oaJson.TryGetProperty("/zba/v1/agent/sessions/default-approval-mode", out _)
            && oaJson.TryGetProperty("/zba/v1/agent/sessions/{id}/approval-mode", out _)
            && oaJson.TryGetProperty("/zba/v1/agent/sessions/{id}/target", out _)
            && oaJson.TryGetProperty("/zba/v1/agent/directories", out _)
            && oaJson.TryGetProperty("/zba/v1/agent/sessions/{id}/stream", out _)
            && oaJson.TryGetProperty("/zba/v1/agent/sessions/{id}/rollout", out _)
            && oaJson.TryGetProperty("/zba/v1/agent/sessions/{id}/subagents/{childId}/control", out _)
            && oaSchemas.GetProperty("ZbaAgentSessionSummary").GetProperty("properties").TryGetProperty("cwd", out _)
            && oaSchemas.TryGetProperty("ZbaAgentStreamFrame", out _)
            && oaSchemas.GetProperty("ZbaSubagentSummary").GetProperty("properties").TryGetProperty("approvalMode", out _)
            && oaSchemas.GetProperty("ZbaApprovalSummary").GetProperty("properties").TryGetProperty("parentSessionId", out _),
            "Phase C + Harness Phase 1 OpenAPI exports all /zba/v1/agent/* contracts and fields");

        // 2. Auth & idempotency enforcement
        check((await Send("POST", "/zba/v1/agent/sessions", "c-read-tok", "{}", idempKey: "c-key-read")).Status == 403,
            "Phase C read token denied on POST /zba/v1/agent/sessions (403)");
        check((await Send("POST", "/zba/v1/agent/sessions", "c-admin-tok", "{}")).Status == 400,
            "Phase C missing Idempotency-Key rejected (400)");

        // 3. Scope isolation & limit <= 200 enforcement
        var badScopeList = await Send("GET", "/zba/v1/agent/sessions", "c-read-tok", query: "?scopeKind=chat_agent");
        check(badScopeList.Status == 403 && Encoding.UTF8.GetString(badScopeList.Body).Contains("scope_not_allowed"),
            "Phase C GET /agent/sessions rejects chat_agent scope (403 scope_not_allowed)");

        var badSearch = await Send("POST", "/zba/v1/agent/sessions/search", "c-read-tok",
            """{"query":"hello","scopeKind":"chat_agent","limit":10}""");
        check(badSearch.Status == 403 && Encoding.UTF8.GetString(badSearch.Body).Contains("scope_not_allowed"),
            "Phase C POST /agent/sessions/search rejects chat_agent scope (403)");

        var overLimitSearch = await Send("POST", "/zba/v1/agent/sessions/search", "c-read-tok",
            """{"query":"hello","scopeKind":"workspace_owner","limit":201}""");
        check(overLimitSearch.Status == 400 && Encoding.UTF8.GetString(overLimitSearch.Body).Contains("invalid_limit"),
            "Phase C search rejects limit > 200 (400 invalid_limit)");

        var overLimitRollout = await Send("GET", "/zba/v1/agent/sessions/s-1/rollout", "c-read-tok", query: "?limit=201");
        check(overLimitRollout.Status == 400 && Encoding.UTF8.GetString(overLimitRollout.Body).Contains("invalid_limit"),
            "Phase C rollout pagination rejects limit > 200 (400 invalid_limit)");

        // 4. Create, prompt, busy 409, inputs enqueue/edit/promote/reorder/delete, compact, fork, archive/restore, subagents
        var created = await Send("POST", "/zba/v1/agent/sessions", "c-admin-tok", """{"title":"Console Session"}""", idempKey: "c-create-01");
        var promptOk = await Send("POST", "/zba/v1/agent/sessions/s-1/prompt", "c-admin-tok", """{"text":"Inspect logs"}""", idempKey: "c-prompt-01");
        var promptBusy = await Send("POST", "/zba/v1/agent/sessions/s-1/prompt", "c-admin-tok", """{"text":"Overlap"}""", idempKey: "c-prompt-02");
        check(created.Status == 200 && promptOk.Status == 200 && promptBusy.Status == 409,
            "Phase C session create/prompt succeed and concurrent prompt returns 409 session_busy");

        var enq = await Send("POST", "/zba/v1/agent/sessions/s-1/inputs", "c-admin-tok",
            """{"kind":"followup","text":"Follow up text"}""", idempKey: "c-input-01");
        var upd = await Send("PATCH", "/zba/v1/agent/sessions/s-1/inputs/in-1", "c-admin-tok",
            """{"text":"Edited text","promoteToSteer":true}""", idempKey: "c-input-02");
        var reord = await Send("POST", "/zba/v1/agent/sessions/s-1/inputs/reorder", "c-admin-tok",
            """{"orderedInputIds":["in-1"]}""", idempKey: "c-input-03");
        var del = await Send("DELETE", "/zba/v1/agent/sessions/s-1/inputs/in-1", "c-admin-tok", idempKey: "c-input-04");
        check(enq.Status == 200 && upd.Status == 200 && reord.Status == 200 && del.Status == 200,
            "Phase C input queue enqueue, PATCH edit+promote, reorder, and DELETE succeed");

        var cmp = await Send("POST", "/zba/v1/agent/sessions/s-1/compact", "c-admin-tok", "{}", idempKey: "c-cmp-01");
        var frk = await Send("POST", "/zba/v1/agent/sessions/s-1/fork", "c-admin-tok", """{"title":"Forked"}""", idempKey: "c-frk-01");
        var arc = await Send("POST", "/zba/v1/agent/sessions/s-1/archive", "c-admin-tok", "{}", idempKey: "c-arc-01");
        var rst = await Send("POST", "/zba/v1/agent/sessions/s-1/restore", "c-admin-tok", "{}", idempKey: "c-rst-01");
        var subList = await Send("GET", "/zba/v1/agent/sessions/s-1/subagents", "c-read-tok");
        var subCtrl = await Send("POST", "/zba/v1/agent/sessions/s-1/subagents/sub-1/control", "c-admin-tok",
            """{"action":"stop"}""", idempKey: "c-sub-01");
        check(cmp.Status == 200 && frk.Status == 200 && arc.Status == 200 && rst.Status == 200
            && subList.Status == 200 && subCtrl.Status == 200,
            "Phase C compact, fork, archive/restore, and subagents list/control succeed");

        // 5. Phase 1 approval-mode & default-approval-mode contracts (positive + Fail-Closed)
        check((await Send("PATCH", "/zba/v1/agent/sessions/s-1/approval-mode", "c-read-tok", """{"approvalMode":"full_access"}""", idempKey: "c-app-read")).Status == 403,
            "Phase 1 read token denied on PATCH /approval-mode (403)");
        check((await Send("PATCH", "/zba/v1/agent/sessions/s-1/approval-mode", "c-admin-tok", """{"approvalMode":"full_access"}""")).Status == 400,
            "Phase 1 missing Idempotency-Key rejected on PATCH /approval-mode (400)");
        var badMode = await Send("PATCH", "/zba/v1/agent/sessions/s-1/approval-mode", "c-admin-tok",
            """{"approvalMode":"task_pre_gate"}""", idempKey: "c-app-bad");
        check(badMode.Status == 400 && Encoding.UTF8.GetString(badMode.Body).Contains("invalid_approval_mode"),
            "Phase 1 rejects non-workspace approvalMode fail-closed (400 invalid_approval_mode)");
        var patchModeOk = await Send("PATCH", "/zba/v1/agent/sessions/s-1/approval-mode", "c-admin-tok",
            """{"approvalMode":"full_access"}""", idempKey: "c-app-ok");
        var patchDefOk = await Send("PATCH", "/zba/v1/agent/sessions/default-approval-mode", "c-admin-tok",
            """{"approvalMode":"full_access"}""", idempKey: "c-def-ok");
        check(patchModeOk.Status == 200 && Encoding.UTF8.GetString(patchModeOk.Body).Contains("full_access")
            && patchDefOk.Status == 200 && Encoding.UTF8.GetString(patchDefOk.Body).Contains("full_access"),
            "Phase 1 admin PATCH /approval-mode & /default-approval-mode succeed");

        var subPatchFull = await Send("PATCH", "/zba/v1/agent/sessions/sub-1/approval-mode", "c-admin-tok",
            """{"approvalMode":"full_access"}""", idempKey: "c-app-sub-fa");
        var subPatchTl = await Send("PATCH", "/zba/v1/agent/sessions/sub-1/approval-mode", "c-admin-tok",
            """{"approvalMode":"tool_level"}""", idempKey: "c-app-sub-tl");
        check(subPatchFull.Status == 403 && Encoding.UTF8.GetString(subPatchFull.Body).Contains("scope_not_allowed")
            && subPatchTl.Status == 403 && Encoding.UTF8.GetString(subPatchTl.Body).Contains("scope_not_allowed"),
            "Round1 fix: PATCH /approval-mode rejects subagent scope fail-closed (403 scope_not_allowed)");

        var idempReplay = await Send("PATCH", "/zba/v1/agent/sessions/s-1/approval-mode", "c-admin-tok",
            """{"approvalMode":"full_access"}""", idempKey: "c-app-ok");
        var idempConflictMode = await Send("PATCH", "/zba/v1/agent/sessions/s-1/approval-mode", "c-admin-tok",
            """{"approvalMode":"tool_level"}""", idempKey: "c-app-ok");
        var idempConflictSess = await Send("PATCH", "/zba/v1/agent/sessions/s-2/approval-mode", "c-admin-tok",
            """{"approvalMode":"full_access"}""", idempKey: "c-app-ok");
        var defConflict = await Send("PATCH", "/zba/v1/agent/sessions/default-approval-mode", "c-admin-tok",
            """{"approvalMode":"tool_level"}""", idempKey: "c-def-ok");
        check(idempReplay.Status == 200
            && idempConflictMode.Status == 409 && Encoding.UTF8.GetString(idempConflictMode.Body).Contains("idempotency_conflict")
            && idempConflictSess.Status == 409 && Encoding.UTF8.GetString(idempConflictSess.Body).Contains("idempotency_conflict")
            && defConflict.Status == 409 && Encoding.UTF8.GetString(defConflict.Body).Contains("idempotency_conflict"),
            "Round1 fix: approval-mode & default-approval-mode idempotency keys fingerprint target session/mode (409 on conflict)");

        // 6. Harness Phase 1 directory probe & idle target hot-switch contracts (positive + Fail-Closed)
        check((await Send("GET", "/zba/v1/agent/directories", "c-read-tok", query: "?targetId=local.container")).Status == 403,
            "Harness Phase 1 read token denied on GET /zba/v1/agent/directories (403)");
        check((await Send("GET", "/zba/v1/agent/directories", "c-admin-tok", query: "?targetId=local.container&bogus=1")).Status == 400,
            "Harness Phase 1 unknown query param rejected on GET /zba/v1/agent/directories (400)");
        var dirsOk = await Send("GET", "/zba/v1/agent/directories", "c-admin-tok", query: "?targetId=local.container&path=/workspace");
        check(dirsOk.Status == 200 && Encoding.UTF8.GetString(dirsOk.Body).Contains("\"currentPath\":\"/workspace\""),
            "Harness Phase 1 admin GET /zba/v1/agent/directories succeeds");

        check((await Send("PATCH", "/zba/v1/agent/sessions/s-idle/target", "c-read-tok", """{"targetId":"local.container","cwd":"/workspace"}""", idempKey: "t-target-read")).Status == 403,
            "Harness Phase 1 read token denied on PATCH /target (403)");
        check((await Send("PATCH", "/zba/v1/agent/sessions/s-idle/target", "c-admin-tok", """{"targetId":"local.container","cwd":"/workspace"}""")).Status == 400,
            "Harness Phase 1 missing Idempotency-Key rejected on PATCH /target (400)");
        var targetIdleOk = await Send("PATCH", "/zba/v1/agent/sessions/s-idle/target", "c-admin-tok",
            """{"targetId":"node:remote-1","cwd":"/srv/app"}""", idempKey: "t-target-idle-ok");
        var targetBusy = await Send("PATCH", "/zba/v1/agent/sessions/s-1/target", "c-admin-tok",
            """{"targetId":"node:remote-1","cwd":"/srv/app"}""", idempKey: "t-target-busy");
        var targetSub = await Send("PATCH", "/zba/v1/agent/sessions/sub-1/target", "c-admin-tok",
            """{"targetId":"local.container","cwd":"/workspace"}""", idempKey: "t-target-sub");
        var targetConflict = await Send("PATCH", "/zba/v1/agent/sessions/s-idle/target", "c-admin-tok",
            """{"targetId":"local.container","cwd":"/other"}""", idempKey: "t-target-idle-ok");
        check(targetIdleOk.Status == 200
            && Encoding.UTF8.GetString(targetIdleOk.Body).Contains("\"targetId\":\"node:remote-1\"")
            && Encoding.UTF8.GetString(targetIdleOk.Body).Contains("\"cwd\":\"/srv/app\"")
            && targetBusy.Status == 409 && Encoding.UTF8.GetString(targetBusy.Body).Contains("session_busy")
            && targetSub.Status == 403 && Encoding.UTF8.GetString(targetSub.Body).Contains("scope_not_allowed")
            && targetConflict.Status == 409 && Encoding.UTF8.GetString(targetConflict.Body).Contains("idempotency_conflict"),
            "Harness Phase 1 PATCH /target supports idle switch and enforces 409 session_busy / 403 scope / 409 idempotency_conflict");

        // 7. Harness Phase 2 Bearer-SSE stream endpoint & Fail-Closed auth contracts
        check((await Send("GET", "/zba/v1/agent/sessions/s-1/stream", "c-read-tok")).Status == 403,
            "Harness Phase 2 read token denied on GET /agent/sessions/{id}/stream (403 forbidden)");
        var noAuthStream = await endpoint.ProcessAsync(new ZbaRequest(
            "GET", "/zba/v1/agent/sessions/s-1/stream", string.Empty,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), [], "203.0.113.10"));
        check(noAuthStream.Status == 401,
            "Harness Phase 2 missing Bearer token rejected on GET /stream (401 unauthorized)");
        const string forbiddenQueryKey = "token";
        check((await Send("GET", "/zba/v1/agent/sessions/s-1/stream", "c-admin-tok", query: $"?{forbiddenQueryKey}={options.AdminToken}")).Status == 400,
            "Harness Phase 2 URL query token rejected on GET /stream (400 unknown_query_parameter)");
        check((await Send("GET", "/zba/v1/agent/sessions/s-1/stream", "c-admin-tok", query: "?afterSeq=-1")).Status == 400,
            "Harness Phase 2 negative afterSeq rejected on GET /stream (400 invalid_afterSeq)");
        var streamOk = await Send("GET", "/zba/v1/agent/sessions/s-1/stream", "c-admin-tok", query: "?afterSeq=0");
        check(streamOk.Status == 200 && streamOk.ContentType.StartsWith("text/event-stream", StringComparison.Ordinal),
            "Harness Phase 2 admin GET /stream?afterSeq=0 succeeds with text/event-stream");
        var streamAuth = endpoint.AuthorizeAgentSessionStream(
            "GET", "/zba/v1/agent/sessions/s-1/stream", "?afterSeq=12&epoch=hub1:s1",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Authorization"] = "Bearer c-admin-tok" },
            "203.0.113.10", 0);
        check(streamAuth.Ok && streamAuth.SessionId == "s-1" && streamAuth.AfterSeq == 12 && streamAuth.StreamEpoch == "hub1:s1"
            && (await Send("GET", "/zba/v1/agent/sessions/s-1/stream", "c-admin-tok", query: "?afterSeq=10&epoch=hub1:s1")).Status == 200
            && (await Send("GET", "/zba/v1/agent/sessions/s-1/stream", "c-admin-tok", query: "?afterSeq=10&epoch=bad/epoch!")).Status == 400
            && endpoint.IsStreamStillAuthorized("GET", "/zba/v1/agent/sessions/s-1/stream",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Authorization"] = "Bearer c-admin-tok" }, "203.0.113.10")
            && !endpoint.IsStreamStillAuthorized("GET", "/zba/v1/agent/sessions/s-1/stream",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Authorization"] = "Bearer c-read-tok" }, "203.0.113.10"),
            "Harness Phase 2/Round2 ZbaEndpoint stream auth validates Bearer, afterSeq, optional epoch, and admin scope");

        // 8. Round1 BE P2-4 & Round2 BE P1-4: /zba/v1/openapi.json documents query parameters on /zba/v1/agent/directories and /stream
        var openapiRes = await Send("GET", "/zba/v1/openapi.json", "c-read-tok");
        var openapiRoot = openapiRes.Status == 200 ? System.Text.Json.Nodes.JsonNode.Parse(openapiRes.Body) : null;
        var dirOpNode = openapiRoot?["paths"]?["/zba/v1/agent/directories"]?["get"]?["parameters"]?.AsArray();
        var streamOpNode = openapiRoot?["paths"]?["/zba/v1/agent/sessions/{id}/stream"]?["get"]?["parameters"]?.AsArray();
        var hasTargetParam = dirOpNode?.Any(p => p?["name"]?.GetValue<string>() == "targetId" && p?["in"]?.GetValue<string>() == "query") == true;
        var hasPathParam = dirOpNode?.Any(p => p?["name"]?.GetValue<string>() == "path" && p?["in"]?.GetValue<string>() == "query") == true;
        var hasAfterSeqParam = streamOpNode?.Any(p => p?["name"]?.GetValue<string>() == "afterSeq" && p?["in"]?.GetValue<string>() == "query") == true;
        var hasEpochParam = streamOpNode?.Any(p => p?["name"]?.GetValue<string>() == "epoch" && p?["in"]?.GetValue<string>() == "query") == true;
        check(hasTargetParam && hasPathParam && hasAfterSeqParam && hasEpochParam,
            "Round1/2 BE P2-4/P1-4 /zba/v1/openapi.json declares query parameters for /agent/directories and /agent/sessions/{id}/stream");
    }

    private sealed class InMemoryAgentZbaBackend : IZbaBackend
    {
        private readonly SyntheticZbaBackend _inner = new();
        private bool _busy;
        private readonly Dictionary<string, string> _approvalModeReceipts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _defaultApprovalReceipts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _targetSwitchReceipts = new(StringComparer.Ordinal);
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

        public ValueTask<ZbaAgentSessionPage> ListAgentSessionsAsync(ConfigurationCaller c, string? scopeKind, string? scopeKey, bool incArch, int limit, CancellationToken ct = default)
        {
            if (scopeKind is not null && scopeKind != "workspace_owner") throw new ZbaBackendException(403, "scope_not_allowed", "forbidden");
            return ValueTask.FromResult(new ZbaAgentSessionPage([], 0, false));
        }
        public ValueTask<ZbaAgentSessionSummary> CreateAgentSessionAsync(ConfigurationCaller c, ZbaAgentSessionCreateRequest r, string k, CancellationToken ct = default)
            => ValueTask.FromResult(new ZbaAgentSessionSummary("s-1", "workspace_owner", "workspace:owner", r.Title ?? "S1", "active", true, null, 0, 0, 0, false, "local.container", Program.FixedNow));
        public ValueTask<ZbaAgentActionResult> PromptAgentSessionAsync(ConfigurationCaller c, string id, ZbaAgentPromptRequest r, string k, CancellationToken ct = default)
        {
            if (_busy) throw new ZbaBackendException(409, "session_busy", "busy");
            _busy = true;
            return ValueTask.FromResult(new ZbaAgentActionResult(true, false, "started", id, "in-1", "run-1"));
        }
        public ValueTask<ZbaAgentInputListResponse> ListAgentInputsAsync(ConfigurationCaller c, string id, CancellationToken ct = default)
            => ValueTask.FromResult(new ZbaAgentInputListResponse(id, []));
        public ValueTask<ZbaAgentActionResult> EnqueueAgentInputAsync(ConfigurationCaller c, string id, ZbaAgentInputRequest r, string k, CancellationToken ct = default)
            => ValueTask.FromResult(new ZbaAgentActionResult(true, false, "queued", id, "in-1", "run-1"));
        public ValueTask<ZbaAgentInputListResponse> UpdateAgentInputAsync(ConfigurationCaller c, string id, string inId, ZbaAgentInputUpdateRequest r, string k, CancellationToken ct = default)
            => ValueTask.FromResult(new ZbaAgentInputListResponse(id, []));
        public ValueTask<ZbaAgentInputListResponse> ReorderAgentInputsAsync(ConfigurationCaller c, string id, ZbaAgentInputReorderRequest r, string k, CancellationToken ct = default)
            => ValueTask.FromResult(new ZbaAgentInputListResponse(id, []));
        public ValueTask<ZbaAgentInputListResponse> DeleteAgentInputAsync(ConfigurationCaller c, string id, string inId, string k, CancellationToken ct = default)
            => ValueTask.FromResult(new ZbaAgentInputListResponse(id, []));
        public ValueTask<ZbaAgentActionResult> ContinueAgentSessionAsync(ConfigurationCaller c, string id, string k, CancellationToken ct = default)
            => ValueTask.FromResult(new ZbaAgentActionResult(true, false, "continued", id, null, "run-2"));
        public ValueTask<ZbaAgentActionResult> StopAgentSessionAsync(ConfigurationCaller c, string id, string? reason, string k, CancellationToken ct = default)
            => ValueTask.FromResult(new ZbaAgentActionResult(true, false, "stopped", id, null, null));
        public ValueTask<ZbaAgentRolloutEntryView> CompactAgentSessionAsync(ConfigurationCaller c, string id, string k, CancellationToken ct = default)
            => ValueTask.FromResult(new ZbaAgentRolloutEntryView("cmp-1", 2, "compaction_summary", "system", "", null, null, "summary", "{}", 7, false, 1, id, Program.FixedNow));
        public ValueTask<ZbaAgentSessionSummary> ForkAgentSessionAsync(ConfigurationCaller c, string id, ZbaAgentForkRequest r, string k, CancellationToken ct = default)
            => ValueTask.FromResult(new ZbaAgentSessionSummary("s-fork", "workspace_owner", "workspace:owner", r.Title ?? "Fork", "active", false, null, 2, 1, 10, false, "local.container", Program.FixedNow));
        public ValueTask<ZbaAgentSessionSummary> ArchiveAgentSessionAsync(ConfigurationCaller c, string id, string k, CancellationToken ct = default)
            => ValueTask.FromResult(new ZbaAgentSessionSummary(id, "workspace_owner", "workspace:owner", "S1", "archived", false, null, 2, 1, 10, false, "local.container", Program.FixedNow));
        public ValueTask<ZbaAgentSessionSummary> RestoreAgentSessionAsync(ConfigurationCaller c, string id, string k, CancellationToken ct = default)
            => ValueTask.FromResult(new ZbaAgentSessionSummary(id, "workspace_owner", "workspace:owner", "S1", "active", false, null, 2, 1, 10, false, "local.container", Program.FixedNow));
        public ValueTask<ZbaAgentSessionSummary> UpdateAgentSessionApprovalModeAsync(ConfigurationCaller c, string id, ZbaAgentApprovalModeRequest r, string k, CancellationToken ct = default)
        {
            if (r.ApprovalMode is not ("tool_level" or "full_access")) throw new ZbaBackendException(400, "invalid_approval_mode", "invalid");
            if (id.StartsWith("sub-", StringComparison.Ordinal)) throw new ZbaBackendException(403, "scope_not_allowed", "workspace owner only");
            var fp = $"{id}:{r.ApprovalMode}";
            if (_approvalModeReceipts.TryGetValue(k, out var existingFp) && existingFp != fp)
                throw new ZbaBackendException(409, "idempotency_conflict", "conflict");
            _approvalModeReceipts[k] = fp;
            return ValueTask.FromResult(new ZbaAgentSessionSummary(id, "workspace_owner", "workspace:owner", "S1", "active", false, null, 2, 1, 10, false, "local.container", Program.FixedNow, r.ApprovalMode));
        }
        public ValueTask<ZbaWorkspaceApprovalDefaultResponse> UpdateWorkspaceDefaultApprovalModeAsync(ConfigurationCaller c, ZbaAgentApprovalModeRequest r, string k, CancellationToken ct = default)
        {
            if (r.ApprovalMode is not ("tool_level" or "full_access")) throw new ZbaBackendException(400, "invalid_approval_mode", "invalid");
            if (_defaultApprovalReceipts.TryGetValue(k, out var existingFp) && existingFp != r.ApprovalMode)
                throw new ZbaBackendException(409, "idempotency_conflict", "conflict");
            _defaultApprovalReceipts[k] = r.ApprovalMode;
            return ValueTask.FromResult(new ZbaWorkspaceApprovalDefaultResponse(r.ApprovalMode));
        }
        public ValueTask<ZbaAgentRolloutPage> ReadAgentRolloutAsync(ConfigurationCaller c, string id, int epoch, long? beforeSeq, int limit, CancellationToken ct = default)
        {
            if (limit > 200) throw new ZbaBackendException(400, "invalid_limit", "invalid limit");
            return ValueTask.FromResult(new ZbaAgentRolloutPage(id, 0, 0, null, []));
        }
        public ValueTask<ZbaAgentAttemptPage> ListAgentAttemptsAsync(ConfigurationCaller c, string id, int limit, CancellationToken ct = default)
            => ValueTask.FromResult(new ZbaAgentAttemptPage(id, []));
        public ValueTask<ZbaAgentSearchResponse> SearchAgentSessionsAsync(ConfigurationCaller c, ZbaAgentSearchRequest r, CancellationToken ct = default)
        {
            if (r.ScopeKind != null && r.ScopeKind != "workspace_owner") throw new ZbaBackendException(403, "scope_not_allowed", "forbidden");
            if (r.Limit > 200) throw new ZbaBackendException(400, "invalid_limit", "invalid limit");
            return ValueTask.FromResult(new ZbaAgentSearchResponse(r.Query, []));
        }
        public ValueTask<ZbaSubagentListResponse> ListAgentSubagentsAsync(ConfigurationCaller c, string id, bool incArch, CancellationToken ct = default)
            => ValueTask.FromResult(new ZbaSubagentListResponse(id, []));
        public ValueTask<ZbaSubagentControlResult> ControlAgentSubagentAsync(ConfigurationCaller c, string id, string childId, ZbaSubagentControlRequest r, string k, CancellationToken ct = default)
            => ValueTask.FromResult(new ZbaSubagentControlResult(true, childId, r.Action, "stopped", "ok"));
        public ValueTask<ZbaAgentDirectoryListResponse> ListAgentDirectoriesAsync(ConfigurationCaller c, string? targetId, string? path, CancellationToken ct = default)
        {
            var resolvedTarget = string.IsNullOrWhiteSpace(targetId) ? "local.container" : targetId.Trim();
            var cur = string.IsNullOrWhiteSpace(path) ? "/workspace" : path.Trim();
            return ValueTask.FromResult(new ZbaAgentDirectoryListResponse(
                true, resolvedTarget, cur, "/", ["/workspace"], [new ZbaAgentDirectoryEntry("bot", cur + "/bot", true)], null));
        }
        public ValueTask<ZbaAgentSessionSummary> UpdateAgentSessionTargetAsync(ConfigurationCaller c, string id, ZbaAgentSessionTargetRequest r, string k, CancellationToken ct = default)
        {
            if (id.StartsWith("sub-", StringComparison.Ordinal)) throw new ZbaBackendException(403, "scope_not_allowed", "workspace owner only");
            if (id == "s-1" && _busy) throw new ZbaBackendException(409, "session_busy", "busy");
            var fp = $"{id}:{r.TargetId}:{r.Cwd ?? ""}";
            if (_targetSwitchReceipts.TryGetValue(k, out var existing) && existing != fp)
                throw new ZbaBackendException(409, "idempotency_conflict", "conflict");
            _targetSwitchReceipts[k] = fp;
            return ValueTask.FromResult(new ZbaAgentSessionSummary(id, "workspace_owner", "workspace:owner", "S1", "active", false, null, 2, 1, 10, false, r.TargetId, Program.FixedNow, "tool_level", r.Cwd ?? string.Empty));
        }
    }
}
