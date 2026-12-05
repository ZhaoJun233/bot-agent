namespace BotAgent.Panel;

public sealed partial class ZbaEndpoint
{
    private async ValueTask<ZbaResponse> HandleExecutionNodeRouteAsync(
        ZbaRouteMatch match,
        ConfigurationCaller caller,
        ZbaRequest request,
        string requestId,
        CancellationToken ct)
    {
        switch (match.Route.OperationId)
        {
            case "executionNodes.list":
                return Json(await _backend.ListExecutionNodesAsync(caller, ct).ConfigureAwait(false), requestId);

            case "executionNodes.pairing.create":
            {
                var body = Body<ZbaExecutionNodePairingRequest>(request);
                var key = ResolveIdempotencyKey(request, body.IdempotencyKey);
                return Json(await _backend.CreateExecutionNodePairingAsync(caller, body, key, ct).ConfigureAwait(false), requestId);
            }

            case "executionNodes.update":
            {
                var body = Body<ZbaExecutionNodePatchRequest>(request);
                var key = ResolveIdempotencyKey(request, body.IdempotencyKey);
                return Json(await _backend.UpdateExecutionNodeAsync(caller, match.Values["nodeId"], body, key, ct).ConfigureAwait(false), requestId);
            }

            case "executionNodes.kill":
            {
                var body = OptionalBody<ZbaAgentOptionalActionRequest>(request);
                var key = ResolveIdempotencyKey(request, body?.IdempotencyKey);
                return Json(await _backend.KillExecutionNodeAsync(caller, match.Values["nodeId"], key, ct).ConfigureAwait(false), requestId);
            }

            case "executionNodes.killAll":
            {
                var body = OptionalBody<ZbaAgentOptionalActionRequest>(request);
                var key = ResolveIdempotencyKey(request, body?.IdempotencyKey);
                return Json(await _backend.KillAllExecutionNodesAsync(caller, key, ct).ConfigureAwait(false), requestId);
            }

            default:
                return Error(404, "not_found", "路径不存在。", requestId: requestId);
        }
    }
}
