using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;
using BotAgent.Engine.Agent;
using BotAgent.ExecutionNode.Protocol;

namespace BotAgent.Headless.Adapters.Execution;

/// <summary>
/// IExecutionTarget proxy forwarding bounded file, edit, command, async-stdin, and workspace discovery
/// calls to a connected .NET 10 NativeAOT remote execution node over WebSocket.
/// </summary>
internal sealed class RemoteNodeExecutionTarget : IExecutionTarget, IExecutionTargetMetadata, IAsyncDisposable
{
    private readonly WebSocket _socket;
    private readonly ExecutionNodeTokenStore _tokens;
    private readonly ProcessHandleAffinityMap _handleAffinity;
    private readonly Func<bool> _isApiEnabled;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<NodeRpcResponse>> _pendingRpcs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _activeDispatches = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _handleToDispatch = new(StringComparer.Ordinal);
    private int _closed;
    private int _lockDisposed;

    internal RemoteNodeExecutionTarget(
        string nodeId,
        long targetEpoch,
        NodeHello hello,
        WebSocket socket,
        ExecutionNodeTokenStore tokens,
        ProcessHandleAffinityMap handleAffinity,
        Func<bool> isApiEnabled)
    {
        NodeId = nodeId;
        TargetId = ExecutionNodeProtocolLimits.TargetPrefix + nodeId;
        TargetEpoch = targetEpoch;
        Hello = hello;
        _socket = socket;
        _tokens = tokens;
        _handleAffinity = handleAffinity;
        _isApiEnabled = isApiEnabled;
    }

    public string NodeId { get; }
    public string TargetId { get; }
    public long TargetEpoch { get; }
    public NodeHello Hello { get; }
    public string OsDescription => string.IsNullOrWhiteSpace(Hello.Os) ? "remote-node" : $"{Hello.Os} ({Hello.Arch})";
    public bool IsClosed => Volatile.Read(ref _closed) != 0 || _socket.State != WebSocketState.Open;

    public ExecutionTargetCapabilities Capabilities { get; } = new(
        SupportsShell: true,
        SupportsFileRead: true,
        SupportsFileWrite: true,
        SupportsEditFile: true,
        SupportsAsyncProcess: true,
        SupportsDocker: false);

    public async ValueTask<ExecutionBinding> BindAsync(string requestedCwd, CancellationToken ct = default)
    {
        EnsureOpen();
        var binding = await SendRpcAsync(
            "bind",
            new NodeBindRequest(requestedCwd ?? string.Empty),
            ExecutionNodeJsonContext.Default.NodeBindRequest,
            ExecutionNodeJsonContext.Default.ExecutionBinding,
            TimeSpan.FromSeconds(15),
            ct).ConfigureAwait(false);
        return binding with { TargetId = TargetId, TargetEpoch = TargetEpoch };
    }

