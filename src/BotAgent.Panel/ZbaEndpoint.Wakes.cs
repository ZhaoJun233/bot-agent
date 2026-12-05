using System.Text;
using BotAgent.Domain.Agent;

namespace BotAgent.Panel;

public sealed partial class ZbaEndpoint
{
    private async ValueTask<ZbaResponse> HandleWakeRouteAsync(
        ZbaRouteMatch match,
        ZbaPrincipal? principal,
        ZbaRequest request,
        ZbaQuery query,
        string requestId,
        CancellationToken ct)
    {
        if (string.Equals(match.Route.OperationId, "wakes.trigger", StringComparison.Ordinal))
        {
            if (_security.MatchesZbaToken(request))
            {
                return Error(403, "zba_token_forbidden_on_wake",
                    "Wake 触发端点严禁混用 ZBA 管理/只读令牌。", requestId: requestId);
            }
            if (request.Body.Length > WakePolicy.MaxPayloadBytes)
            {
                return Error(413, "wake_payload_too_large",
                    "Wake 请求正文超过上限。", requestId: requestId);
            }

            var rawBody = Encoding.UTF8.GetString(request.Body);
            var (status, code, batchId) = await _backend
                .TriggerWakeAsync(match.Values["id"], rawBody, request.Headers, ct)
                .ConfigureAwait(false);
            if (status is 200 or 202)
            {
                var replayed = string.Equals(code, "replayed", StringComparison.Ordinal);
                return Json(new ZbaWakeTriggerResponse(true, replayed, code, batchId), requestId, status);
            }

            return Error(status, code, "Wake 触发未通过。", requestId: requestId, authenticate: status == 401);
        }

        var caller = CreateCaller(principal!);
        switch (match.Route.OperationId)
        {
            case "wakes.list":
            {
                var targetSessionId = query.Get("targetSessionId");
                return Json(await _backend.ListWakesAsync(caller, targetSessionId, ct).ConfigureAwait(false), requestId);
            }
            case "wakes.create":
            {
                var body = Body<ZbaWakeCreateRequest>(request);
                var key = ResolveIdempotencyKey(request, body.IdempotencyKey);
                return Json(await _backend.CreateWakeAsync(caller, body, key, ct).ConfigureAwait(false), requestId);
            }
            case "wakes.update":
            {
                var body = Body<ZbaWakeUpdateRequest>(request);
                var key = ResolveIdempotencyKey(request, body.IdempotencyKey);
                return Json(await _backend.UpdateWakeAsync(caller, match.Values["id"], body, key, ct).ConfigureAwait(false), requestId);
            }
            case "wakes.delete":
            {
                var key = IdempotencyKey(request);
                return Json(await _backend.DeleteWakeAsync(caller, match.Values["id"], key, ct).ConfigureAwait(false), requestId);
            }
            case "wakes.rotateSecret":
            {
                var body = OptionalBody<ZbaAgentOptionalActionRequest>(request);
                var key = ResolveIdempotencyKey(request, body?.IdempotencyKey);
                return Json(await _backend.RotateWakeSecretAsync(caller, match.Values["id"], key, ct).ConfigureAwait(false), requestId);
            }
            default:
                return Error(404, "not_found", "路径不存在。", requestId: requestId);
        }
    }
}
