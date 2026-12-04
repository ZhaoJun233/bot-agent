using System.Text.Json.Nodes;
using BotAgent.Domain.Ports;

namespace BotAgent.Adapters.Panel;

/// <summary>路由怎么匹配。</summary>
internal enum PanelMatch
{
    Exact,
    ExactFile,
    Prefix,
}

internal sealed record PanelRequest(IInboundHttpContext Context, string Path, string Method, string Rest);

internal readonly record struct PanelRoute(string Method, PanelMatch Match, string Path, Func<PanelRequest, Task> Handler)
{
    public bool Matches(string method, string path, out string rest)
    {
        rest = string.Empty;
        if (Method != "*" && !string.Equals(Method, method, StringComparison.OrdinalIgnoreCase))
            return false;

        switch (Match)
        {
            case PanelMatch.Exact:
                return string.Equals(Path, path, StringComparison.OrdinalIgnoreCase);
            case PanelMatch.ExactFile:
                return string.Equals(Path, path.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
            default:
                if (!path.StartsWith(Path, StringComparison.OrdinalIgnoreCase)) return false;
                rest = path[Path.Length..];
                return true;
        }
    }
}

/// <summary>
/// Retained minimal host probe & metrics route table.
/// All control-plane APIs use ZBA (<c>/zba/v1/*</c>); platform inbound callbacks use <see cref="PlatformWebhookRegistry" />.
/// Legacy <c>/api/*</c> control-plane routes are retired in v2.0.
/// </summary>
public sealed partial class WebUiServer
{
    private IReadOnlyList<PanelRoute>? _routes;

    private IReadOnlyList<PanelRoute> Routes => _routes ??= BuildRoutes();

    private IReadOnlyList<PanelRoute> BuildRoutes() => new PanelRoute[]
    {
        new("*", PanelMatch.ExactFile, "/favicon.ico", (r) => WriteBytesAsync(r.Context, 204, "image/x-icon", Array.Empty<byte>())),
        new("GET", PanelMatch.Exact, "/healthz", (r) => WriteJsonAsync(r.Context, 200, new JsonObject
        {
            ["status"] = "ok",
            ["version"] = typeof(WebUiServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0"
        })),
        new("GET", PanelMatch.Exact, "/readyz", (r) =>
        {
            var (ready, payload) = BuildReadyzPayload(_platformRegistry, _source);
            return WriteJsonAsync(r.Context, ready ? 200 : 503, payload);
        }),
        new("GET", PanelMatch.Exact, "/status", (r) => WriteJsonAsync(r.Context, 200, BuildStatus())),
        new("GET", PanelMatch.Exact, "/metrics", (r) => WriteMetricsAsync(r.Context)),
    };

    private async Task RouteAsync(IInboundHttpContext context, string path, string method)
    {
        PanelRoute? matched = null;
        string rest = string.Empty;
        foreach (var route in Routes)
        {
            if (route.Matches(method, path, out rest))
            {
                matched = route;
                break;
            }
        }

        if (matched is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "not found", ["path"] = path });
            return;
        }

        if (matched.Value.Path.Equals("/status", StringComparison.OrdinalIgnoreCase) && !IsStatusAuthorized(context))
        {
            await WriteJsonAsync(context, 401, new JsonObject { ["error"] = "unauthorized" });
            return;
        }

        await matched.Value.Handler(new PanelRequest(context, path, method, rest));
    }
}
