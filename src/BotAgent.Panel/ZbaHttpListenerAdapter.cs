using System.Net;
using System.Text;

namespace BotAgent.Panel;

/// <summary>把 in-box HttpListener 的一对请求/响应桥到 <see cref="ZbaEndpoint" />。不在这里做鉴权或路由。</summary>
public static class ZbaHttpListenerAdapter
{
    private const int PreAuthMaxBodyBytes = 64 * 1024;
    private static readonly TimeSpan BodyReadTimeout = TimeSpan.FromSeconds(30);

    public static async Task HandleAsync(
        HttpListenerContext context,
        ZbaEndpoint endpoint,
        int maxBodyBytes,
        CancellationToken ct)
    {
        var request = context.Request;
        var method = request.HttpMethod;
        var path = request.Url?.AbsolutePath ?? "/";
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in request.Headers)
        {
            var values = request.Headers.GetValues(name);
            if (values is { Length: > 0 }) headers[name] = string.Join(",", values);
        }

        var remoteAddress = request.RemoteEndPoint?.Address.ToString();
        if (request.ContentLength64 > PreAuthMaxBodyBytes)
        {
            var rejected = endpoint.PreAuthorizeLargeBody(method, path, headers, remoteAddress);
            if (rejected is not null)
            {
                await WriteResponseAsync(context, rejected, closeConnection: true, ct).ConfigureAwait(false);
                return;
            }
        }

        var effectiveMaxBodyBytes = Math.Max(maxBodyBytes, endpoint.MaxBodyBytesFor(method, path));
        if (!endpoint.IsLargeBodyRoute(method, path) && request.ContentLength64 > effectiveMaxBodyBytes)
        {
            effectiveMaxBodyBytes = Math.Max(1, effectiveMaxBodyBytes);
        }

        byte[] body;
        using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            readCts.CancelAfter(BodyReadTimeout);
            try
            {
                var (readBody, preAuthResponse) = await ReadBodyAsync(
                    request,
                    effectiveMaxBodyBytes,
                    () => endpoint.PreAuthorizeLargeBody(method, path, headers, remoteAddress),
                    readCts.Token).ConfigureAwait(false);
                if (preAuthResponse is not null)
                {
                    await WriteResponseAsync(context, preAuthResponse, closeConnection: true, ct).ConfigureAwait(false);
                    return;
                }
                body = readBody;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                var timeoutBody = Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":{\"code\":\"request_timeout\",\"message\":\"请求体读取超时。\"}}");
                var timeoutResponse = new ZbaResponse(
                    408,
                    "application/json; charset=utf-8",
                    timeoutBody,
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
                await WriteResponseAsync(context, timeoutResponse, closeConnection: true, ct).ConfigureAwait(false);
                return;
            }
        }

        var zbaRequest = new ZbaRequest(
            method,
            path,
            request.Url?.Query ?? string.Empty,
            headers,
            body,
            remoteAddress);

        var response = await endpoint.ProcessAsync(zbaRequest, ct).ConfigureAwait(false);
        await WriteResponseAsync(context, response, body.Length > effectiveMaxBodyBytes, ct).ConfigureAwait(false);
    }

    private static async Task WriteResponseAsync(
        HttpListenerContext context,
        ZbaResponse response,
        bool closeConnection,
        CancellationToken ct)
    {
        context.Response.StatusCode = response.Status;
        context.Response.ContentType = response.ContentType;
        foreach (var (name, value) in response.Headers)
        {
            try
            {
                context.Response.Headers[name] = value;
            }
            catch (ArgumentException)
            {
                // HttpListener 拒绝受保护的响应头时忽略；正文已经带安全错误码。
            }
        }

        if (closeConnection) context.Response.KeepAlive = false;
        context.Response.ContentLength64 = response.Body.Length;
        if (response.Body.Length > 0)
            await context.Response.OutputStream.WriteAsync(response.Body, ct).ConfigureAwait(false);
    }

    private static async Task<(byte[] Body, ZbaResponse? PreAuthRejected)> ReadBodyAsync(
        HttpListenerRequest request,
        int maxBodyBytes,
        Func<ZbaResponse?> preAuthorizeLargeBody,
        CancellationToken ct)
    {
        var limit = maxBodyBytes + 1;
        using var buffer = new MemoryStream(Math.Min(limit, 16 * 1024));
        var chunk = new byte[8192];
        var preAuthChecked = false;
        try
        {
            while (buffer.Length < limit)
            {
                if (!preAuthChecked && buffer.Length >= PreAuthMaxBodyBytes)
                {
                    preAuthChecked = true;
                    var rejected = preAuthorizeLargeBody();
                    if (rejected is not null)
                        return ([], rejected);
                }

                var remaining = limit - (int)buffer.Length;
                var read = await request.InputStream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, remaining)), ct)
                    .ConfigureAwait(false);
                if (read == 0) break;
                buffer.Write(chunk, 0, read);
            }
        }
        finally
        {
            Array.Clear(chunk);
        }

        return (buffer.ToArray(), null);
    }
}
