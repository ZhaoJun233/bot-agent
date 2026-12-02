using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using BotAgent.Domain.Ports;

namespace BotAgent.Adapters.Panel;

/// <summary>Host-owned declarative registry and unified dispatcher for platform webhooks and WebSocket ingress routes.</summary>
internal sealed class PlatformWebhookRegistry : IPlatformWebhookRegistry
{
    private static readonly TimeSpan DefaultBodyReadTimeout = TimeSpan.FromSeconds(30);

    private sealed record RegisteredWebhook(PlatformWebhookRegistration Registration, SemaphoreSlim Slots);
    private sealed record RegisteredWebSocket(PlatformWebSocketRegistration Registration, SemaphoreSlim Slots);

    private readonly ConcurrentDictionary<string, RegisteredWebhook> _webhooks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, RegisteredWebSocket> _webSockets = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<PlatformWebhookRegistration> Webhooks
        => _webhooks.Values.Select(entry => entry.Registration).ToArray();

    public IReadOnlyList<PlatformWebSocketRegistration> WebSockets
        => _webSockets.Values.Select(entry => entry.Registration).ToArray();

    public void RegisterWebhook(PlatformWebhookRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        var path = NormalizePath(registration.RoutePath);
        var normalized = registration with { RoutePath = path };
        var slots = new SemaphoreSlim(Math.Max(1, normalized.MaxConcurrency), Math.Max(1, normalized.MaxConcurrency));
        _webhooks[path] = new RegisteredWebhook(normalized, slots);
    }

    public bool UnregisterWebhook(string routePath)
        => !string.IsNullOrWhiteSpace(routePath) && _webhooks.TryRemove(NormalizePath(routePath), out _);

