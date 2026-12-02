using System.Net;
using System.Net.WebSockets;
using System.Text;
using BotAgent.Domain.Ports;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using MediaTypeHeaderValue = Microsoft.Net.Http.Headers.MediaTypeHeaderValue;

namespace BotAgent.Adapters.Panel;

/// <summary>Adapts an ASP.NET Core Kestrel <see cref="HttpContext"/> to transport-neutral <see cref="IInboundHttpContext"/>.</summary>
internal sealed class KestrelInboundHttpContext(HttpContext inner) : IInboundHttpContext
{
    public IInboundHttpRequest Request { get; } = new KestrelInboundHttpRequest(inner);
    public IInboundHttpResponse Response { get; } = new KestrelInboundHttpResponse(inner.Response);
    public CancellationToken RequestAborted => inner.RequestAborted;
    public bool IsWebSocketRequest => inner.WebSockets.IsWebSocketRequest;

    public Task<WebSocket> AcceptWebSocketAsync(CancellationToken ct = default)
        => inner.WebSockets.AcceptWebSocketAsync().WaitAsync(ct);

    internal static IPAddress? NormalizeAddress(IPAddress? address)
        => address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address;

    private sealed class KestrelInboundHttpRequest : IInboundHttpRequest
    {
        private readonly HttpContext _http;

        internal KestrelInboundHttpRequest(HttpContext http)
        {
            _http = http;
            Url = BuildRequestUri(http);
            Path = Url?.AbsolutePath ?? (http.Request.Path.HasValue ? http.Request.Path.Value! : "/");
            RemoteAddress = NormalizeAddress(http.Connection.RemoteIpAddress);
            IsLocal = ComputeIsLocal(RemoteAddress, NormalizeAddress(http.Connection.LocalIpAddress));
        }

        public string Method => _http.Request.Method;
        public string Path { get; }
        public string RawQuery => _http.Request.QueryString.Value ?? string.Empty;
        public Uri? Url { get; }
        public string? ContentType => _http.Request.ContentType;
        public Encoding ContentEncoding
            => MediaTypeHeaderValue.TryParse(_http.Request.ContentType, out var parsed) && parsed.Encoding is { } enc
                ? enc
                : Encoding.UTF8;
        public long ContentLength => _http.Request.ContentLength ?? -1L;
        public bool IsLocal { get; }
        public bool IsSecureConnection => _http.Request.IsHttps;
        public IPAddress? RemoteAddress { get; }
        public Stream Body => _http.Request.Body;

        public string? GetHeader(string name)
            => _http.Request.Headers.TryGetValue(name, out var values) && values.Count > 0 ? values.ToString() : null;

        public string[]? GetHeaderValues(string name)
            => _http.Request.Headers.TryGetValue(name, out var values) && values.Count > 0
                ? values.Where(v => v is not null).Select(v => v!).ToArray()
                : null;

        public IReadOnlyDictionary<string, string> GetAllHeaders()
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in _http.Request.Headers)
            {
                if (pair.Value.Count > 0) headers[pair.Key] = pair.Value.ToString();
            }
            return headers;
        }

        public string? GetQuery(string name)
            => _http.Request.Query.TryGetValue(name, out var values) && values.Count > 0 ? values.ToString() : null;

        public string[]? GetQueryValues(string name)
            => _http.Request.Query.TryGetValue(name, out var values) && values.Count > 0
                ? values.Where(v => v is not null).Select(v => v!).ToArray()
                : null;

        public string? GetCookie(string name)
            => _http.Request.Cookies.TryGetValue(name, out var value) ? value : null;

        private static bool ComputeIsLocal(IPAddress? remote, IPAddress? local)
            => remote is not null && (IPAddress.IsLoopback(remote) || (local is not null && remote.Equals(local)));

        private static Uri? BuildRequestUri(HttpContext http)
        {
            var rawTarget = http.Features.Get<IHttpRequestFeature>()?.RawTarget ?? string.Empty;
            var qIdx = rawTarget.IndexOf('?');
            var rawPath = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;
            if (rawPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                rawPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return Uri.TryCreate(rawTarget, UriKind.Absolute, out var absUri) ? absUri : null;
            }

            if (string.IsNullOrEmpty(rawPath) || !rawPath.StartsWith('/'))
            {
                rawPath = http.Request.Path.HasValue ? http.Request.Path.ToUriComponent() : "/";
            }

            var scheme = string.IsNullOrWhiteSpace(http.Request.Scheme) ? Uri.UriSchemeHttp : http.Request.Scheme;
            var port = http.Connection.LocalPort > 0 ? http.Connection.LocalPort : 80;
            var host = http.Request.Host.HasValue ? http.Request.Host.Value : $"127.0.0.1:{port}";
            var query = http.Request.QueryString.Value ?? string.Empty;
            return Uri.TryCreate($"{scheme}://{host}{rawPath}{query}", UriKind.Absolute, out var uri) ? uri : null;
        }
    }

    private sealed class KestrelInboundHttpResponse(HttpResponse response) : IInboundHttpResponse
    {
        private bool _sendChunked;
        private bool _keepAlive = true;

        public int StatusCode
        {
            get => response.StatusCode;
            set { if (!response.HasStarted) response.StatusCode = value; }
        }

        public string? ContentType
        {
            get => response.ContentType;
            set { if (!response.HasStarted) response.ContentType = value; }
        }

        public long? ContentLength
        {
            get => response.ContentLength;
            set { if (!response.HasStarted) response.ContentLength = value; }
        }

        public bool SendChunked
        {
            get => _sendChunked;
            set
            {
                _sendChunked = value;
                if (value && !response.HasStarted)
                {
                    response.ContentLength = null;
                    response.HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
                }
            }
        }

        public bool KeepAlive
        {
            get => _keepAlive;
            set
            {
                _keepAlive = value;
                if (!value && !response.HasStarted)
                {
                    response.Headers["Connection"] = "close";
                }
            }
        }

        public bool HasStarted => response.HasStarted;
        public Stream Body => response.Body;

        public void SetHeader(string name, string value)
        {
            if (!response.HasStarted) response.Headers[name] = value;
        }

        public void AddHeader(string name, string value)
        {
            if (!response.HasStarted) response.Headers.Append(name, value);
        }

        public Task FlushAsync(CancellationToken ct = default) => response.Body.FlushAsync(ct);

        public void Close()
        {
            // Kestrel finalizes the response stream when the request delegate completes.
        }
    }
}