    public async ValueTask<TargetFileReadResult> ReadFileAsync(
        ExecutionBinding binding, string path, int maxChars, CancellationToken ct = default)
    {
        if (!MatchesBinding(binding))
            return new(false, string.Empty, 0, false, "binding_mismatch");
        if (IsClosed)
            return new(false, string.Empty, 0, false, "execution_target_unavailable");
        try
        {
            return await SendRpcAsync(
                "file.read",
                new NodeFileReadRequest(binding, path, maxChars),
                ExecutionNodeJsonContext.Default.NodeFileReadRequest,
                ExecutionNodeJsonContext.Default.TargetFileReadResult,
                TimeSpan.FromSeconds(30),
                ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new(false, string.Empty, 0, false, "execution_target_unavailable");
        }
    }

    public async ValueTask<TargetFileWriteResult> WriteFileAsync(
        ExecutionBinding binding, string path, string content, CancellationToken ct = default)
    {
        if (!MatchesBinding(binding))
            return new(false, 0, "binding_mismatch");
        if (IsClosed)
            return new(false, 0, "execution_target_unavailable");
        try
        {
            return await SendRpcAsync(
                "file.write",
                new NodeFileWriteRequest(binding, path, content),
                ExecutionNodeJsonContext.Default.NodeFileWriteRequest,
                ExecutionNodeJsonContext.Default.TargetFileWriteResult,
                TimeSpan.FromSeconds(30),
                ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new(false, 0, "execution_target_unavailable");
        }
    }

    public async ValueTask<TargetFileWriteResult> EditFileAsync(
        ExecutionBinding binding, string path, string oldText, string newText, bool replaceAll, CancellationToken ct = default)
    {
        if (!MatchesBinding(binding))
            return new(false, 0, "binding_mismatch");
        if (IsClosed)
            return new(false, 0, "execution_target_unavailable");
        try
        {
            return await SendRpcAsync(
                "file.edit",
                new NodeFileEditRequest(binding, path, oldText, newText, replaceAll),
                ExecutionNodeJsonContext.Default.NodeFileEditRequest,
                ExecutionNodeJsonContext.Default.TargetFileWriteResult,
                TimeSpan.FromSeconds(30),
                ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new(false, 0, "execution_target_unavailable");
        }
    }

    public async ValueTask<TargetProcessStartResult> StartCommandAsync(
        ExecutionBinding binding, string command, string? workDirOverride, TimeSpan waitTimeout, bool background, CancellationToken ct = default)
    {
        if (!MatchesBinding(binding))
            return new(false, null, null, string.Empty, string.Empty, true, false, "binding_mismatch");
        if (IsClosed)
            return new(false, null, null, string.Empty, string.Empty, true, false, "execution_target_unavailable");

        var dispatchId = "dsp-" + Guid.NewGuid().ToString("N")[..12];
        string? rawToken = null;
        if (_isApiEnabled())
        {
            var grantTtl = background
                ? TimeSpan.FromMinutes(10)
                : (waitTimeout > TimeSpan.Zero ? waitTimeout : TimeSpan.FromSeconds(30)) + TimeSpan.FromSeconds(30);
            var (_, mintedToken) = _tokens.MintCommandGrant(NodeId, TargetId, TargetEpoch, dispatchId, grantTtl);
            rawToken = mintedToken;
        }

        _activeDispatches[dispatchId] = 0;
        var shouldRevokeNow = true;
        try
        {
            var rpcTimeout = (waitTimeout > TimeSpan.Zero ? waitTimeout : TimeSpan.FromSeconds(30)) + TimeSpan.FromSeconds(15);
            var req = new NodeCommandDispatch(dispatchId, binding, command, workDirOverride, waitTimeout, rawToken, background);
            var res = await SendRpcAsync(
                "process.start",
                req,
                ExecutionNodeJsonContext.Default.NodeCommandDispatch,
                ExecutionNodeJsonContext.Default.TargetProcessStartResult,
                rpcTimeout,
                ct).ConfigureAwait(false);

            if (res.Ok && !res.Completed && !string.IsNullOrWhiteSpace(res.ProcessHandleId))
            {
                _handleToDispatch[res.ProcessHandleId] = dispatchId;
                if (_activeDispatches.ContainsKey(dispatchId))
                {
                    shouldRevokeNow = false;
                }
                else
                {
                    _handleToDispatch.TryRemove(res.ProcessHandleId, out _);
                }
            }
            return res;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new(false, null, null, string.Empty, string.Empty, true, false, "execution_target_unavailable");
        }
        finally
        {
            if (shouldRevokeNow)
            {
                _activeDispatches.TryRemove(dispatchId, out _);
                _tokens.RevokeByDispatch(dispatchId);
            }
        }
    }

    public async ValueTask<TargetProcessIoResult> WriteStdinAsync(
        ExecutionBinding binding, string processHandleId, string? stdinText, bool closeStdin, TimeSpan waitTimeout, CancellationToken ct = default)
    {
        if (!MatchesBinding(binding))
            return new(false, true, null, string.Empty, string.Empty, false, "binding_mismatch");
        if (IsClosed)
            return new(false, true, null, string.Empty, string.Empty, false, "execution_target_unavailable");
        try
        {
            var waitMs = Math.Clamp((int)waitTimeout.TotalMilliseconds, 0, 30_000);
            var res = await SendRpcAsync(
                "process.stdin",
                new NodeWriteStdinRequest(binding, processHandleId, stdinText, closeStdin, waitMs),
                ExecutionNodeJsonContext.Default.NodeWriteStdinRequest,
                ExecutionNodeJsonContext.Default.TargetProcessIoResult,
                TimeSpan.FromMilliseconds(waitMs + 15_000),
                ct).ConfigureAwait(false);
            if (res.Exited && _handleToDispatch.TryRemove(processHandleId, out var dispatchId))
            {
                _activeDispatches.TryRemove(dispatchId, out _);
                _tokens.RevokeByDispatch(dispatchId);
            }
            return res;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new(false, true, null, string.Empty, string.Empty, false, "execution_target_unavailable");
        }
    }

    public async ValueTask<bool> TerminateProcessAsync(ExecutionBinding binding, string processHandleId, CancellationToken ct = default)
    {
        if (!MatchesBinding(binding) || IsClosed) return false;
        if (_handleToDispatch.TryRemove(processHandleId, out var dispatchId))
        {
            _activeDispatches.TryRemove(dispatchId, out _);
            _tokens.RevokeByDispatch(dispatchId);
        }
        _handleAffinity.Remove(processHandleId);
        try
        {
            var res = await SendRpcAsync(
                "process.terminate",
                new NodeTerminateProcessRequest(binding, processHandleId),
                ExecutionNodeJsonContext.Default.NodeTerminateProcessRequest,
                ExecutionNodeJsonContext.Default.NodeBoolResult,
                TimeSpan.FromSeconds(15),
                ct).ConfigureAwait(false);
            return res.Ok;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    public async ValueTask<WorkspaceDiscoveryResult> DiscoverWorkspaceAsync(
        ExecutionBinding binding, IReadOnlyList<string> allowlistedRoots, CancellationToken ct = default)
    {
        if (!MatchesBinding(binding) || IsClosed)
            return new(Array.Empty<SkillMetadata>(), null, string.Empty, true, "execution_target_unavailable");
        try
        {
            var roots = allowlistedRoots.ToArray();
            return await SendRpcAsync(
                "workspace.discover",
                new NodeDiscoverRequest(binding, roots),
                ExecutionNodeJsonContext.Default.NodeDiscoverRequest,
                ExecutionNodeJsonContext.Default.WorkspaceDiscoveryResult,
                TimeSpan.FromSeconds(30),
                ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new(Array.Empty<SkillMetadata>(), null, string.Empty, true, "execution_target_unavailable");
        }
    }

    internal void HandleIncomingFrame(string json)
    {
        NodeEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize(json, ExecutionNodeJsonContext.Default.NodeEnvelope);
        }
        catch (JsonException)
        {
            return;
        }
        if (envelope is null) return;

        if (string.Equals(envelope.Kind, "rpc.response", StringComparison.Ordinal))
        {
            NodeRpcResponse? rpcResp;
            try
            {
                rpcResp = JsonSerializer.Deserialize(envelope.PayloadJson, ExecutionNodeJsonContext.Default.NodeRpcResponse);
            }
            catch (JsonException)
            {
                return;
            }
            if (rpcResp is not null && _pendingRpcs.TryRemove(rpcResp.RequestId, out var tcs))
            {
                tcs.TrySetResult(rpcResp);
            }
        }
        else if (string.Equals(envelope.Kind, "process.exited", StringComparison.Ordinal))
        {
            NodeProcessExited? exited;
            try
            {
                exited = JsonSerializer.Deserialize(envelope.PayloadJson, ExecutionNodeJsonContext.Default.NodeProcessExited);
            }
            catch (JsonException)
            {
                return;
            }
            if (exited is not null)
            {
                _activeDispatches.TryRemove(exited.DispatchId, out _);
                _tokens.RevokeByDispatch(exited.DispatchId);
                if (!string.IsNullOrWhiteSpace(exited.ProcessHandleId))
                {
                    _handleToDispatch.TryRemove(exited.ProcessHandleId, out _);
                    _handleAffinity.Remove(exited.ProcessHandleId);
                }
            }
        }
        else if (string.Equals(envelope.Kind, "ping", StringComparison.Ordinal))
        {
            _ = SendEnvelopeAsync(new NodeEnvelope(envelope.MessageId, "pong", "{}"), CancellationToken.None);
        }
    }

    internal async ValueTask SendKillAndCloseAsync(string reasonCode, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;

        FailAllPending();
        _tokens.RevokeByNodeEpoch(NodeId, TargetEpoch);
        _activeDispatches.Clear();
        _handleToDispatch.Clear();

        try
        {
            var killPayload = JsonSerializer.Serialize(new NodeKillCommand(reasonCode), ExecutionNodeJsonContext.Default.NodeKillCommand);
            await SendEnvelopeAsync(new NodeEnvelope("kill-" + Guid.NewGuid().ToString("N")[..8], "kill", killPayload), ct).ConfigureAwait(false);
        }
        catch (Exception) { /* best-effort kill frame */ }

        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, reasonCode, closeCts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception) { /* close race ignored */ }
    }

    internal void MarkDisconnected()
    {
        Interlocked.Exchange(ref _closed, 1);
        FailAllPending();
        _tokens.RevokeByNodeEpoch(NodeId, TargetEpoch);
        _activeDispatches.Clear();
        _handleToDispatch.Clear();
    }

    internal void DisposeSendLock()
    {
        if (Interlocked.Exchange(ref _lockDisposed, 1) != 0) return;
        try
        {
            if (_sendLock.Wait(250))
            {
                _sendLock.Dispose();
            }
        }
        catch (ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await SendKillAndCloseAsync("host_shutdown", CancellationToken.None).ConfigureAwait(false);
        DisposeSendLock();
        _socket.Dispose();
    }

    private bool MatchesBinding(ExecutionBinding binding)
        => binding is not null
           && string.Equals(binding.TargetId, TargetId, StringComparison.Ordinal)
           && binding.TargetEpoch == TargetEpoch;

    private void EnsureOpen()
    {
        if (IsClosed) throw new InvalidOperationException("execution_target_unavailable");
    }

    private async ValueTask<TResp> SendRpcAsync<TReq, TResp>(
        string op,
        TReq request,
        JsonTypeInfo<TReq> reqType,
        JsonTypeInfo<TResp> respType,
        TimeSpan timeout,
        CancellationToken ct)
    {
        EnsureOpen();
        var requestId = "rpc-" + Guid.NewGuid().ToString("N")[..12];
        var reqPayload = JsonSerializer.Serialize(request, reqType);
        var rpcPayload = JsonSerializer.Serialize(new NodeRpcRequest(requestId, op, reqPayload), ExecutionNodeJsonContext.Default.NodeRpcRequest);
        var tcs = new TaskCompletionSource<NodeRpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRpcs[requestId] = tcs;

        try
        {
            await SendEnvelopeAsync(new NodeEnvelope(requestId, "rpc.request", rpcPayload), ct).ConfigureAwait(false);
            var response = await tcs.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
            if (!response.Ok)
            {
                throw new InvalidOperationException(response.ErrorCode ?? "remote_rpc_failed");
            }
            return JsonSerializer.Deserialize(response.PayloadJson, respType)
                ?? throw new InvalidOperationException("remote_rpc_invalid_payload");
        }
        finally
        {
            _pendingRpcs.TryRemove(requestId, out _);
        }
    }

    private async ValueTask SendEnvelopeAsync(NodeEnvelope envelope, CancellationToken ct)
    {
        if (_socket.State != WebSocketState.Open || Volatile.Read(ref _lockDisposed) != 0)
            throw new InvalidOperationException("execution_target_unavailable");
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope, ExecutionNodeJsonContext.Default.NodeEnvelope));
        var acquired = false;
        try
        {
            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            if (_socket.State != WebSocketState.Open || Volatile.Read(ref _lockDisposed) != 0)
                throw new InvalidOperationException("execution_target_unavailable");
            await _socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            throw new InvalidOperationException("execution_target_unavailable");
        }
        finally
        {
            if (acquired)
            {
                try { _sendLock.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private void FailAllPending()
    {
        foreach (var pair in _pendingRpcs)
        {
            if (_pendingRpcs.TryRemove(pair.Key, out var tcs))
            {
                tcs.TrySetException(new InvalidOperationException("execution_target_unavailable"));
            }
        }
    }
}
