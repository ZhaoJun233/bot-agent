using System.Text;
using BotAgent.Domain.Ports;

namespace BotAgent.Panel;

/// <summary>Bridges a transport-neutral <see cref="IInboundHttpContext"/> pair to <see cref="ZbaEndpoint"/> without duplicating transport logic.</summary>
public static class ZbaInboundHttpAdapter
{
    private const int PreAuthMaxBodyBytes = 64 * 1024;
    private static readonly TimeSpan BodyReadTimeout = TimeSpan.FromSeconds(30);

    public static async Task HandleAsync(
        IInboundHttpContext context,
        ZbaEndpoint endpoint,
        int maxBodyBytes,
        CancellationToken ct)
    {
        var request = context.Request;
        var method = request.Method;
        var path = request.Path;
        var headers = new Dictionary<string, string>(request.GetAllHeaders(), StringComparer.OrdinalIgnoreCase);
        var remoteAddress = request.RemoteAddress?.ToString();

        if (request.ContentLength > PreAuthMaxBodyBytes)
        {
            var rejected = endpoint.PreAuthorizeLargeBody(method, path, headers, remoteAddress);
            if (rejected is not null)
            {
                await WriteResponseAsync(context, rejected, closeConnection: true, ct).ConfigureAwait(false);
                return;
            }
        }

        var effectiveMaxBodyBytes = Math.Max(maxBodyBytes, endpoint.MaxBodyBytesFor(method, path));
        if (!endpoint.IsLargeBodyRoute(method, path) && request.ContentLength > effectiveMaxBodyBytes)
        {
            effectiveMaxBodyBytes = Math.Max(1, effectiveMaxBodyBytes);
        }

        byte[] body;
        using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct, context.RequestAborted))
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
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && !context.RequestAborted.IsCancellationRequested)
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
            request.RawQuery,
            headers,
            body,
            remoteAddress);

        var response = await endpoint.ProcessAsync(zbaRequest, ct).ConfigureAwait(false);
        await WriteResponseAsync(context, response, body.Length > effectiveMaxBodyBytes, ct).ConfigureAwait(false);
    }

    private static async Task WriteResponseAsync(
        IInboundHttpContext context,
        ZbaResponse response,
        bool closeConnection,
        CancellationToken ct)
    {
        context.Response.StatusCode = response.Status;
        context.Response.ContentType = response.ContentType;
        foreach (var (name, value) in response.Headers)
        {
            context.Response.SetHeader(name, value);
        }

        if (closeConnection) context.Response.KeepAlive = false;
        context.Response.ContentLength = response.Body.Length;
        if (response.Body.Length > 0)
            await context.Response.Body.WriteAsync(response.Body, ct).ConfigureAwait(false);
    }

    private static async Task<(byte[] Body, ZbaResponse? PreAuthRejected)> ReadBodyAsync(
        IInboundHttpRequest request,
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
                var read = await request.Body.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, remaining)), ct)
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
