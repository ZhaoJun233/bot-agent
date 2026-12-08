using System.Globalization;
using System.Text;
using System.Text.Json;
using BotAgent.Domain.Agent;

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
            case "agent.sessions.target.update":
            {
                var body = Body<ZbaAgentSessionTargetRequest>(request);
                var key = ResolveIdempotencyKey(request, body.IdempotencyKey);
                return Json(await _backend.UpdateAgentSessionTargetAsync(caller, match.Values["id"], body, key, ct).ConfigureAwait(false), requestId);
            }
            case "agent.directories.list":
            {
                var targetId = query.Get("targetId");
                var path = query.Get("path");
                return Json(await _backend.ListAgentDirectoriesAsync(caller, targetId, path, ct).ConfigureAwait(false), requestId);
            }
            case "agent.sessions.stream":
            {
                _ = query.GetLong("afterSeq", 0, 0, long.MaxValue);
                _ = ReadStreamEpochQuery(query);
                return new ZbaResponse(
                    200,
                    "text/event-stream; charset=utf-8",
                    Encoding.UTF8.GetBytes(": connected\n\n"),
                    StandardHeaders(requestId));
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

    private static string? ReadStreamEpochQuery(ZbaQuery query)
    {
        var raw = query.Get("epoch");
        if (raw is null) return null;
        if (raw.Length is 0 or > 64) throw new ZbaBadRequestException("invalid_epoch");
        foreach (var ch in raw)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is ':' or '.' or '_' or '-'))
                throw new ZbaBadRequestException("invalid_epoch");
        }
        return raw;
    }

    public bool TryMatchAgentSessionStream(string? method, string? path, out string sessionId)
    {
        sessionId = string.Empty;
        if (!string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(path))
            return false;
        var match = ZbaRoutes.Match("GET", NormalizePath(path), Routes);
        if (match is null || !string.Equals(match.Route.OperationId, "agent.sessions.stream", StringComparison.Ordinal))
            return false;
        sessionId = match.Values["id"];
        return true;
    }

    public ZbaStreamAuthResult AuthorizeAgentSessionStream(
        string method,
        string path,
        string rawQuery,
        IReadOnlyDictionary<string, string> headers,
        string? remoteAddress,
        long contentLength)
    {
        var requestId = "zr-" + Guid.NewGuid().ToString("N")[..16];
        var normalizedPath = NormalizePath(path);
        var match = ZbaRoutes.Match(method.ToUpperInvariant(), normalizedPath, Routes);
        if (match is null || !string.Equals(match.Route.OperationId, "agent.sessions.stream", StringComparison.Ordinal))
        {
            var notFound = ZbaRoutes.HasPath(normalizedPath, Routes)
                ? MethodNotAllowed(requestId, normalizedPath)
                : Error(404, "not_found", "路径不存在。", requestId: requestId);
            return new(false, null, 0, null, notFound);
        }

        if (contentLength > 0)
            return new(false, null, 0, null, Error(400, "body_not_allowed", "GET 请求不接受正文。", requestId: requestId));

        var zbaReq = new ZbaRequest(method.ToUpperInvariant(), normalizedPath, rawQuery, headers, [], remoteAddress);
        var auth = _security.Authorize(zbaReq, ZbaScope.Admin);
        if (!auth.Ok)
        {
            var err = Error(auth.Status, auth.Code ?? "unauthorized", auth.Message ?? "未认证。",
                requestId: requestId, authenticate: auth.Status == 401);
            return new(false, null, 0, null, err);
        }

        try
        {
            var query = ZbaQuery.Parse(rawQuery);
            query.AllowOnly(ZbaRoutes.QueryNames("agent.sessions.stream"));
            var afterSeq = query.GetLong("afterSeq", 0, 0, long.MaxValue);
            var streamEpoch = ReadStreamEpochQuery(query);
            return new(true, match.Values["id"], afterSeq, CreateCaller(auth.Principal!), null, streamEpoch);
        }
        catch (ZbaBadRequestException ex)
        {
            return new(false, null, 0, null, Error(400, ex.Code, "请求无效。", requestId: requestId));
        }
    }

    public bool IsStreamStillAuthorized(
        string method,
        string path,
        IReadOnlyDictionary<string, string> headers,
        string? remoteAddress)
    {
        var zbaReq = new ZbaRequest(method.ToUpperInvariant(), NormalizePath(path), string.Empty, headers, [], remoteAddress);
        return _security.IsAuthorizedReadOnly(zbaReq, ZbaScope.Admin);
    }

    public ZbaResponse CreateErrorResponse(int status, string code, string message)
        => Error(status, code, message, requestId: "zr-" + Guid.NewGuid().ToString("N")[..16]);

    public static string SerializeStreamFrameJson(AgentStreamFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var wire = new ZbaAgentStreamFrame(
            frame.Seq,
            frame.SessionId,
            frame.RunId,
            frame.StepIndex,
            AgentStreamEventCodecs.ToWireValue(frame.Kind),
            frame.Timestamp,
            frame.Text,
            frame.ToolCallId,
            frame.ToolName,
            frame.ArgumentsJson,
            frame.Ok,
            frame.DurationMs,
            frame.AutoApproved,
            frame.ReasonCode);
        return JsonSerializer.Serialize(wire, ZbaJson.Wire);
    }
}
