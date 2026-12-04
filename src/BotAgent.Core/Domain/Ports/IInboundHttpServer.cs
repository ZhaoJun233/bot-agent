using System.Net;
using System.Net.WebSockets;
using System.Text;

namespace BotAgent.Domain.Ports;

/// <summary>Transport-neutral inbound HTTP request abstraction.</summary>
public interface IInboundHttpRequest
{
    string Method { get; }
    string Path { get; }
    string RawQuery { get; }
    Uri? Url { get; }
    string? ContentType { get; }
    Encoding ContentEncoding { get; }
    long ContentLength { get; }
    bool IsLocal { get; }
    bool IsSecureConnection { get; }
    IPAddress? RemoteAddress { get; }
    Stream Body { get; }

    string? GetHeader(string name);
    string[]? GetHeaderValues(string name);
    IReadOnlyDictionary<string, string> GetAllHeaders();
    string? GetQuery(string name);
    string[]? GetQueryValues(string name);
    string? GetCookie(string name);
}

/// <summary>Transport-neutral inbound HTTP response abstraction.</summary>
public interface IInboundHttpResponse
{
    int StatusCode { get; set; }
    string? ContentType { get; set; }
    long? ContentLength { get; set; }
    bool SendChunked { get; set; }
    bool KeepAlive { get; set; }
    bool HasStarted { get; }
    Stream Body { get; }

    void SetHeader(string name, string value);
    void AddHeader(string name, string value);
    Task FlushAsync(CancellationToken ct = default);
    void Close();
}

/// <summary>Transport-neutral inbound HTTP/WebSocket request context.</summary>
public interface IInboundHttpContext
{
    IInboundHttpRequest Request { get; }
    IInboundHttpResponse Response { get; }
    CancellationToken RequestAborted { get; }
    bool IsWebSocketRequest { get; }

    Task<WebSocket> AcceptWebSocketAsync(CancellationToken ct = default);
}

/// <summary>Declarative platform webhook route registration bound on host ingress.</summary>
public sealed record PlatformWebhookRegistration(
    string PlatformId,
    string RoutePath,
    IPlatformWebhookHandler Handler,
    Func<bool>? IsEnabled = null,
    int MaxBodyBytes = 1_048_576,
    int MaxConcurrency = 16,
    TimeSpan? BodyReadTimeout = null,
    string? DisabledErrorCode = null,
    string? DisabledReason = null);

/// <summary>Declarative platform reverse WebSocket endpoint registration bound on host ingress.</summary>
public sealed record PlatformWebSocketRegistration(
    string PlatformId,
    string RoutePath,
    Func<IInboundHttpContext, CancellationToken, Task> Handler,
    Func<bool>? IsEnabled = null,
    int MaxConcurrency = 16,
    TimeSpan? HandshakeTimeout = null);

/// <summary>Host-owned declarative registry for platform webhooks and WebSocket ingress routes.</summary>
public interface IPlatformWebhookRegistry
{
    IReadOnlyList<PlatformWebhookRegistration> Webhooks { get; }
    IReadOnlyList<PlatformWebSocketRegistration> WebSockets { get; }

    void RegisterWebhook(PlatformWebhookRegistration registration);
    bool UnregisterWebhook(string routePath);
    bool TryMatchWebhook(string method, string path, out PlatformWebhookRegistration? registration);

    void RegisterWebSocket(PlatformWebSocketRegistration registration);
    bool UnregisterWebSocket(string routePath);
    bool TryMatchWebSocket(string path, out PlatformWebSocketRegistration? registration);
}

/// <summary>Unified inbound HTTP/WebSocket server port owned by the host control plane.</summary>
public interface IInboundHttpServer : IAsyncDisposable, IDisposable
{
    string? ListeningOn { get; }
    IPlatformWebhookRegistry Webhooks { get; }

    void Start();
    Task StopAsync(CancellationToken ct = default);
}
