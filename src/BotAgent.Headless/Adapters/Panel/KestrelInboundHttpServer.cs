using System.Net;
using BotAgent.Domain.Ports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;

namespace BotAgent.Adapters.Panel;

/// <summary>
/// Minimal Kestrel inbound HTTP/WebSocket transport driver approved by ADR-0010 (zero MVC/Razor/Routing).
/// </summary>
internal sealed class KestrelInboundHttpServer : IInboundHttpServer
{
    private const int MaxConcurrentRequests = 32;
    private const long MaxBodyBytes = 64L * 1024 * 1024 + 1024;
    private static readonly TimeSpan GracefulDrainTimeout = TimeSpan.FromSeconds(5);

    private readonly int _port;
    private readonly string _bindAddress;
    private readonly Func<IInboundHttpContext, Task> _dispatch;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _concurrency = new(MaxConcurrentRequests, MaxConcurrentRequests);
    private readonly PlatformWebhookRegistry _webhooks;

    private WebApplication? _app;
    private int _disposed;

    internal KestrelInboundHttpServer(
        int port,
        string bindAddress,
        Func<IInboundHttpContext, Task> dispatch,
        Action<string> log,
        PlatformWebhookRegistry? webhooks = null)
    {
        _port = port;
        _bindAddress = bindAddress;
        _dispatch = dispatch ?? throw new ArgumentNullException(nameof(dispatch));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _webhooks = webhooks ?? new PlatformWebhookRegistry();
    }

