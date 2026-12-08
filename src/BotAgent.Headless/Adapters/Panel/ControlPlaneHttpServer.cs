using System.Text;
using BotAgent.Adapters.Persistence;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Ports;
using BotAgent.Panel;
using BotAgent.Services;

namespace BotAgent.Adapters.Panel;

/// <summary>The listener and ZBA authentication exist before a business request handler can be attached.</summary>
internal sealed class ControlPlaneHttpServer : IAsyncDisposable, IDisposable
{
    private readonly ZbaEndpoint _endpoint;
    private readonly KestrelInboundHttpServer _transport;
    private readonly CancellationTokenSource _shutdown = new();
    private Func<IInboundHttpContext, Task>? _business;
    private AgentSessionStreamHandler? _agentStream;
    private int _disposed;

    internal ControlPlaneHttpServer(int port, ZbaEndpoint endpoint)
    {
        _endpoint = endpoint;
        var password = new PanelPasswordStore(Path.Combine(AppPaths.DataDir, "panel-password"));
        var bind = !password.IsConfigured ? "127.0.0.1"
            : EnvironmentAliases.Get("BOTAGENT_HEALTH_BIND", "QQCHAT_HEALTH_BIND")?.Trim() is { Length: > 0 } custom ? custom : "+";
        _transport = new(port, bind, DispatchAsync, message => FileLog.Write("Web", message));
    }

    internal string? ListeningOn => _transport.ListeningOn;
    internal IInboundHttpServer Server => _transport;
    internal IPlatformWebhookRegistry Webhooks => _transport.Webhooks;

    internal void Start() => _transport.Start();

    internal void AttachBusiness(WebUiServer web)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        web.AttachWebhookRegistry(_transport.Registry);
        web.StartRoutes();
        if (Interlocked.CompareExchange(ref _business, web.DispatchAsync, null) is not null)
            throw new InvalidOperationException("business_http_already_attached");
    }

    internal void DetachBusiness()
    {
        DetachAgentStream();
        Interlocked.Exchange(ref _business, null);
    }

    internal void AttachAgentStream(AgentSessionStreamHandler handler)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(handler);
        var prev = Interlocked.Exchange(ref _agentStream, handler);
        prev?.Dispose();
    }

    internal void DetachAgentStream()
        => Interlocked.Exchange(ref _agentStream, null)?.Dispose();

    private async Task DispatchAsync(IInboundHttpContext context)
    {
        var path = context.Request.Path;
        if (path.StartsWith("/zba/", StringComparison.OrdinalIgnoreCase))
        {
            if (_endpoint.TryMatchAgentSessionStream(context.Request.Method, path, out _))
            {
                try
                {
                    var handler = Volatile.Read(ref _agentStream);
                    if (handler is not null)
                    {
                        await handler.HandleAsync(context, _shutdown.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        await HandleUnavailableAgentStreamAsync(context, _shutdown.Token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    context.Response.Close();
                }
                return;
            }

            var maxBodyBytes = _endpoint.MaxBodyBytesFor(context.Request.Method, path);
            try { await ZbaInboundHttpAdapter.HandleAsync(context, _endpoint, maxBodyBytes, _shutdown.Token); }
            finally { context.Response.Close(); }
            return;
        }

        if (_transport.Registry.TryMatchWebSocket(path, out var wsRegistration) && wsRegistration is not null)
        {
            await _transport.Registry.DispatchWebSocketAsync(context, wsRegistration, _shutdown.Token).ConfigureAwait(false);
            return;
        }

        var business = Volatile.Read(ref _business);
        if (business is not null) { await business(context); return; }

        var health = path.Equals("/healthz", StringComparison.OrdinalIgnoreCase) && context.Request.Method == "GET";
        var body = health ? "{\"status\":\"degraded\",\"ready\":false,\"managementReady\":true}"
            : "{\"error\":\"business_unavailable\"}";
        context.Response.StatusCode = health ? 200 : 503;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.SetHeader("Cache-Control", "no-store");
        var bytes = Encoding.UTF8.GetBytes(body);
        context.Response.ContentLength = bytes.Length;
        try { await context.Response.Body.WriteAsync(bytes, _shutdown.Token); }
        finally { context.Response.Close(); }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        DetachBusiness();
        _shutdown.Cancel();
        await _transport.StopAsync(ct).ConfigureAwait(false);
        _shutdown.Dispose();
    }

    private async Task HandleUnavailableAgentStreamAsync(IInboundHttpContext context, CancellationToken ct)
    {
        var req = context.Request;
        var headers = new Dictionary<string, string>(req.GetAllHeaders(), StringComparer.OrdinalIgnoreCase);
        var auth = _endpoint.AuthorizeAgentSessionStream(
            req.Method, req.Path, req.RawQuery, headers, req.RemoteAddress?.ToString(), req.ContentLength);
        var response = auth.Ok
            ? _endpoint.CreateErrorResponse(503, "business_unavailable", "业务模块尚未就绪。")
            : auth.ErrorResponse!;
        await AgentSessionStreamHandler.WriteResponseAsync(context, response, ct).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        DetachBusiness();
        _shutdown.Cancel();
        _transport.Dispose();
        _shutdown.Dispose();
    }
}
