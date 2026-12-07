using System.Globalization;

namespace BotAgent.Panel;

public sealed partial class ZbaEndpoint
{
    private async ValueTask<ZbaResponse> HandleAgentSessionRouteAsync(
        ZbaRouteMatch match,
        ConfigurationCaller caller,
        ZbaRequest request,
        ZbaQuery query,
        string requestId,
        CancellationToken ct)
    {
        switch (match.Route.OperationId)
        {
            case "agent.sessions.list":
            {
                var scopeKind = query.Get("scopeKind");
                var scopeKey = query.Get("scopeKey");
                var incArch = ReadBoolQuery(query, "includeArchived", false);
                var limit = ReadIntQuery(query, "limit", 50);
                return Json(await _backend.ListAgentSessionsAsync(caller, scopeKind, scopeKey, incArch, limit, ct).ConfigureAwait(false), requestId);
            }
            case "agent.sessions.create":
            {
                var body = OptionalBody<ZbaAgentSessionCreateRequest>(request);
                var key = ResolveIdempotencyKey(request, body?.IdempotencyKey);
                return Json(await _backend.CreateAgentSessionAsync(caller, body ?? new ZbaAgentSessionCreateRequest(), key, ct).ConfigureAwait(false), requestId);
            }
            case "agent.sessions.search":
            {
                var body = Body<ZbaAgentSearchRequest>(request);
                return Json(await _backend.SearchAgentSessionsAsync(caller, body, ct).ConfigureAwait(false), requestId);
            }
            case "agent.sessions.prompt":
            {
                var body = Body<ZbaAgentPromptRequest>(request);
                var key = ResolveIdempotencyKey(request, body.IdempotencyKey);
                return Json(await _backend.PromptAgentSessionAsync(caller, match.Values["id"], body, key, ct).ConfigureAwait(false), requestId);
            }
            case "agent.sessions.inputs.list":
                return Json(await _backend.ListAgentInputsAsync(caller, match.Values["id"], ct).ConfigureAwait(false), requestId);
            case "agent.sessions.inputs.enqueue":
            {
                var body = Body<ZbaAgentInputRequest>(request);
                var key = ResolveIdempotencyKey(request, body.IdempotencyKey);
                return Json(await _backend.EnqueueAgentInputAsync(caller, match.Values["id"], body, key, ct).ConfigureAwait(false), requestId);
            }
            case "agent.sessions.inputs.reorder":
            {
                var body = Body<ZbaAgentInputReorderRequest>(request);
                var key = ResolveIdempotencyKey(request, body.IdempotencyKey);
                return Json(await _backend.ReorderAgentInputsAsync(caller, match.Values["id"], body, key, ct).ConfigureAwait(false), requestId);
            }
            case "agent.sessions.inputs.update":
            {
                var body = Body<ZbaAgentInputUpdateRequest>(request);
                var key = ResolveIdempotencyKey(request, body.IdempotencyKey);
                return Json(await _backend.UpdateAgentInputAsync(caller, match.Values["id"], match.Values["inputId"], body, key, ct).ConfigureAwait(false), requestId);
            }
            case "agent.sessions.inputs.delete":
            {
                var key = IdempotencyKey(request);
                return Json(await _backend.DeleteAgentInputAsync(caller, match.Values["id"], match.Values["inputId"], key, ct).ConfigureAwait(false), requestId);
            }
            case "agent.sessions.continue":
            {
                var body = OptionalBody<ZbaAgentOptionalActionRequest>(request);
                var key = ResolveIdempotencyKey(request, body?.IdempotencyKey);
                return Json(await _backend.ContinueAgentSessionAsync(caller, match.Values["id"], key, ct).ConfigureAwait(false), requestId);
            }
            case "agent.sessions.stop":
            {
                var body = OptionalBody<ZbaAgentOptionalActionRequest>(request);
                var key = ResolveIdempotencyKey(request, body?.IdempotencyKey);
                return Json(await _backend.StopAgentSessionAsync(caller, match.Values["id"], body?.ReasonCode, key, ct).ConfigureAwait(false), requestId);
            }
            case "agent.sessions.compact":
            {
                var body = OptionalBody<ZbaAgentOptionalActionRequest>(request);
                var key = ResolveIdempotencyKey(request, body?.IdempotencyKey);
                return Json(await _backend.CompactAgentSessionAsync(caller, match.Values["id"], key, ct).ConfigureAwait(false), requestId);
            }
            case "agent.sessions.fork":
            {
                var body = OptionalBody<ZbaAgentForkRequest>(request);
                var key = ResolveIdempotencyKey(request, body?.IdempotencyKey);
                return Json(await _backend.ForkAgentSessionAsync(caller, match.Values["id"], body ?? new ZbaAgentForkRequest(), key, ct).ConfigureAwait(false), requestId);
            }
            case "agent.sessions.archive":
            {
                var body = OptionalBody<ZbaAgentOptionalActionRequest>(request);
                var key = ResolveIdempotencyKey(request, body?.IdempotencyKey);
                return Json(await _backend.ArchiveAgentSessionAsync(caller, match.Values["id"], key, ct).ConfigureAwait(false), requestId);
            }
            case "agent.sessions.restore":
            {
                var body = OptionalBody<ZbaAgentOptionalActionRequest>(request);
                var key = ResolveIdempotencyKey(request, body?.IdempotencyKey);
                return Json(await _backend.RestoreAgentSessionAsync(caller, match.Values["id"], key, ct).ConfigureAwait(false), requestId);
            }
            case "agent.sessions.approvalMode.update":
            {
                var body = Body<ZbaAgentApprovalModeRequest>(request);
                var key = ResolveIdempotencyKey(request, body.IdempotencyKey);
                return Json(await _backend.UpdateAgentSessionApprovalModeAsync(caller, match.Values["id"], body, key, ct).ConfigureAwait(false), requestId);
            }
            case "agent.sessions.defaultApprovalMode.update":
            {
                var body = Body<ZbaAgentApprovalModeRequest>(request);
                var key = ResolveIdempotencyKey(request, body.IdempotencyKey);
                return Json(await _backend.UpdateWorkspaceDefaultApprovalModeAsync(caller, body, key, ct).ConfigureAwait(false), requestId);
            }
            case "agent.sessions.rollout":
            {
                var epoch = ReadIntQuery(query, "epoch", -1);
                var beforeSeq = ReadOptionalLongQuery(query, "beforeSeq");
                var limit = ReadIntQuery(query, "limit", 50);
                return Json(await _backend.ReadAgentRolloutAsync(caller, match.Values["id"], epoch, beforeSeq, limit, ct).ConfigureAwait(false), requestId);
            }
            case "agent.sessions.attempts":
            {
                var limit = ReadIntQuery(query, "limit", 50);
                return Json(await _backend.ListAgentAttemptsAsync(caller, match.Values["id"], limit, ct).ConfigureAwait(false), requestId);
            }
            case "agent.sessions.subagents.list":
            {
                var incArch = ReadBoolQuery(query, "includeArchived", false);
                return Json(await _backend.ListAgentSubagentsAsync(caller, match.Values["id"], incArch, ct).ConfigureAwait(false), requestId);
            }
            case "agent.sessions.subagents.control":
            {
                var body = Body<ZbaSubagentControlRequest>(request);
                var key = ResolveIdempotencyKey(request, body.IdempotencyKey);
                return Json(await _backend.ControlAgentSubagentAsync(caller, match.Values["id"], match.Values["childId"], body, key, ct).ConfigureAwait(false), requestId);
            }
            default:
                return Error(404, "not_found", "路径不存在。", requestId: requestId);
        }
    }

