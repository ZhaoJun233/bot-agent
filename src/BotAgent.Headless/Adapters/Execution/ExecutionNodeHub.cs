using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using BotAgent.Domain.Ports;
using BotAgent.Engine.Agent;
using BotAgent.ExecutionNode.Protocol;

namespace BotAgent.Headless.Adapters.Execution;

public sealed record ExecutionNodeStatusSnapshot(
    string NodeId,
    string TargetId,
    bool Connected,
    long TargetEpoch,
    bool ApiEnabled,
    string Os,
    string Arch,
    string Shell,
    string AgentHome,
    int ActiveGrants,
    DateTimeOffset? ConnectedAtUtc,
    DateTimeOffset? LastActivityUtc);

/// <summary>
/// Phase E control hub hosting reverse authenticated WebSocket execution nodes, single-use
/// pairing issuance, per-command ephemeral token callback validation, and Fail-Closed kill switches.
/// </summary>
public sealed class ExecutionNodeHub : IAsyncDisposable, IDisposable
{
    private sealed class NodeRecord
    {
        public required string NodeId { get; init; }
        public long TargetEpoch;
        public bool Connected;
        public bool ApiEnabled = true;
        public NodeHello? Hello;
        public RemoteNodeExecutionTarget? Target;
        public DateTimeOffset? ConnectedAtUtc;
        public DateTimeOffset? LastActivityUtc;
    }

    private readonly ExecutionTargetRegistry _registry;
    private readonly ProcessHandleAffinityMap _handleAffinity;
    private readonly Func<DateTimeOffset> _now;
    private readonly Action<string, string, string?, string?>? _onEvent;
    private readonly ExecutionNodeTokenStore _tokens;
    private readonly ConcurrentDictionary<string, NodeRecord> _nodes = new(StringComparer.Ordinal);
    private int _disposed;

    public ExecutionNodeHub(
        ExecutionTargetRegistry registry,
        ProcessHandleAffinityMap handleAffinity,
        Func<DateTimeOffset> now,
        bool isEnabled = true,
        string? configuredServerPin = null,
        Func<string, bool>? matchesZbaToken = null,
        Action<string, string, string?, string?>? onEvent = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _handleAffinity = handleAffinity ?? throw new ArgumentNullException(nameof(handleAffinity));
        _now = now ?? throw new ArgumentNullException(nameof(now));
        IsEnabled = isEnabled;
        _onEvent = onEvent;
        _tokens = new ExecutionNodeTokenStore(_now, matchesZbaToken, configuredServerPin);
    }

    public bool IsEnabled { get; set; }
    public string ServerPinSha256 => _tokens.ServerPinSha256;
    public int ActiveGrantCount => _tokens.CountActiveGrants();
    public int ActivePairingCount => _tokens.CountActivePairings();
    internal ExecutionNodeTokenStore Tokens => _tokens;