    public string? ListeningOn { get; private set; }
    public IPlatformWebhookRegistry Webhooks => _webhooks;
    internal PlatformWebhookRegistry Registry => _webhooks;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_app is not null) return;

        var candidates = _bindAddress == "+" && OperatingSystem.IsWindows()
            ? new[] { "+", "127.0.0.1" }
            : new[] { _bindAddress };

        foreach (var bind in candidates)
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                WebApplication? candidate = null;
                try
                {
                    candidate = BuildApplication(bind);
                    Task.Run(() => candidate.StartAsync(_shutdown.Token)).GetAwaiter().GetResult();
                    _app = candidate;
                    ListeningOn = FormatListeningUrl(candidate, bind, _port);
                    _log($"面板已监听 {ListeningOn}（/ 、/healthz、/zba/*、/api/*）");
                    return;
                }
                catch (Exception exception)
                {
                    if (candidate is not null)
                    {
                        try { Task.Run(() => candidate.DisposeAsync().AsTask()).GetAwaiter().GetResult(); }
                        catch { /* cleanup failed candidate */ }
                    }

                    if (attempt < 4 && IsTransientBindFailure(exception))
                    {
                        Thread.Sleep(150);
                        continue;
                    }

                    _log($"绑定 {BuildCandidatePrefix(bind, _port)} 失败：{exception.Message}");
                    break;
                }
            }
        }

        _log($"面板无法启动（端口 {_port}）。可设 BOTAGENT_HEALTH_BIND=127.0.0.1，或 BOTAGENT_HEALTH_PORT=0 关闭。");
    }

    private WebApplication BuildApplication(string bind)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore();
        builder.WebHost.UseSockets();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(30);
            options.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(2);
            options.Limits.MaxRequestBodySize = MaxBodyBytes;
            options.Limits.MinRequestBodyDataRate = null;
            options.Limits.MinResponseDataRate = null;
            ConfigureEndpoint(options, bind, _port);
        });

        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
        app.Run(HandleHttpContextAsync);
        return app;
    }

    private async Task HandleHttpContextAsync(HttpContext httpContext)
    {
        var wrapped = new KestrelInboundHttpContext(httpContext);
        var path = wrapped.Request.Path;
        var bypassHttpConcurrency = httpContext.WebSockets.IsWebSocketRequest
            || path.Equals("/api/events", StringComparison.OrdinalIgnoreCase);

        if (bypassHttpConcurrency)
        {
            await ExecuteDispatchAsync(wrapped).ConfigureAwait(false);
            return;
        }

        if (!_concurrency.Wait(0))
        {
            if (!httpContext.Response.HasStarted)
            {
                httpContext.Response.StatusCode = 503;
                httpContext.Response.Headers["Retry-After"] = "1";
            }
            return;
        }

        try
        {
            await ExecuteDispatchAsync(wrapped).ConfigureAwait(false);
            var isClosing = !wrapped.Response.KeepAlive
                || string.Equals(httpContext.Request.Headers.Connection.ToString(), "close", StringComparison.OrdinalIgnoreCase)
                || string.Equals(httpContext.Response.Headers.Connection.ToString(), "close", StringComparison.OrdinalIgnoreCase);
            if (isClosing)
            {
                try
                {
                    await httpContext.Response.CompleteAsync().ConfigureAwait(false);
                    if (httpContext.Features.Get<ConnectionContext>() is { } connection)
                    {
                        // Flush finished HTTP response cleanly without waiting for unread request body drain.
                        await connection.Transport.Output.CompleteAsync().ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Client already disconnected or server stopping.
                }
            }
        }
        finally
        {
            try { _concurrency.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    private async Task ExecuteDispatchAsync(KestrelInboundHttpContext context)
    {
        try
        {
            await _dispatch(context).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested || context.RequestAborted.IsCancellationRequested)
        {
            // Shutdown or peer disconnect.
        }
        catch (Exception exception)
        {
            _log($"HTTP 请求处理失败（{exception.GetType().Name}）");
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = 500;
            }
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _shutdown.Cancel();
        var app = Interlocked.Exchange(ref _app, null);
        if (app is not null)
        {
            using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            drainCts.CancelAfter(GracefulDrainTimeout);
            try { await app.StopAsync(drainCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception) { }
            try { await app.DisposeAsync().ConfigureAwait(false); }
            catch (Exception) { }
        }
        ListeningOn = null;
        _shutdown.Dispose();
        _concurrency.Dispose();
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    public void Dispose()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            Task.Run(() => StopAsync(timeout.Token)).GetAwaiter().GetResult();
        }
        catch
        {
            // Best-effort sync fallback.
        }
    }

    private static void ConfigureEndpoint(KestrelServerOptions options, string bind, int port)
    {
        var normalized = bind.Trim();
        if (normalized is "+" or "*" or "0.0.0.0")
        {
            options.ListenAnyIP(port, ConfigureHttp1);
            return;
        }

        if (normalized.Equals("localhost", StringComparison.OrdinalIgnoreCase) || normalized == "127.0.0.1")
        {
            options.Listen(IPAddress.Loopback, port, ConfigureHttp1);
            return;
        }

        var ip = IPAddress.Parse(normalized.Trim('[', ']'));
        options.Listen(ip, port, ConfigureHttp1);
    }

    private static void ConfigureHttp1(ListenOptions listenOptions)
    {
        listenOptions.Protocols = HttpProtocols.Http1;
        listenOptions.Use(next => connection =>
        {
            connection.Features.Set(connection);
            return next(connection);
        });
    }

    private static string FormatListeningUrl(WebApplication app, string bind, int requestedPort)
    {
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
        if (addresses is { Count: > 0 })
        {
            foreach (var addr in addresses)
            {
                if (Uri.TryCreate(addr.Replace("[::]", "127.0.0.1").Replace("0.0.0.0", "127.0.0.1"), UriKind.Absolute, out var uri))
                {
                    return $"http://{bind}:{uri.Port}/";
                }
            }
        }
        return BuildCandidatePrefix(bind, requestedPort);
    }

    private static string BuildCandidatePrefix(string bind, int port) => $"http://{bind}:{port}/";

    private static bool IsTransientBindFailure(Exception exception)
        => exception is System.Net.Sockets.SocketException
           or IOException
           or Microsoft.AspNetCore.Connections.AddressInUseException;
}