    private T? OptionalBody<T>(ZbaRequest request) where T : class
        => request.Body.Length == 0 ? null : Body<T>(request);

    private static string ResolveIdempotencyKey(ZbaRequest request, string? bodyKey)
    {
        var hasHeader = request.Headers.TryGetValue("Idempotency-Key", out var headerKey) && !string.IsNullOrWhiteSpace(headerKey);
        var hasBody = !string.IsNullOrWhiteSpace(bodyKey);
        if (hasHeader && hasBody && !string.Equals(headerKey!.Trim(), bodyKey!.Trim(), StringComparison.Ordinal))
            throw new ZbaBadRequestException("invalid_idempotency_key");
        var chosen = hasHeader ? headerKey!.Trim() : (bodyKey ?? string.Empty).Trim();
        ZbaRules.ValidateIdempotencyKey(chosen);
        return chosen;
    }

    private static bool ReadBoolQuery(ZbaQuery query, string name, bool defaultValue)
    {
        var raw = query.Get(name);
        if (raw is null) return defaultValue;
        if (bool.TryParse(raw, out var value)) return value;
        throw new ZbaBadRequestException("invalid_" + name);
    }

    private static int ReadIntQuery(ZbaQuery query, string name, int defaultValue)
    {
        var raw = query.Get(name);
        if (raw is null) return defaultValue;
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)) return value;
        throw new ZbaBadRequestException("invalid_" + name);
    }

    private static long? ReadOptionalLongQuery(ZbaQuery query, string name)
    {
        var raw = query.Get(name);
        if (raw is null) return null;
        if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 1) return value;
        throw new ZbaBadRequestException("invalid_" + name);
    }
}