    public bool IsValidNodeId(string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId)) return false;
        var trimmed = nodeId.Trim();
        return trimmed.Length is >= 1 and <= 48
            && trimmed.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    }

    public PairingIssuance CreatePairing(string nodeId, int ttlSeconds = ExecutionNodeProtocolLimits.DefaultPairingTtlSeconds)
    {
        if (!IsEnabled) throw new InvalidOperationException("execution_nodes_disabled");
        var normalized = (nodeId ?? string.Empty).Trim();
        if (!IsValidNodeId(normalized)) throw new ArgumentException("invalid_node_id", nameof(nodeId));

        _nodes.GetOrAdd(normalized, static id => new NodeRecord { NodeId = id });
        return _tokens.CreatePairing(normalized, ttlSeconds);
    }

    public IReadOnlyList<ExecutionNodeStatusSnapshot> ListNodes()
    {
        var list = new List<ExecutionNodeStatusSnapshot>();
        foreach (var entry in _nodes.Values.OrderBy(n => n.NodeId, StringComparer.Ordinal))
        {
            list.Add(new ExecutionNodeStatusSnapshot(
                entry.NodeId,
                ExecutionNodeProtocolLimits.TargetPrefix + entry.NodeId,
                entry.Connected,
                entry.TargetEpoch,
                entry.ApiEnabled,
                entry.Hello?.Os ?? string.Empty,
                entry.Hello?.Arch ?? string.Empty,
                entry.Hello?.Shell ?? string.Empty,
                entry.Hello?.AgentHome ?? string.Empty,
                _tokens.CountActiveGrants(entry.NodeId),
                entry.ConnectedAtUtc,
                entry.LastActivityUtc));
        }
        return list;
    }

    public bool SetNodeApiEnabled(string nodeId, bool enabled)
    {
        var normalized = (nodeId ?? string.Empty).Trim();
        if (!_nodes.TryGetValue(normalized, out var record)) return false;
        record.ApiEnabled = enabled;
        if (!enabled)
        {
            _tokens.RevokeByNode(normalized);
        }
        _onEvent?.Invoke("execution.node.updated", normalized, enabled ? "api_enabled" : "api_disabled", null);
        return true;
    }

    public async ValueTask<bool> KillNodeAsync(string nodeId, string reasonCode = "killed_by_operator", CancellationToken ct = default)
    {
        var normalized = (nodeId ?? string.Empty).Trim();
        if (!_nodes.TryGetValue(normalized, out var record)) return false;

        _tokens.RevokeByNode(normalized);
        var target = Interlocked.Exchange(ref record.Target, null);
        record.Connected = false;
        var targetId = ExecutionNodeProtocolLimits.TargetPrefix + normalized;
        _registry.Unregister(targetId);
        _handleAffinity.RemoveByTarget(targetId);

        if (target is not null)
        {
            await target.SendKillAndCloseAsync(reasonCode, ct).ConfigureAwait(false);
        }
        _onEvent?.Invoke("execution.node.killed", normalized, "killed", reasonCode);
        return true;
    }

    public async ValueTask<int> KillAllAsync(string reasonCode = "kill_all", CancellationToken ct = default)
    {
        _tokens.InvalidateAllPairings();
        _tokens.RevokeAll();
        var killed = 0;
        foreach (var pair in _nodes)
        {
            var target = Interlocked.Exchange(ref pair.Value.Target, null);
            pair.Value.Connected = false;
            var targetId = ExecutionNodeProtocolLimits.TargetPrefix + pair.Key;
            _registry.Unregister(targetId);
            _handleAffinity.RemoveByTarget(targetId);
            if (target is not null)
            {
                await target.SendKillAndCloseAsync(reasonCode, ct).ConfigureAwait(false);
                killed++;
            }
        }
        _onEvent?.Invoke("execution.node.killed", "all", "killed", reasonCode);
        return killed;
    }

    public IPlatformWebhookHandler CreateCallbackWebhookHandler()
        => new CallbackWebhookHandler(this);

    public async Task HandleWebSocketAsync(IInboundHttpContext context, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0 || !IsEnabled)
        {
            await WriteRejectJsonAsync(context, 403, "execution_nodes_disabled", ct).ConfigureAwait(false);
            return;
        }
        if (!context.IsWebSocketRequest)
        {
            await WriteRejectJsonAsync(context, 400, "websocket_upgrade_required", ct).ConfigureAwait(false);
            return;
        }

        using var socket = await context.AcceptWebSocketAsync(ct).ConfigureAwait(false);
        NodeAuthHello? authHello;
        try
        {
            using var hsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            hsCts.CancelAfter(TimeSpan.FromSeconds(ExecutionNodeProtocolLimits.HandshakeTimeoutSeconds));
            var firstFrame = await ReadBoundedTextFrameAsync(socket, ExecutionNodeProtocolLimits.MaxFrameBytes, hsCts.Token)
                .ConfigureAwait(false);
            if (firstFrame is null)
            {
                await CloseWithAckAsync(socket, false, "handshake_closed", null, 0, false, ct).ConfigureAwait(false);
                return;
            }
            var env = JsonSerializer.Deserialize(firstFrame, ExecutionNodeJsonContext.Default.NodeEnvelope);
            if (env is null || !string.Equals(env.Kind, "auth.hello", StringComparison.Ordinal))
            {
                await CloseWithAckAsync(socket, false, "invalid_handshake", null, 0, false, ct).ConfigureAwait(false);
                return;
            }
            authHello = JsonSerializer.Deserialize(env.PayloadJson, ExecutionNodeJsonContext.Default.NodeAuthHello);
        }
        catch (Exception)
        {
            await CloseWithAckAsync(socket, false, "handshake_timeout_or_invalid", null, 0, false, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        if (authHello is null || !IsValidNodeId(authHello.NodeId))
        {
            await CloseWithAckAsync(socket, false, "invalid_node_id", null, 0, false, ct).ConfigureAwait(false);
            return;
        }

        var nodeId = authHello.NodeId.Trim();
        if (!_tokens.TryConsumePairing(nodeId, authHello.PairingToken, authHello.ServerPinSha256, out var authErr))
        {
            await CloseWithAckAsync(socket, false, authErr ?? "pairing_token_invalid_or_expired", null, 0, false, ct).ConfigureAwait(false);
            return;
        }

        var record = _nodes.GetOrAdd(nodeId, static id => new NodeRecord { NodeId = id });
        var oldTarget = Interlocked.Exchange(ref record.Target, null);
        if (oldTarget is not null)
        {
            await oldTarget.SendKillAndCloseAsync("replaced_by_new_connection", ct).ConfigureAwait(false);
        }

        var epoch = Interlocked.Increment(ref record.TargetEpoch);
        var now = _now().ToUniversalTime();
        record.Connected = true;
        record.Hello = authHello.Hello;
        record.ConnectedAtUtc = now;
        record.LastActivityUtc = now;

        var target = new RemoteNodeExecutionTarget(
            nodeId,
            epoch,
            authHello.Hello,
            socket,
            _tokens,
            _handleAffinity,
            () => IsNodeApiActive(nodeId, epoch));
        record.Target = target;
        _registry.Register(target, "remote.node", $"Remote Node ({nodeId})");

        try
        {
            await SendAckAsync(socket, true, null, target.TargetId, epoch, record.ApiEnabled, ct).ConfigureAwait(false);
            _onEvent?.Invoke("execution.node.connected", nodeId, "connected", $"epoch:{epoch}");
            await RunReceiveLoopAsync(record, target, socket, ct).ConfigureAwait(false);
        }
        finally
        {
            target.MarkDisconnected();
            target.DisposeSendLock();
            if (ReferenceEquals(Interlocked.CompareExchange(ref record.Target, null, target), target))
            {
                record.Connected = false;
                _registry.Unregister(target.TargetId);
                _handleAffinity.RemoveByTarget(target.TargetId);
                _onEvent?.Invoke("execution.node.disconnected", nodeId, "disconnected", $"epoch:{epoch}");
            }
        }
    }

    private bool IsNodeApiActive(string nodeId, long expectedEpoch)
        => IsEnabled
           && Volatile.Read(ref _disposed) == 0
           && _nodes.TryGetValue(nodeId, out var r)
           && r.Connected
           && r.ApiEnabled
           && r.TargetEpoch == expectedEpoch;

    private async Task RunReceiveLoopAsync(
        NodeRecord record,
        RemoteNodeExecutionTarget target,
        WebSocket socket,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open && !target.IsClosed)
        {
            var frame = await ReadBoundedTextFrameAsync(socket, ExecutionNodeProtocolLimits.MaxFrameBytes, ct)
                .ConfigureAwait(false);
            if (frame is null) break;
            record.LastActivityUtc = _now().ToUniversalTime();
            target.HandleIncomingFrame(frame);
        }
    }

    private static async Task<string?> ReadBoundedTextFrameAsync(WebSocket socket, int maxBytes, CancellationToken ct)
    {
        var buffer = new byte[8192];
        await using var ms = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (result.Count > 0)
            {
                if (ms.Length + result.Count > maxBytes)
                    throw new InvalidOperationException("frame_too_large");
                await ms.WriteAsync(buffer.AsMemory(0, result.Count), ct).ConfigureAwait(false);
            }
            if (result.EndOfMessage) break;
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private async Task SendAckAsync(
        WebSocket socket, bool accepted, string? reasonCode, string? targetId, long epoch, bool apiEnabled, CancellationToken ct)
    {
        var ackJson = JsonSerializer.Serialize(
            new NodeAuthAck(accepted, reasonCode, targetId, epoch, ServerPinSha256, apiEnabled),
            ExecutionNodeJsonContext.Default.NodeAuthAck);
        var envJson = JsonSerializer.Serialize(
            new NodeEnvelope("ack-" + Guid.NewGuid().ToString("N")[..8], "auth.ack", ackJson),
            ExecutionNodeJsonContext.Default.NodeEnvelope);
        var bytes = Encoding.UTF8.GetBytes(envJson);
        await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
    }

    private async Task CloseWithAckAsync(
        WebSocket socket, bool accepted, string reasonCode, string? targetId, long epoch, bool apiEnabled, CancellationToken ct)
    {
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                await SendAckAsync(socket, accepted, reasonCode, targetId, epoch, apiEnabled, ct).ConfigureAwait(false);
                await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, reasonCode, ct).ConfigureAwait(false);
            }
        }
        catch (Exception) { /* reject path */ }
    }

    private static async Task WriteRejectJsonAsync(IInboundHttpContext context, int statusCode, string errorCode, CancellationToken ct)
    {
        if (context.Response.HasStarted) return;
        var bytes = Encoding.UTF8.GetBytes($"{{\"error\":\"{errorCode}\"}}");
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength = bytes.Length;
        await context.Response.Body.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await KillAllAsync("host_shutdown", CancellationToken.None).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            KillAllAsync("host_shutdown", CancellationToken.None).AsTask().Wait(TimeSpan.FromSeconds(3));
        }
        catch { /* bounded synchronous disposal fallback */ }
        _tokens.InvalidateAllPairings();
        _tokens.RevokeAll();
    }

    private sealed class CallbackWebhookHandler(ExecutionNodeHub hub) : IPlatformWebhookHandler
    {
        public string PlatformId => "execution-nodes";
        public string RoutePath => "/execution-nodes/v1/callback";

        public Task<(bool Accepted, int StatusCode, string ResponseBody)> HandleWebhookAsync(
            string body,
            IReadOnlyDictionary<string, string?> headers,
            CancellationToken ct = default)
        {
            if (!hub.IsEnabled)
                return Task.FromResult((true, 403, "{\"error\":\"execution_nodes_disabled\"}"));

            headers.TryGetValue("Authorization", out var authHeader);
            string? token = null;
            if (!string.IsNullOrWhiteSpace(authHeader))
            {
                var parts = authHeader.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2 && parts[0].Equals("Bearer", StringComparison.OrdinalIgnoreCase))
                {
                    token = parts[1];
                }
            }

            if (!hub._tokens.TryValidateCommandToken(token, hub.IsNodeApiActive, out var grant, out var err) || grant is null)
            {
                var status = string.Equals(err, "zba_token_forbidden_on_node", StringComparison.Ordinal) ? 403 : 401;
                return Task.FromResult((true, status, $"{{\"error\":\"{err}\"}}"));
            }

            var okJson = JsonSerializer.Serialize(new
            {
                ok = true,
                nodeId = grant.NodeId,
                targetId = grant.TargetId,
                targetEpoch = grant.TargetEpoch,
                dispatchId = grant.DispatchId,
            });
            return Task.FromResult((true, 200, okJson));
        }
    }
}