    public bool TryMatchWebhook(string method, string path, out PlatformWebhookRegistration? registration)
    {
        if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) &&
            _webhooks.TryGetValue(NormalizePath(path), out var entry))
        {
            registration = entry.Registration;
            return true;
        }

        registration = null;
        return false;
    }

    public void RegisterWebSocket(PlatformWebSocketRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        var path = NormalizePath(registration.RoutePath);
        var normalized = registration with { RoutePath = path };
        var slots = new SemaphoreSlim(Math.Max(1, normalized.MaxConcurrency), Math.Max(1, normalized.MaxConcurrency));
        _webSockets[path] = new RegisteredWebSocket(normalized, slots);
    }

    public bool UnregisterWebSocket(string routePath)
        => !string.IsNullOrWhiteSpace(routePath) && _webSockets.TryRemove(NormalizePath(routePath), out _);

    public bool TryMatchWebSocket(string path, out PlatformWebSocketRegistration? registration)
    {
        if (_webSockets.TryGetValue(NormalizePath(path), out var entry))
        {
            registration = entry.Registration;
            return true;
        }

        registration = null;
        return false;
    }

    internal async Task DispatchWebhookAsync(
        IInboundHttpContext context,
        PlatformWebhookRegistration registration,
        CancellationToken ct)
    {
        if (!_webhooks.TryGetValue(NormalizePath(registration.RoutePath), out var entry))
        {
            await WriteJsonAsync(context, 503, new JsonObject { ["error"] = "webhook_unavailable" }, ct).ConfigureAwait(false);
            return;
        }

        var current = entry.Registration;
        if (current.IsEnabled?.Invoke() == false)
        {
            var prefix = NormalizePlatformErrorPrefix(current.PlatformId);
            await WriteJsonAsync(context, 403, new JsonObject
            {
                ["error"] = current.DisabledErrorCode ?? $"{prefix}_channel_disabled",
                ["reason"] = current.DisabledReason ?? $"{prefix}_disabled",
            }, ct).ConfigureAwait(false);
            return;
        }

        var maxBodyBytes = Math.Max(1, current.MaxBodyBytes);
        if (context.Request.ContentLength > maxBodyBytes)
        {
            context.Response.KeepAlive = false;
            await WriteJsonAsync(context, 413, new JsonObject
            {
                ["error"] = "body_too_large",
                ["maxBytes"] = maxBodyBytes,
            }, ct).ConfigureAwait(false);
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, context.RequestAborted);
        if (!await entry.Slots.WaitAsync(0, linked.Token).ConfigureAwait(false))
        {
            await WriteJsonAsync(context, 429, new JsonObject { ["error"] = "webhook_overloaded" }, linked.Token).ConfigureAwait(false);
            return;
        }

        try
        {
            byte[]? rawBody;
            var timeout = current.BodyReadTimeout is { } custom && custom > TimeSpan.Zero ? custom : DefaultBodyReadTimeout;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(linked.Token))
            {
                readCts.CancelAfter(timeout);
                try
                {
                    rawBody = await ReadBoundedBodyAsync(context.Request.Body, maxBodyBytes, readCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!linked.IsCancellationRequested)
                {
                    context.Response.KeepAlive = false;
                    await WriteJsonAsync(context, 408, new JsonObject { ["error"] = "request_timeout" }, ct).ConfigureAwait(false);
                    return;
                }
            }

            if (rawBody is null)
            {
                context.Response.KeepAlive = false;
                await WriteJsonAsync(context, 413, new JsonObject
                {
                    ["error"] = "body_too_large",
                    ["maxBytes"] = maxBodyBytes,
                }, linked.Token).ConfigureAwait(false);
                return;
            }

            var explicitCharset = !string.IsNullOrWhiteSpace(context.Request.ContentType)
                && context.Request.ContentType.Contains("charset=", StringComparison.OrdinalIgnoreCase);
            var encoding = explicitCharset ? context.Request.ContentEncoding : Encoding.UTF8;
            var body = encoding.GetString(rawBody);

            var headers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in context.Request.GetAllHeaders())
            {
                headers[pair.Key] = pair.Value;
            }

            var (_, statusCode, responseBody) = await current.Handler
                .HandleWebhookAsync(body, headers, linked.Token)
                .ConfigureAwait(false);
            var responseBytes = Encoding.UTF8.GetBytes(responseBody);
            context.Response.StatusCode = statusCode;
            context.Response.ContentType = "application/json; charset=utf-8";
            context.Response.ContentLength = responseBytes.Length;
            if (responseBytes.Length > 0)
            {
                await context.Response.Body.WriteAsync(responseBytes, linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            // Host shutdown or client abort.
        }
        finally
        {
            entry.Slots.Release();
        }
    }

    internal async Task DispatchWebSocketAsync(
        IInboundHttpContext context,
        PlatformWebSocketRegistration registration,
        CancellationToken ct)
    {
        if (!_webSockets.TryGetValue(NormalizePath(registration.RoutePath), out var entry))
        {
            await WriteJsonAsync(context, 503, new JsonObject { ["error"] = "websocket_unavailable" }, ct).ConfigureAwait(false);
            return;
        }

        var current = entry.Registration;
        if (current.IsEnabled?.Invoke() == false)
        {
            await WriteJsonAsync(context, 403, new JsonObject { ["error"] = "websocket_channel_disabled" }, ct).ConfigureAwait(false);
            return;
        }

        if (!context.IsWebSocketRequest)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "websocket_upgrade_required" }, ct).ConfigureAwait(false);
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, context.RequestAborted);
        if (!await entry.Slots.WaitAsync(0, linked.Token).ConfigureAwait(false))
        {
            context.Response.SetHeader("Retry-After", "1");
            await WriteJsonAsync(context, 503, new JsonObject { ["error"] = "websocket_overloaded" }, linked.Token).ConfigureAwait(false);
            return;
        }

        try
        {
            await current.Handler(context, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            // Host shutdown or client disconnect.
        }
        finally
        {
            entry.Slots.Release();
        }
    }

    internal static string NormalizePath(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.Length == 0) return "/";
        if (!trimmed.StartsWith('/')) trimmed = "/" + trimmed;
        return trimmed.Length > 1 ? trimmed.TrimEnd('/') : trimmed;
    }

    private static string NormalizePlatformErrorPrefix(string platformId)
    {
        var normalized = Domain.Platforms.PlatformId.Normalize(platformId);
        return string.IsNullOrWhiteSpace(normalized) ? "platform" : normalized.Replace('.', '_');
    }

    private static async Task<byte[]?> ReadBoundedBodyAsync(Stream input, int maxBodyBytes, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var total = 0;
        await using var memory = new MemoryStream();
        while (true)
        {
            var read = await input.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maxBodyBytes) return null;
            await memory.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }

        return memory.ToArray();
    }

    private static async Task WriteJsonAsync(IInboundHttpContext context, int statusCode, JsonObject payload, CancellationToken ct)
    {
        if (context.Response.HasStarted) return;
        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString(WebUiServer.Json));
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength = bytes.Length;
        if (bytes.Length > 0)
        {
            await context.Response.Body.WriteAsync(bytes, ct).ConfigureAwait(false);
        }
    }
}
