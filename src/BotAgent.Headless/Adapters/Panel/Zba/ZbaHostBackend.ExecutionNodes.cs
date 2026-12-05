using System.Collections.Concurrent;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Ports;
using BotAgent.Headless.Adapters.Execution;
using BotAgent.Panel;

namespace BotAgent.Adapters.Panel.Zba;

internal sealed partial class ZbaHostBackend
{
    private ExecutionNodeHub? _executionNodeHub;
    private IExecutionTargetRegistry? _executionTargets;
    private readonly ConcurrentDictionary<string, ZbaExecutionNodePairingResponse> _pairingReceipts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ZbaExecutionNodeKillResponse> _nodeKillReceipts = new(StringComparer.Ordinal);

    internal void AttachExecutionNodes(ExecutionNodeHub? hub, IExecutionTargetRegistry? targets)
    {
        _executionNodeHub = hub;
        _executionTargets = targets;
    }

    public ValueTask<ZbaExecutionNodeListResponse> ListExecutionNodesAsync(
        ConfigurationCaller caller, CancellationToken ct = default)
    {
        using var scope = Authorize(caller, ConfigurationAccess.ReadOverview);
        ct.ThrowIfCancellationRequested();
        if (_executionNodeHub is null || !_executionNodeHub.IsEnabled)
            return ValueTask.FromResult(new ZbaExecutionNodeListResponse(false, string.Empty, Array.Empty<ZbaExecutionNodeSummary>()));

        var items = _executionNodeHub.ListNodes().Select(ToSummary).ToArray();
        return ValueTask.FromResult(new ZbaExecutionNodeListResponse(true, _executionNodeHub.ServerPinSha256, items));
    }

    public ValueTask<ZbaExecutionNodePairingResponse> CreateExecutionNodePairingAsync(
        ConfigurationCaller caller, ZbaExecutionNodePairingRequest request, string idempotencyKey, CancellationToken ct = default)
    {
        using var scope = Authorize(caller, ConfigurationAccess.SaveConfiguration);
        ct.ThrowIfCancellationRequested();
        var hub = RequireEnabledExecutionNodeHub();
        if (_pairingReceipts.TryGetValue(idempotencyKey, out var cached))
            return ValueTask.FromResult(cached with { PairingToken = string.Empty });

        if (!hub.IsValidNodeId(request.NodeId))
            throw new ZbaBackendException(400, "invalid_node_id", "节点 ID 仅允许字母、数字、连字符和下划线（1–48 字符）。");

        var issuance = hub.CreatePairing(request.NodeId, request.TtlSeconds);
        var response = new ZbaExecutionNodePairingResponse(
            issuance.PairingId, issuance.NodeId, issuance.RawToken, issuance.ServerPinSha256, issuance.ExpiresAtUtc);
        _pairingReceipts[idempotencyKey] = response with { PairingToken = string.Empty };
        return ValueTask.FromResult(response);
    }

    public ValueTask<ZbaExecutionNodeSummary> UpdateExecutionNodeAsync(
        ConfigurationCaller caller, string nodeId, ZbaExecutionNodePatchRequest request, string idempotencyKey, CancellationToken ct = default)
    {
        using var scope = Authorize(caller, ConfigurationAccess.SaveConfiguration);
        ct.ThrowIfCancellationRequested();
        var hub = RequireEnabledExecutionNodeHub();
        if (request.ApiEnabled is { } apiEnabled && !hub.SetNodeApiEnabled(nodeId, apiEnabled))
            throw new ZbaBackendException(404, "execution_node_not_found", "远端执行节点不存在。");

        var snap = hub.ListNodes().FirstOrDefault(n => string.Equals(n.NodeId, nodeId, StringComparison.Ordinal))
            ?? throw new ZbaBackendException(404, "execution_node_not_found", "远端执行节点不存在。");
        return ValueTask.FromResult(ToSummary(snap));
    }

    public async ValueTask<ZbaExecutionNodeKillResponse> KillExecutionNodeAsync(
        ConfigurationCaller caller, string nodeId, string idempotencyKey, CancellationToken ct = default)
    {
        using var scope = Authorize(caller, ConfigurationAccess.SaveConfiguration);
        ct.ThrowIfCancellationRequested();
        var hub = RequireEnabledExecutionNodeHub();
        if (_nodeKillReceipts.TryGetValue(idempotencyKey, out var cached))
            return cached;

        var revokedBefore = hub.Tokens.CountActiveGrants(nodeId);
        if (!await hub.KillNodeAsync(nodeId, "killed_by_zba", ct).ConfigureAwait(false))
            throw new ZbaBackendException(404, "execution_node_not_found", "远端执行节点不存在。");

        var response = new ZbaExecutionNodeKillResponse(true, 1, revokedBefore, nodeId);
        _nodeKillReceipts[idempotencyKey] = response;
        return response;
    }

    public async ValueTask<ZbaExecutionNodeKillResponse> KillAllExecutionNodesAsync(
        ConfigurationCaller caller, string idempotencyKey, CancellationToken ct = default)
    {
        using var scope = Authorize(caller, ConfigurationAccess.SaveConfiguration);
        ct.ThrowIfCancellationRequested();
        if (_executionNodeHub is null || !_executionNodeHub.IsEnabled)
            return new ZbaExecutionNodeKillResponse(true, 0, 0);

        if (_nodeKillReceipts.TryGetValue(idempotencyKey, out var cached))
            return cached;

        var grantsBefore = _executionNodeHub.Tokens.CountActiveGrants();
        var killed = await _executionNodeHub.KillAllAsync("kill_all_by_zba", ct).ConfigureAwait(false);
        var response = new ZbaExecutionNodeKillResponse(true, killed, grantsBefore);
        _nodeKillReceipts[idempotencyKey] = response;
        return response;
    }

    private ExecutionNodeHub RequireEnabledExecutionNodeHub()
    {
        if (_executionNodeHub is null || !_executionNodeHub.IsEnabled)
            throw new ZbaBackendException(403, "execution_nodes_disabled", "远端执行节点功能未启用。");
        return _executionNodeHub;
    }

    private static ZbaExecutionNodeSummary ToSummary(ExecutionNodeStatusSnapshot snap)
        => new(
            snap.NodeId, snap.TargetId, snap.Connected, snap.TargetEpoch, snap.ApiEnabled,
            snap.Os, snap.Arch, snap.Shell, snap.AgentHome, snap.ActiveGrants,
            snap.ConnectedAtUtc, snap.LastActivityUtc);
}
