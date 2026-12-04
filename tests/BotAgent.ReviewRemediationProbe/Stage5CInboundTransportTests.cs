using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using BotAgent.Adapters.Panel;
using BotAgent.Domain.Ports;
using BotAgent.Panel;

namespace BotAgent.ReviewRemediationProbe;

/// <summary>Stage 5C regressions: minimal Kestrel ingress driver, declarative webhook/WS registry, ZBA over Kestrel, and zero MVC/Razor.</summary>
internal static class Stage5CInboundTransportTests
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        await VerifyMinimalKestrelHealthAndDrainAsync(check);
        await VerifyDeclarativeWebhookRegistryAsync(check);
        await VerifyDeclarativeWebSocketMountAsync(check);
        await VerifyZbaOverKestrelAsync(check);
        VerifyIpv4MappedIpv6Normalization(check);
        VerifyNoMvcRazorAndRouteDecoupling(check);
    }

    private static (IInboundHttpServer Server, MethodInfo DispatchWebhook, MethodInfo DispatchWebSocket) CreateKestrelServer(
        Func<IInboundHttpContext, IPlatformWebhookRegistry, Task> route)
    {
        var asm = typeof(WebUiServer).Assembly;
        var serverType = asm.GetType("BotAgent.Adapters.Panel.KestrelInboundHttpServer", throwOnError: true)!;
        var registryType = asm.GetType("BotAgent.Adapters.Panel.PlatformWebhookRegistry", throwOnError: true)!;
        var registry = Activator.CreateInstance(registryType, nonPublic: true)!;
        var webhooks = (IPlatformWebhookRegistry)registry;
        Func<IInboundHttpContext, Task> dispatch = ctx => route(ctx, webhooks);
        Action<string> log = _ => { };
        var server = (IInboundHttpServer)Activator.CreateInstance(
            serverType,
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            args: [0, "127.0.0.1", dispatch, log, registry],
            culture: null)!;
        var dispatchWebhook = registryType.GetMethod("DispatchWebhookAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var dispatchWs = registryType.GetMethod("DispatchWebSocketAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (server, dispatchWebhook, dispatchWs);
    }

    private static int ExtractPort(string? listeningOn)
    {
        if (string.IsNullOrWhiteSpace(listeningOn)) return 0;
        var normalized = listeningOn.Replace("+", "127.0.0.1").Replace("*", "127.0.0.1");
        return Uri.TryCreate(normalized, UriKind.Absolute, out var uri) ? uri.Port : 0;
    }

    private static async Task VerifyMinimalKestrelHealthAndDrainAsync(Action<bool, string> check)
    {
        var inFlightEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var (server, _, _) = CreateKestrelServer(async (ctx, _) =>
        {
            if (ctx.Request.Path == "/healthz")
            {
                var payload = Encoding.UTF8.GetBytes("{\"status\":\"ok\"}");
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                ctx.Response.ContentLength = payload.Length;
                await ctx.Response.Body.WriteAsync(payload);
                return;
            }

            if (ctx.Request.Path == "/drain-test")
            {
                inFlightEntered.TrySetResult();
                await releaseInFlight.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var payload = Encoding.UTF8.GetBytes("{\"drained\":true}");
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentLength = payload.Length;
                await ctx.Response.Body.WriteAsync(payload);
            }
        });

        server.Start();
        var port = ExtractPort(server.ListeningOn);
        check(port > 0, $"stage5c minimal Kestrel binds ephemeral port ({server.ListeningOn})");

        // Raw HTTP/1.0 CRLF request matching Docker HEALTHCHECK behavior
        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            using var stream = tcp.GetStream();
            var rawRequest = Encoding.ASCII.GetBytes($"GET /healthz HTTP/1.0\r\nHost: 127.0.0.1:{port}\r\n\r\n");
            await stream.WriteAsync(rawRequest);
            await stream.FlushAsync();

            using var reader = new StreamReader(stream, Encoding.UTF8);
            var rawResponse = await reader.ReadToEndAsync();
            check(rawResponse.StartsWith("HTTP/1.1 200 ", StringComparison.Ordinal) ||
                  rawResponse.StartsWith("HTTP/1.0 200 ", StringComparison.Ordinal),
                "stage5c raw HTTP/1.0 CRLF /healthz returns 200 OK");
            check(!rawResponse.Contains("\nServer:", StringComparison.OrdinalIgnoreCase),
                "stage5c Kestrel suppresses Server header (AddServerHeader=false)");
            check(rawResponse.Contains("\"status\":\"ok\"", StringComparison.Ordinal),
                "stage5c /healthz body returned");
        }

        // Verify graceful StopAsync drains in-flight request before returning
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        var inFlightTask = http.GetStringAsync("/drain-test");
        await inFlightEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopTask = server.StopAsync();
        await Task.Delay(100);
        check(!stopTask.IsCompleted, "stage5c StopAsync waits for active HTTP request to drain");
        releaseInFlight.TrySetResult();
        var drainBody = await inFlightTask.WaitAsync(TimeSpan.FromSeconds(5));
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5));
        check(drainBody.Contains("\"drained\":true", StringComparison.Ordinal) && server.ListeningOn is null,
            "stage5c StopAsync drains in-flight response cleanly and clears ListeningOn");
    }

    private sealed class SyntheticWebhookHandler : IPlatformWebhookHandler
    {
        private readonly Func<string, IReadOnlyDictionary<string, string?>, CancellationToken, Task<(bool, int, string)>> _fn;
        public SyntheticWebhookHandler(
            string routePath,
            Func<string, IReadOnlyDictionary<string, string?>, CancellationToken, Task<(bool, int, string)>> fn)
        {
            RoutePath = routePath;
            _fn = fn;
        }
        public string PlatformId => "synthetic-chat";
        public string RoutePath { get; }
        public Task<(bool Accepted, int StatusCode, string ResponseBody)> HandleWebhookAsync(
            string body, IReadOnlyDictionary<string, string?> headers, CancellationToken ct = default)
            => _fn(body, headers, ct);
    }

    private static async Task VerifyDeclarativeWebhookRegistryAsync(Action<bool, string> check)
    {
        var enabled = true;
        var heldStarted = new SemaphoreSlim(0, 2);
        var heldRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? observedHeader = null;

        IInboundHttpServer? holder = null;
        MethodInfo? dispatchWebhookMethod = null;
        var (server, whMethod, _) = CreateKestrelServer(async (ctx, registry) =>
        {
            if (registry.TryMatchWebhook(ctx.Request.Method, ctx.Request.Path, out var reg) && reg is not null)
            {
                await ((Task)dispatchWebhookMethod!.Invoke(registry, [ctx, reg, CancellationToken.None])!).ConfigureAwait(false);
                return;
            }
            ctx.Response.StatusCode = 404;
        });
        holder = server;
        dispatchWebhookMethod = whMethod;

        var handler = new SyntheticWebhookHandler("/api/webhooks/synthetic-chat", async (body, headers, ct) =>
        {
            headers.TryGetValue("X-Synthetic-Sig", out observedHeader);
            if (body.Contains("hold", StringComparison.Ordinal))
            {
                heldStarted.Release();
                await heldRelease.Task.WaitAsync(ct);
            }
            return (true, 200, "{\"ok\":true}");
        });

        server.Webhooks.RegisterWebhook(new PlatformWebhookRegistration(
            "synthetic-chat",
            handler.RoutePath,
            handler,
            IsEnabled: () => enabled,
            MaxBodyBytes: 1024,
            MaxConcurrency: 2,
            BodyReadTimeout: TimeSpan.FromSeconds(5)));

        server.Start();
        try
        {
            var port = ExtractPort(server.ListeningOn);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/synthetic-chat")
            {
                Content = new StringContent("{\"msg\":\"hello\"}", Encoding.UTF8, "application/json")
            })
            {
                req.Headers.Add("X-Synthetic-Sig", "sig-123");
                using var resp = await http.SendAsync(req);
                check((int)resp.StatusCode == 200 && observedHeader == "sig-123",
                    "stage5c declarative webhook dispatches valid POST with case-insensitive headers");
            }

            enabled = false;
            using (var disabledResp = await http.PostAsync("/api/webhooks/synthetic-chat", new StringContent("{}", Encoding.UTF8, "application/json")))
            {
                var errText = await disabledResp.Content.ReadAsStringAsync();
                check((int)disabledResp.StatusCode == 403 && errText.Contains("synthetic-chat_channel_disabled", StringComparison.Ordinal),
                    "stage5c disabled declarative webhook fails closed with 403");
            }
            enabled = true;

            // Pre-read declared Content-Length rejection (no body written)
            var declared413 = await PostDeclaredLengthAsync(port, "/api/webhooks/synthetic-chat", 1025);
            check(declared413 == 413, $"stage5c oversized Content-Length fails with 413 before body read (got {declared413})");

            // Chunked / streamed body exceeding MaxBodyBytes (omit Content-Length header via custom HttpContent)
            using (var chunkedResp = await http.PostAsync("/api/webhooks/synthetic-chat", new StreamingChunkedContent(2048)))
            {
                check((int)chunkedResp.StatusCode == 413,
                    $"stage5c oversized chunked webhook body fails with 413 (got {(int)chunkedResp.StatusCode})");
            }

            // Concurrency cap = 2 => 3rd concurrent request gets 429 webhook_overloaded
            var h1 = http.PostAsync("/api/webhooks/synthetic-chat", new StringContent("hold1", Encoding.UTF8, "application/json"));
            var h2 = http.PostAsync("/api/webhooks/synthetic-chat", new StringContent("hold2", Encoding.UTF8, "application/json"));
            await heldStarted.WaitAsync();
            await heldStarted.WaitAsync();
            using (var overflowResp = await http.PostAsync("/api/webhooks/synthetic-chat", new StringContent("{\"msg\":\"3\"}", Encoding.UTF8, "application/json")))
            {
                check((int)overflowResp.StatusCode == 429,
                    $"stage5c declarative webhook enforces MaxConcurrency=2 with 429 (got {(int)overflowResp.StatusCode})");
            }
            heldRelease.TrySetResult();
            await Task.WhenAll(h1, h2);

            check(server.Webhooks.UnregisterWebhook("/api/webhooks/synthetic-chat")
                  && !server.Webhooks.TryMatchWebhook("POST", "/api/webhooks/synthetic-chat", out _),
                "stage5c UnregisterWebhook removes declarative route cleanly");
        }
        finally
        {
            await holder.StopAsync();
        }
    }

    private sealed class StreamingChunkedContent(int totalBytes) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var chunk = Encoding.ASCII.GetBytes(new string('A', 256));
            var sent = 0;
            while (sent < totalBytes)
            {
                var n = Math.Min(chunk.Length, totalBytes - sent);
                await stream.WriteAsync(chunk.AsMemory(0, n));
                await stream.FlushAsync();
                sent += n;
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private static async Task<int> PostDeclaredLengthAsync(int port, string path, long declaredBytes)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        using var stream = tcp.GetStream();
        var raw = Encoding.ASCII.GetBytes(
            $"POST {path} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nContent-Type: application/json\r\nContent-Length: {declaredBytes}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(raw);
        await stream.FlushAsync();

        using var reader = new StreamReader(stream, Encoding.ASCII);
        var statusLine = await reader.ReadLineAsync();
        if (string.IsNullOrWhiteSpace(statusLine)) return 0;
        var parts = statusLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && int.TryParse(parts[1], out var code) ? code : 0;
    }

    private static async Task VerifyDeclarativeWebSocketMountAsync(Action<bool, string> check)
    {
        MethodInfo? dispatchWsMethod = null;
        var wsConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var (server, _, wsMethod) = CreateKestrelServer(async (ctx, registry) =>
        {
            if (registry.TryMatchWebSocket(ctx.Request.Path, out var reg) && reg is not null)
            {
                await ((Task)dispatchWsMethod!.Invoke(registry, [ctx, reg, CancellationToken.None])!).ConfigureAwait(false);
                return;
            }
            ctx.Response.StatusCode = 404;
        });
        dispatchWsMethod = wsMethod;

        server.Webhooks.RegisterWebSocket(new PlatformWebSocketRegistration(
            "synthetic-ws",
            "/ws/synthetic-platform",
            async (ctx, ct) =>
            {
                using var ws = await ctx.AcceptWebSocketAsync(ct);
                wsConnected.TrySetResult();
                var buffer = new byte[1024];
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    var res = await ws.ReceiveAsync(buffer, ct);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", ct);
                        break;
                    }
                    await ws.SendAsync(buffer.AsMemory(0, res.Count), WebSocketMessageType.Text, true, ct);
                }
            },
            MaxConcurrency: 1));

        server.Start();
        try
        {
            var port = ExtractPort(server.ListeningOn);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            using (var nonWs = await http.GetAsync("/ws/synthetic-platform"))
            {
                check((int)nonWs.StatusCode == 400,
                    $"stage5c non-WebSocket request to declarative WS route returns 400 (got {(int)nonWs.StatusCode})");
            }

            using var ws1 = new ClientWebSocket();
            await ws1.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws/synthetic-platform"), CancellationToken.None);
            await wsConnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await ws1.SendAsync(Encoding.UTF8.GetBytes("synthetic-ws-ping"), WebSocketMessageType.Text, true, CancellationToken.None);
            var recvBuf = new byte[256];
            var recv = await ws1.ReceiveAsync(recvBuf, CancellationToken.None);
            check(Encoding.UTF8.GetString(recvBuf, 0, recv.Count) == "synthetic-ws-ping",
                "stage5c Kestrel declarative WebSocket echoes text frame");

            // 2nd concurrent connection must fail cleanly with MaxConcurrency=1
            using var ws2 = new ClientWebSocket();
            var secondRejected = false;
            try
            {
                await ws2.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws/synthetic-platform"), CancellationToken.None);
            }
            catch (WebSocketException)
            {
                secondRejected = true;
            }
            check(secondRejected, "stage5c declarative WS MaxConcurrency=1 rejects 2nd concurrent connection");

            await ws1.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        }
        finally
        {
            await server.StopAsync();
        }
    }

    private class StubZbaBackendProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IZbaBackend.GetHealthAsync))
            {
                return new ValueTask<ZbaHealth>(new ZbaHealth(
                    "ok", true, true, ZbaContract.Version, new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero)));
            }
            var ret = targetMethod?.ReturnType;
            if (ret is null || ret == typeof(void)) return null;
            if (ret == typeof(Task)) return Task.CompletedTask;
            if (ret.IsValueType) return Activator.CreateInstance(ret);
            return null;
        }
    }

    private static async Task VerifyZbaOverKestrelAsync(Action<bool, string> check)
    {
        var backend = DispatchProxy.Create<IZbaBackend, StubZbaBackendProxy>();
        var endpoint = new ZbaEndpoint(
            backend,
            new ZbaOptions { AdminToken = "synthetic-admin-5c", ReadToken = "synthetic-read-5c" },
            () => new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero),
            "2.0.0-alpha",
            "synthetic-5c");

        var (server, _, _) = CreateKestrelServer(async (ctx, _) =>
        {
            if (ctx.Request.Path.StartsWith("/zba/", StringComparison.OrdinalIgnoreCase))
            {
                var max = endpoint.MaxBodyBytesFor(ctx.Request.Method, ctx.Request.Path);
                await ZbaInboundHttpAdapter.HandleAsync(ctx, endpoint, max, CancellationToken.None);
                return;
            }
            if (ctx.Request.Path == "/partial-reject")
            {
                var body = Encoding.UTF8.GetBytes("{\"error\":\"busy\"}");
                ctx.Response.StatusCode = 429;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                ctx.Response.ContentLength = body.Length;
                await ctx.Response.Body.WriteAsync(body);
                return;
            }
            ctx.Response.StatusCode = 404;
        });

        server.Start();
        try
        {
            var port = ExtractPort(server.ListeningOn);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            using var health = await http.GetAsync("/zba/v1/health");
            var contract = health.Headers.TryGetValues("X-Zba-Contract", out var values) ? values.FirstOrDefault() : null;
            check((int)health.StatusCode == 200 && contract == ZbaContract.Version,
                "stage5c ZbaInboundHttpAdapter serves /zba/v1/health over Kestrel with contract header");

            // Unauthenticated POST with declared >64KiB triggers PreAuthorizeLargeBody 401 before body buffering
            var unauthLargeStatus = await PostDeclaredLengthAsync(port, "/zba/v1/configuration/save", 70 * 1024);
            check(unauthLargeStatus == 401,
                $"stage5c ZBA over Kestrel rejects >64KiB unauthenticated POST pre-auth (got {unauthLargeStatus})");

            // Partial-body POST with Connection: close must flush full response + clean FIN immediately without unread drain hang
            using var partialTcp = new TcpClient();
            await partialTcp.ConnectAsync(IPAddress.Loopback, port);
            using var partialStream = partialTcp.GetStream();
            var partialHeader = Encoding.ASCII.GetBytes(
                $"POST /partial-reject HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nContent-Type: application/json\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{{");
            await partialStream.WriteAsync(partialHeader);
            await partialStream.FlushAsync();
            using var partialReader = new StreamReader(partialStream, Encoding.UTF8, leaveOpen: true);
            var partialResponse = await partialReader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(1));
            check(partialResponse.StartsWith("HTTP/1.1 429", StringComparison.Ordinal)
                  && partialResponse.Contains("\"busy\"", StringComparison.Ordinal),
                "stage5c Kestrel Connection: close partial-body rejection completes cleanly within 1s");
        }
        finally
        {
            await server.StopAsync();
        }
    }

    private static void VerifyIpv4MappedIpv6Normalization(Action<bool, string> check)
    {
        var ctxType = typeof(WebUiServer).Assembly.GetType("BotAgent.Adapters.Panel.KestrelInboundHttpContext", throwOnError: true)!;
        var normalize = ctxType.GetMethod("NormalizeAddress", BindingFlags.Static | BindingFlags.NonPublic)!;
        var mappedLoopback = IPAddress.Loopback.MapToIPv6();
        var result = (IPAddress?)normalize.Invoke(null, [mappedLoopback]);
        check(result is not null && result.AddressFamily == AddressFamily.InterNetwork && IPAddress.IsLoopback(result),
            "stage5c KestrelInboundHttpContext normalizes ::ffff:127.0.0.1 to IPv4 loopback for IsLocal/SameOrigin parity");
    }

    private static void VerifyNoMvcRazorAndRouteDecoupling(Action<bool, string> check)
    {
        var loaded = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name ?? string.Empty).ToArray();
        var referenced = typeof(WebUiServer).Assembly.GetReferencedAssemblies().Select(a => a.Name ?? string.Empty).ToArray();
        check(!referenced.Any(name => name.Contains("AspNetCore.Mvc", StringComparison.OrdinalIgnoreCase)
                                   || name.Contains("AspNetCore.Razor", StringComparison.OrdinalIgnoreCase)),
            "stage5c Headless does not statically reference ASP.NET Core MVC or Razor");
        check(!loaded.Any(name => name.StartsWith("Microsoft.AspNetCore.Mvc", StringComparison.OrdinalIgnoreCase)
                               || name.StartsWith("Microsoft.AspNetCore.Razor", StringComparison.OrdinalIgnoreCase)),
            "stage5c runtime loads zero MVC or Razor assemblies after Kestrel startup");

        var root = FindRepoRoot();
        var routesText = File.ReadAllText(Path.Combine(root, "src", "BotAgent.Headless", "Adapters", "Panel", "PanelRoutes.cs"));
        check(!routesText.Contains("/api/webhooks/feishu", StringComparison.OrdinalIgnoreCase),
            "stage5c PanelRoutes.cs no longer hardcodes platform webhook routes");
        var headlessCsproj = File.ReadAllText(Path.Combine(root, "src", "BotAgent.Headless", "BotAgent.Headless.csproj"));
        check(headlessCsproj.Contains("<Project Sdk=\"Microsoft.NET.Sdk\">", StringComparison.Ordinal)
              && headlessCsproj.Contains("<FrameworkReference Include=\"Microsoft.AspNetCore.App\" />", StringComparison.Ordinal),
            "stage5c Headless uses Microsoft.NET.Sdk + FrameworkReference Microsoft.AspNetCore.App (ADR-0010)");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Repository root not found");
    }
}
