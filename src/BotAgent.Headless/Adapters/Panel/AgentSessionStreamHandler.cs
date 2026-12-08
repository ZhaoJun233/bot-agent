using System.Text.Json.Nodes;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Management;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Scheduler;
using BotAgent.Engine.Agent;
using BotAgent.Panel;

namespace BotAgent.Adapters.Panel;

/// <summary>
/// Streams live agent execution frames over Fail-Closed Bearer-only ZBA SSE (<c>GET /zba/v1/agent/sessions/{id}/stream</c>).
/// </summary>
internal sealed class AgentSessionStreamHandler : IDisposable
{
    private const int MaxStreamClients = 16;
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);

    private readonly ZbaEndpoint _endpoint;
    private readonly IManagedAuthorization _authorization;
    private readonly IAgentLiveStreamHub _hub;
    private readonly IAgentSessionRepository _sessions;
    private readonly object _clientsGate = new();
    private readonly HashSet<WebUiServer.SseClient> _clients = [];
    private int _disposed;

    internal AgentSessionStreamHandler(
        ZbaEndpoint endpoint,
        IManagedAuthorization authorization,
        IAgentLiveStreamHub hub,
        IAgentSessionRepository sessions)
    {
        _endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
        _authorization = authorization ?? throw new ArgumentNullException(nameof(authorization));
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
    }

    internal async Task HandleAsync(IInboundHttpContext context, CancellationToken serverShutdownCt)
    {
        var req = context.Request;
        var headers = new Dictionary<string, string>(req.GetAllHeaders(), StringComparer.OrdinalIgnoreCase);
        var remoteAddress = req.RemoteAddress?.ToString();

        var auth = _endpoint.AuthorizeAgentSessionStream(
            req.Method, req.Path, req.RawQuery, headers, remoteAddress, req.ContentLength);
        if (!auth.Ok || auth.Caller is null || string.IsNullOrEmpty(auth.SessionId))
        {
            await WriteResponseAsync(context, auth.ErrorResponse!, serverShutdownCt).ConfigureAwait(false);
            return;
        }

        var allowed = await _authorization.IsAllowedAsync(
            new ManagedAuthorizationRequest(auth.Caller, new ManagedObjectKey.Mcp(auth.SessionId), ManagedPermission.Execute, null),
            serverShutdownCt).ConfigureAwait(false);
        if (!allowed)
        {
            await WriteResponseAsync(context, _endpoint.CreateErrorResponse(403, "forbidden", "该操作需要管理员凭据。"), serverShutdownCt)
                .ConfigureAwait(false);
            return;
        }

        if (!TryGetAccessibleSession(auth.SessionId, out var sessionError))
        {
            await WriteResponseAsync(context, sessionError!, serverShutdownCt).ConfigureAwait(false);
            return;
        }

        var authGate = new object();
        var sseClient = new WebUiServer.SseClient(
            context.Response.Body,
            () => Volatile.Read(ref _disposed) == 0 && _endpoint.IsStreamStillAuthorized(req.Method, req.Path, headers, remoteAddress),
            authGate,
            WebUiServer.SseWriteTimeout,
            disposeStream: false,
            queueCapacity: AgentLiveStreamHub.SubscriberQueueCapacity + 64);

        if (!TryRegisterClient(sseClient, out var regError))
        {
            sseClient.Dispose();
            await WriteResponseAsync(context, regError!, serverShutdownCt).ConfigureAwait(false);
            return;
        }

        using var subscription = _hub.Subscribe(auth.SessionId, auth.AfterSeq, auth.StreamEpoch);
        context.Response.StatusCode = 200;
        context.Response.ContentType = "text/event-stream; charset=utf-8";
        context.Response.SendChunked = true;
        context.Response.SetHeader("Cache-Control", "no-store, no-cache");
        context.Response.SetHeader("X-Accel-Buffering", "no");
        context.Response.SetHeader("X-Zba-Contract", ZbaContract.Version);
        context.Response.SetHeader("Vary", "Authorization");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            serverShutdownCt, context.RequestAborted, sseClient.ClosedToken);
        var pumpTask = sseClient.RunPumpAsync(linked.Token);
        var producerTask = StreamFramesAndHeartbeatsAsync(sseClient, subscription, linked.Token);

        try
        {
            await Task.WhenAny(pumpTask, producerTask).ConfigureAwait(false);
        }
        finally
        {
            linked.Cancel();
            try { await Task.WhenAll(pumpTask, producerTask).ConfigureAwait(false); }
            catch { /* client disconnected or stopped */ }
            lock (_clientsGate)
            {
                _clients.Remove(sseClient);
            }
            sseClient.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        List<WebUiServer.SseClient> clients;
        lock (_clientsGate)
        {
            clients = [.. _clients];
            _clients.Clear();
        }
        foreach (var client in clients)
        {
            client.Dispose();
        }
    }

    private bool TryGetAccessibleSession(string sessionId, out ZbaResponse? error)
    {
        error = null;
        var access = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, SchedulerLimits.WorkspaceOwnerScopeKey, IsOwner: true);
        AgentSessionRecord? session;
        try
        {
            session = _sessions.GetSession(access, sessionId);
        }
        catch (UnauthorizedAccessException)
        {
            error = _endpoint.CreateErrorResponse(403, "scope_not_allowed", "禁止访问非工作台作用域会话。");
            return false;
        }

        if (session is null)
        {
            error = _endpoint.CreateErrorResponse(404, "session_not_found", "Agent 会话不存在。");
            return false;
        }

        return true;
    }

    private bool TryRegisterClient(WebUiServer.SseClient client, out ZbaResponse? error)
    {
        error = null;
        lock (_clientsGate)
        {
            if (_disposed != 0)
            {
                error = _endpoint.CreateErrorResponse(503, "business_unavailable", "实时流服务已停止。");
                return false;
            }
            if (_clients.Count >= MaxStreamClients)
            {
                error = _endpoint.CreateErrorResponse(429, "too_many_streams", "实时 SSE 连接数已达上限。");
                return false;
            }
            _clients.Add(client);
            return true;
        }
    }

    private static async Task StreamFramesAndHeartbeatsAsync(
        WebUiServer.SseClient sseClient,
        IAgentLiveStreamSubscription subscription,
        CancellationToken ct)
    {
        var readyPayload = new JsonObject
        {
            ["ok"] = true,
            ["streamEpoch"] = subscription.StreamEpoch,
            ["latestSeq"] = subscription.LatestSeq,
            ["oldestSeq"] = subscription.OldestBufferedSeq is long oldest ? JsonValue.Create(oldest) : null,
            ["replayGap"] = subscription.ReplayGap,
            ["seqReset"] = subscription.SeqReset,
            ["activeRunId"] = subscription.ActiveRunId is not null ? JsonValue.Create(subscription.ActiveRunId) : null,
        }.ToJsonString();

        try
        {
            // Write handshake and replay under direct backpressure so 512-frame bursts never overflow the live queue.
            await sseClient.SendEventAsync("ready", readyPayload, ct).ConfigureAwait(false);
            foreach (var frame in subscription.ReplayFrames)
            {
                var wireKind = AgentStreamEventCodecs.ToWireValue(frame.Kind);
                var json = ZbaEndpoint.SerializeStreamFrameJson(frame);
                await sseClient.SendEventWithIdAsync(frame.Seq, wireKind, json, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or UnauthorizedAccessException or TimeoutException or IOException)
        {
            sseClient.Dispose();
            return;
        }

        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var heartbeatTask = RunHeartbeatLoopAsync(sseClient, loopCts.Token);
        var liveTask = RunLiveLoopAsync(sseClient, subscription, loopCts.Token);
        try
        {
            await Task.WhenAny(heartbeatTask, liveTask).ConfigureAwait(false);
        }
        finally
        {
            loopCts.Cancel();
            try { await Task.WhenAll(heartbeatTask, liveTask).ConfigureAwait(false); }
            catch { /* cancelled or channel closed */ }
        }
    }

    private static async Task RunLiveLoopAsync(
        WebUiServer.SseClient sseClient,
        IAgentLiveStreamSubscription subscription,
        CancellationToken ct)
    {
        await foreach (var frame in subscription.ReadLiveAsync(ct).ConfigureAwait(false))
        {
            if (!EnqueueFrame(sseClient, frame)) break;
        }
    }

    private static async Task RunHeartbeatLoopAsync(WebUiServer.SseClient sseClient, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(HeartbeatInterval);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            if (!sseClient.TryEnqueueComment("heartbeat")) break;
        }
    }

    private static bool EnqueueFrame(WebUiServer.SseClient sseClient, AgentStreamFrame frame)
    {
        var wireKind = AgentStreamEventCodecs.ToWireValue(frame.Kind);
        var json = ZbaEndpoint.SerializeStreamFrameJson(frame);
        return sseClient.TryEnqueueEventWithId(frame.Seq, wireKind, json);
    }

    internal static async Task WriteResponseAsync(IInboundHttpContext context, ZbaResponse response, CancellationToken ct)
    {
        context.Response.StatusCode = response.Status;
        context.Response.ContentType = response.ContentType;
        foreach (var (name, value) in response.Headers)
        {
            context.Response.SetHeader(name, value);
        }
        context.Response.ContentLength = response.Body.Length;
        if (response.Body.Length > 0)
        {
            await context.Response.Body.WriteAsync(response.Body, ct).ConfigureAwait(false);
        }
    }
}
