using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using BotAgent.ExecutionNode.Protocol;

namespace BotAgent.ExecutionNode;

/// <summary>
/// Outbound WebSocket client connecting a remote .NET 10 NativeAOT execution node to BotAgent Host,
/// verifying Server Pin, executing bounded RPCs inside WorkRoot, and honoring immediate kill signals.
/// </summary>
public sealed class ExecutionNodeWorker : IAsyncDisposable
{
    private readonly string _nodeId;
    private readonly string _workRoot;
    private readonly string _version;
    private readonly string _expectedServerPin;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private NodeLocalExecutor? _executor;
    private ClientWebSocket? _socket;

    public ExecutionNodeWorker(
        string nodeId,
        string workRoot,
        string expectedServerPin,
        string version = "2.0.1")
    {
        _nodeId = nodeId;
        _workRoot = workRoot;
        _expectedServerPin = (expectedServerPin ?? string.Empty).Trim().ToLowerInvariant();
        _version = version;
    }

    public string? AssignedTargetId { get; private set; }
    public long TargetEpoch { get; private set; }
    public bool KilledByHost { get; private set; }
    public string? KillReason { get; private set; }

    public async Task ConnectAndRunAsync(Uri wsUri, string pairingToken, CancellationToken ct = default)
    {
        using var socket = new ClientWebSocket();
        _socket = socket;
        await socket.ConnectAsync(wsUri, ct).ConfigureAwait(false);

        var hello = new NodeHello(
            _version,
            Guid.NewGuid().ToString("N")[..12],
            RuntimeInformation.OSDescription.Trim(),
            RuntimeInformation.OSArchitecture.ToString(),
            OperatingSystem.IsWindows() ? "cmd.exe" : "sh",
            _workRoot);
        var auth = new NodeAuthHello(_nodeId, pairingToken, _expectedServerPin, hello);
        await SendEnvelopeAsync(
            socket,
            new NodeEnvelope("hello-1", "auth.hello", JsonSerializer.Serialize(auth, NodeJsonContext.Default.NodeAuthHello)),
            ct).ConfigureAwait(false);

        var ackFrame = await ReadBoundedTextFrameAsync(socket, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("handshake_closed");
        var ackEnv = JsonSerializer.Deserialize(ackFrame, NodeJsonContext.Default.NodeEnvelope);
        var ack = ackEnv is not null && string.Equals(ackEnv.Kind, "auth.ack", StringComparison.Ordinal)
            ? JsonSerializer.Deserialize(ackEnv.PayloadJson, NodeJsonContext.Default.NodeAuthAck)
            : null;

        if (ack is null || !ack.Accepted)
        {
            throw new InvalidOperationException(ack?.ReasonCode ?? "auth_rejected");
        }

        if (!VerifyServerPin(ack.ServerPinSha256))
        {
            await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "server_pin_mismatch", CancellationToken.None).ConfigureAwait(false);
            throw new InvalidOperationException("server_pin_mismatch");
        }

        AssignedTargetId = ack.AssignedTargetId ?? ExecutionNodeProtocolLimits.TargetPrefix + _nodeId;
        TargetEpoch = ack.TargetEpoch;

        using var executor = new NodeLocalExecutor(
            _workRoot,
            AssignedTargetId,
            TargetEpoch,
            exited => _ = SendProcessExitedAsync(socket, exited));
        _executor = executor;

        while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            var frame = await ReadBoundedTextFrameAsync(socket, ct).ConfigureAwait(false);
            if (frame is null) break;

            var env = JsonSerializer.Deserialize(frame, NodeJsonContext.Default.NodeEnvelope);
            if (env is null) continue;

            if (string.Equals(env.Kind, "kill", StringComparison.Ordinal))
            {
                var killCmd = JsonSerializer.Deserialize(env.PayloadJson, NodeJsonContext.Default.NodeKillCommand);
                KilledByHost = true;
                KillReason = killCmd?.ReasonCode ?? "killed";
                executor.KillAllProcesses();
                break;
            }
            if (string.Equals(env.Kind, "rpc.request", StringComparison.Ordinal))
            {
                var rpc = JsonSerializer.Deserialize(env.PayloadJson, NodeJsonContext.Default.NodeRpcRequest);
                if (rpc is not null)
                {
                    _ = HandleRpcAsync(socket, executor, rpc, ct);
                }
            }
        }
    }

    private async Task HandleRpcAsync(ClientWebSocket socket, NodeLocalExecutor executor, NodeRpcRequest rpc, CancellationToken ct)
    {
        NodeRpcResponse response;
        try
        {
            response = rpc.Op switch
            {
                "bind" => Ok(rpc.RequestId, executor.Bind(Deserialize(rpc.PayloadJson, NodeJsonContext.Default.NodeBindRequest).RequestedCwd), NodeJsonContext.Default.ExecutionBinding),
                "file.read" => Ok(rpc.RequestId, await executor.ReadFileAsync(Deserialize(rpc.PayloadJson, NodeJsonContext.Default.NodeFileReadRequest), ct).ConfigureAwait(false), NodeJsonContext.Default.TargetFileReadResult),
                "file.write" => Ok(rpc.RequestId, await executor.WriteFileAsync(Deserialize(rpc.PayloadJson, NodeJsonContext.Default.NodeFileWriteRequest), ct).ConfigureAwait(false), NodeJsonContext.Default.TargetFileWriteResult),
                "file.edit" => Ok(rpc.RequestId, await executor.EditFileAsync(Deserialize(rpc.PayloadJson, NodeJsonContext.Default.NodeFileEditRequest), ct).ConfigureAwait(false), NodeJsonContext.Default.TargetFileWriteResult),
                "process.start" => Ok(rpc.RequestId, await executor.StartCommandAsync(Deserialize(rpc.PayloadJson, NodeJsonContext.Default.NodeCommandDispatch), ct).ConfigureAwait(false), NodeJsonContext.Default.TargetProcessStartResult),
                "process.stdin" => Ok(rpc.RequestId, await executor.WriteStdinAsync(Deserialize(rpc.PayloadJson, NodeJsonContext.Default.NodeWriteStdinRequest), ct).ConfigureAwait(false), NodeJsonContext.Default.TargetProcessIoResult),
                "process.terminate" => Ok(rpc.RequestId, new NodeBoolResult(executor.TerminateProcess(Deserialize(rpc.PayloadJson, NodeJsonContext.Default.NodeTerminateProcessRequest))), NodeJsonContext.Default.NodeBoolResult),
                "workspace.discover" => Ok(rpc.RequestId, executor.DiscoverWorkspace(Deserialize(rpc.PayloadJson, NodeJsonContext.Default.NodeDiscoverRequest)), NodeJsonContext.Default.WorkspaceDiscoveryResult),
                ExecutionNodeProtocolLimits.OpListDirectories => Ok(rpc.RequestId, executor.ListDirectories(Deserialize(rpc.PayloadJson, NodeJsonContext.Default.NodeListDirectoriesRequest)), NodeJsonContext.Default.TargetDirectoryListResult),
                _ => new NodeRpcResponse(rpc.RequestId, false, "{}", "unsupported_rpc_op"),
            };
        }
        catch (Exception ex)
        {
            response = new NodeRpcResponse(rpc.RequestId, false, "{}", ex.GetType().Name);
        }

        try
        {
            var respJson = JsonSerializer.Serialize(response, NodeJsonContext.Default.NodeRpcResponse);
            await SendEnvelopeAsync(socket, new NodeEnvelope(rpc.RequestId, "rpc.response", respJson), ct).ConfigureAwait(false);
        }
        catch (Exception) { /* disconnect race */ }
    }

    private async Task SendProcessExitedAsync(ClientWebSocket socket, NodeProcessExited exited)
    {
        try
        {
            if (socket.State != WebSocketState.Open) return;
            var json = JsonSerializer.Serialize(exited, NodeJsonContext.Default.NodeProcessExited);
            await SendEnvelopeAsync(socket, new NodeEnvelope("exit-" + exited.DispatchId, "process.exited", json), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception) { /* close race */ }
    }

    private async Task SendEnvelopeAsync(ClientWebSocket socket, NodeEnvelope envelope, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope, NodeJsonContext.Default.NodeEnvelope));
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (socket.State == WebSocketState.Open)
                await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private static async Task<string?> ReadBoundedTextFrameAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[8192];
        await using var ms = new MemoryStream();
        while (true)
        {
            var res = await socket.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (res.MessageType == WebSocketMessageType.Close) return null;
            if (res.Count > 0)
            {
                if (ms.Length + res.Count > ExecutionNodeProtocolLimits.MaxFrameBytes)
                    throw new InvalidOperationException("frame_too_large");
                await ms.WriteAsync(buffer.AsMemory(0, res.Count), ct).ConfigureAwait(false);
            }
            if (res.EndOfMessage) break;
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private bool VerifyServerPin(string? actualPin)
    {
        var normalized = (actualPin ?? string.Empty).Trim().ToLowerInvariant();
        var actualBytes = Encoding.UTF8.GetBytes(normalized);
        var expectedBytes = Encoding.UTF8.GetBytes(_expectedServerPin);
        return expectedBytes.Length == 64
            && actualBytes.Length == expectedBytes.Length
            && CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
    }

    private static T Deserialize<T>(string json, JsonTypeInfo<T> typeInfo)
        => JsonSerializer.Deserialize(json, typeInfo) ?? throw new InvalidOperationException("invalid_rpc_payload");

    private static NodeRpcResponse Ok<T>(string requestId, T result, JsonTypeInfo<T> typeInfo)
        => new(requestId, true, JsonSerializer.Serialize(result, typeInfo), null);

    public async ValueTask DisposeAsync()
    {
        _executor?.KillAllProcesses();
        if (_socket is not null && _socket.State == WebSocketState.Open)
        {
            try { await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "worker_dispose", CancellationToken.None).ConfigureAwait(false); }
            catch { /* ignore */ }
        }
        _sendLock.Dispose();
    }
}
