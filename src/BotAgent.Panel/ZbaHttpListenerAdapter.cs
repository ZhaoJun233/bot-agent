using System.Net;
using System.Net.WebSockets;
using System.Text;
using BotAgent.Domain.Ports;

namespace BotAgent.Panel;

/// <summary>把 in-box HttpListener 的一对请求/响应桥到 <see cref="ZbaInboundHttpAdapter" />。保留给兼容探针与独立宿主调用。</summary>
public static class ZbaHttpListenerAdapter
{
    public static Task HandleAsync(
        HttpListenerContext context,
        ZbaEndpoint endpoint,
        int maxBodyBytes,
        CancellationToken ct)
        => ZbaInboundHttpAdapter.HandleAsync(new HttpListenerInboundContext(context), endpoint, maxBodyBytes, ct);

    private sealed class HttpListenerInboundContext(HttpListenerContext inner) : IInboundHttpContext
    {
        public IInboundHttpRequest Request { get; } = new HttpListenerInboundRequest(inner.Request);
        public IInboundHttpResponse Response { get; } = new HttpListenerInboundResponse(inner.Response);
        public CancellationToken RequestAborted => CancellationToken.None;
        public bool IsWebSocketRequest => inner.Request.IsWebSocketRequest;
        public Task<WebSocket> AcceptWebSocketAsync(CancellationToken ct = default)
            => throw new NotSupportedException("HttpListener WebSocket upgrade is not enabled on ZBA adapter.");
    }

    private sealed class HttpListenerInboundRequest(HttpListenerRequest inner) : IInboundHttpRequest
    {
        public string Method => inner.HttpMethod;
        public string Path => inner.Url?.AbsolutePath ?? "/";
        public string RawQuery => inner.Url?.Query ?? string.Empty;
        public Uri? Url => inner.Url;
        public string? ContentType => inner.ContentType;
        public Encoding ContentEncoding => inner.ContentEncoding;
        public long ContentLength => inner.ContentLength64;
        public bool IsLocal => inner.IsLocal;
        public bool IsSecureConnection => inner.IsSecureConnection;
        public IPAddress? RemoteAddress => inner.RemoteEndPoint?.Address;
        public Stream Body => inner.InputStream;

        public string? GetHeader(string name) => inner.Headers[name];
        public string[]? GetHeaderValues(string name) => inner.Headers.GetValues(name);

        public IReadOnlyDictionary<string, string> GetAllHeaders()
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in inner.Headers)
            {
                var values = inner.Headers.GetValues(name);
                if (values is { Length: > 0 }) headers[name] = string.Join(",", values);
            }
            return headers;
        }

        public string? GetQuery(string name) => inner.QueryString[name];
        public string[]? GetQueryValues(string name) => inner.QueryString.GetValues(name);
        public string? GetCookie(string name) => inner.Cookies[name]?.Value;
    }

    private sealed class HttpListenerInboundResponse(HttpListenerResponse inner) : IInboundHttpResponse
    {
        public int StatusCode { get => inner.StatusCode; set => inner.StatusCode = value; }
        public string? ContentType { get => inner.ContentType; set => inner.ContentType = value; }
        public long? ContentLength { get => inner.ContentLength64; set { if (value.HasValue) inner.ContentLength64 = value.Value; } }
        public bool SendChunked { get => inner.SendChunked; set => inner.SendChunked = value; }
        public bool KeepAlive { get => inner.KeepAlive; set => inner.KeepAlive = value; }
        public bool HasStarted => false;
        public Stream Body => inner.OutputStream;

        public void SetHeader(string name, string value)
        {
            try { inner.Headers[name] = value; }
            catch (ArgumentException) { /* HttpListener rejects protected headers */ }
        }

        public void AddHeader(string name, string value)
        {
            try { inner.Headers.Add(name, value); }
            catch (ArgumentException) { /* HttpListener rejects protected headers */ }
        }

        public Task FlushAsync(CancellationToken ct = default) => inner.OutputStream.FlushAsync(ct);
        public void Close() => inner.Close();
    }
}
