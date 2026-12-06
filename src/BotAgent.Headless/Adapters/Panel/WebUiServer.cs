using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using BotAgent.Adapters.Persistence;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Ports;
using BotAgent.Panel;
using BotAgent.Services;
using BotAgent.Services.Conversations;
using BotAgent.Services.NapCat;
using BotAgent.Services.OneBot;
using BotAgent.Services.Ops;
using BotAgent.Services.Qq;
using BotAgent.Services.Reply;
using BotAgent.Services.Settings;
using BotAgent.Services.Stickers;

namespace BotAgent.Adapters.Panel;

/// <summary>
/// Host HTTP ingress coordinator: mounts ZBA control plane (<c>/zba/v1/*</c>),
/// declarative platform webhooks/WS (<see cref="PlatformWebhookRegistry"/>),
/// and health/metrics probes (<c>/healthz</c>, <c>/readyz</c>, <c>/status</c>, <c>/metrics</c>).
/// Legacy <c>/api/*</c> control-plane endpoints are retired in v2.0.
/// </summary>
public sealed partial class WebUiServer : IDisposable
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };

    private readonly int _port;
    private readonly string _bind;
    private AppSettings _settings => _box.Current;

    private readonly SettingsBox _box;
    private readonly PanelPasswordStore _panelPassword;
    private readonly IQqChatSource _source;
    private readonly LoginQrService _loginQr;
    private readonly SettingsHotReload _settingsHotReload;
    private readonly IHttpFetcher _neteaseHttp;
    private readonly StickerService _stickers;
    private readonly ConversationRegistry _registry;
    private readonly ISecretsRepository _secrets;
    private readonly BotIdentity _identity;
    private readonly BotScheduler _scheduler;
    private readonly ReplyPipeline _reply;
    private readonly TurnTraceStore? _traces;
    private readonly ITraceArchive? _traceArchive;
    private readonly IHostFacts? _hostFacts;
    private readonly DatabaseBackupService? _backups;
    private readonly Func<IReadOnlyList<Domain.Ops.CircuitStatusSnapshot>>? _circuitStatusProvider;
    private readonly IPlatformRegistry? _platformRegistry;
    private readonly DateTimeOffset _startedAt = Clock.Now;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _clientsGate = new();
    private readonly List<SseClient> _clients = new();

    private KestrelInboundHttpServer? _transport;
    private PlatformWebhookRegistry _webhooks = new();
    private int _routesStarted;
    private int _disposed;
    private ZbaEndpoint? _zba;
    private BotAgent.Headless.Adapters.Execution.ExecutionNodeHub? _executionNodeHub;

    public void AttachZba(ZbaEndpoint endpoint) => _zba = endpoint ?? throw new ArgumentNullException(nameof(endpoint));

    internal void AttachExecutionNodes(BotAgent.Headless.Adapters.Execution.ExecutionNodeHub? hub)
    {
        _executionNodeHub = hub;
        MountExecutionNodeEndpoints();
    }

    internal IHttpFetcher NeteaseHttp => _neteaseHttp;
    internal IPlatformWebhookRegistry Webhooks => _webhooks;

    internal void AttachWebhookRegistry(PlatformWebhookRegistry registry)
    {
        _webhooks = registry ?? throw new ArgumentNullException(nameof(registry));
        MountPlatformWebhooks();
    }

    public WebUiServer(
        int port,
        SettingsBox box,
        IQqChatSource source,
        LoginQrService loginQr,
        IHttpFetcher neteaseHttp,
        SettingsHotReload settingsHotReload,
        StickerService stickers,
        ConversationRegistry registry,
        ISecretsRepository secrets,
        BotIdentity identity,
        BotScheduler scheduler,
        ReplyPipeline reply,
        DatabaseBackupService? backups = null,
        TurnTraceStore? traces = null,
        IHostFacts? hostFacts = null,
        Func<IReadOnlyList<Domain.Ops.CircuitStatusSnapshot>>? circuitStatusProvider = null,
        IPlatformRegistry? platformRegistry = null)
    {
        _port = port;
        _box = box;
        _panelPassword = new PanelPasswordStore(Path.Combine(AppPaths.DataDir, "panel-password"));
        _source = source;
        _loginQr = loginQr;
        _neteaseHttp = neteaseHttp;
        _settingsHotReload = settingsHotReload;
        _stickers = stickers;
        _registry = registry;
        _secrets = secrets;
        _identity = identity;
        _scheduler = scheduler;
        _reply = reply;
        _backups = backups;
        _traces = traces;
        _traceArchive = traces?.Archive;
        _hostFacts = hostFacts;
        _circuitStatusProvider = circuitStatusProvider;
        _platformRegistry = platformRegistry;

        WriteTtsConfToHost();
        _bind = !_panelPassword.IsConfigured
            ? "127.0.0.1"
            : EnvironmentAliases.Get("BOTAGENT_HEALTH_BIND", "QQCHAT_HEALTH_BIND")?.Trim() is { Length: > 0 } custom
                ? custom
                : "+";
    }

    private bool IsPlatformConnected(string platformId)
        => _platformRegistry is not null
            ? _platformRegistry.Adapters.Any(a => Domain.Platforms.PlatformId.Normalize(a.Context.PlatformId) == Domain.Platforms.PlatformId.Normalize(platformId) && a.IsConnected)
            : platformId == Domain.Platforms.PlatformId.QqPrivate && _source.IsConnected;

    private long InboundChannelDroppedCount
    {
        get
        {
            if (_platformRegistry is null) return 0;
            long total = 0;
            foreach (var diag in _platformRegistry.GetCapabilities<IPlatformDiagnosticsProvider>())
                total += diag.InboundChannelDropped;
            return total;
        }
    }

    public string? ListeningOn => _transport?.ListeningOn;

    public void Start()
    {
        StartRoutes();
        _transport ??= new KestrelInboundHttpServer(_port, _bind, DispatchAsync, message => FileLog.Write("Web", message), _webhooks);
        _transport.Start();
    }

    internal void StartRoutes()
    {
        _ = _settingsHotReload.ConfigurationAuthorization;
        MountPlatformWebhooks();
        if (Interlocked.Exchange(ref _routesStarted, 1) != 0) return;

        if (!_panelPassword.IsConfigured)
        {
            var tokenConfigured = !string.IsNullOrWhiteSpace(_settings.PanelToken);
            FileLog.Warn("Web", tokenConfigured
                ? $"当前面板未设置密码；已配置面板令牌，绑定限制为 127.0.0.1:{_port}。"
                : $"[安全警告] 当前面板未设置密码，已限制绑定 127.0.0.1:{_port}（仅限本机访问）；控制面请配置 BOTAGENT_ZBA_TOKEN。");
        }
    }

    internal async Task DispatchAsync(IInboundHttpContext context)
    {
        try
        {
            var path = context.Request.Path;
            var method = context.Request.Method;

            if (_zba is not null && path.StartsWith("/zba/", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    await ZbaInboundHttpAdapter.HandleAsync(context, _zba, _zba.MaxBodyBytesFor(method, path), _cts.Token);
                }
                finally
                {
                    context.Response.Close();
                }

                return;
            }

            if (_webhooks.TryMatchWebSocket(path, out var wsRegistration) && wsRegistration is not null)
            {
                await _webhooks.DispatchWebSocketAsync(context, wsRegistration, _cts.Token);
                return;
            }

            if (_webhooks.TryMatchWebhook(method, path, out var webhookRegistration) && webhookRegistration is not null)
            {
                await _webhooks.DispatchWebhookAsync(context, webhookRegistration, _cts.Token);
                return;
            }

            if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) &&
                path.StartsWith("/api/webhooks/", StringComparison.OrdinalIgnoreCase))
            {
                var slug = path["/api/webhooks/".Length..].Trim('/');
                var prefix = string.IsNullOrWhiteSpace(slug) ? "platform" : slug.Split('/')[0].ToLowerInvariant();
                await WriteJsonAsync(context, 503, new JsonObject
                {
                    ["error"] = $"{prefix}_gateway_not_loaded",
                    ["reason"] = "restart_required",
                });
                context.Response.Close();
                return;
            }

            try
            {
                await RouteAsync(context, path, method);
            }
            finally
            {
                try { context.Response.Close(); }
                catch { /* ignore */ }
            }
        }
        catch (Exception ex)
        {
            FileLog.Write("Web", $"请求处理异常: {ex.Message}");
            try
            {
                context.Response.StatusCode = 500;
                context.Response.Close();
            }
            catch { /* ignore */ }
        }
    }

    private bool IsStatusAuthorized(IInboundHttpContext context)
    {
        var expected = _settings.PanelToken?.Trim();
        if (string.IsNullOrEmpty(expected))
            return !_panelPassword.IsConfigured;
        var provided = context.Request.GetHeader("X-Panel-Token") ?? context.Request.GetQuery("token");
        return !string.IsNullOrEmpty(provided) &&
            CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(provided), Encoding.UTF8.GetBytes(expected));
    }

    public static bool IsUnsafeHttpMethod(string? method) =>
        string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(method, "PUT", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(method, "PATCH", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(method, "DELETE", StringComparison.OrdinalIgnoreCase);

    private static async Task WriteJsonAsync(IInboundHttpContext context, int status, JsonNode payload)
        => await WriteBytesAsync(context, status, "application/json; charset=utf-8",
            Encoding.UTF8.GetBytes(payload.ToJsonString(Json)));

    private static async Task WriteBytesAsync(IInboundHttpContext context, int status, string contentType, byte[] bytes)
    {
        context.Response.StatusCode = status;
        if (bytes.Length > 0 || status is not (204 or 304))
            context.Response.ContentType = contentType;

        if (bytes.Length > 512 && ShouldGzip(context.Request, contentType))
        {
            context.Response.SetHeader("Content-Encoding", "gzip");
            using var ms = new MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
                gzip.Write(bytes, 0, bytes.Length);
            var compressed = ms.ToArray();
            context.Response.ContentLength = compressed.Length;
            if (compressed.Length > 0)
                await context.Response.Body.WriteAsync(compressed);
            return;
        }

        if (bytes.Length > 0 || status is not (204 or 304))
            context.Response.ContentLength = bytes.Length;
        if (bytes.Length > 0)
            await context.Response.Body.WriteAsync(bytes);
    }

    private static bool ShouldGzip(IInboundHttpRequest request, string contentType)
    {
        var accept = request.GetHeader("Accept-Encoding");
        if (string.IsNullOrEmpty(accept) || !accept.Contains("gzip", StringComparison.OrdinalIgnoreCase))
            return false;

        return contentType.StartsWith("application/javascript", StringComparison.OrdinalIgnoreCase) ||
               contentType.StartsWith("text/css", StringComparison.OrdinalIgnoreCase) ||
               contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) ||
               contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) ||
               contentType.StartsWith("image/svg+xml", StringComparison.OrdinalIgnoreCase);
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        DisconnectSseClients();
        if (_transport is not null)
            await _transport.StopAsync(ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        DisconnectSseClients();
        try { _transport?.Dispose(); }
        catch { /* ignore */ }
    }
}
