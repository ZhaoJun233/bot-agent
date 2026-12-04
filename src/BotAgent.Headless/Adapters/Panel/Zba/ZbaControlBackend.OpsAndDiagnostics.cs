using System.Text.Json.Nodes;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Plugins;
using BotAgent.Panel;
using BotAgent.Services.Net;

namespace BotAgent.Adapters.Panel.Zba;

internal sealed partial class ZbaControlBackend
{
    private ZbaHostBackend RequireHostBackend(CancellationToken ct)
        => RequireBusiness(ct) as ZbaHostBackend
            ?? throw new ZbaBackendException(503, "business_unavailable", "业务组件不可用；管理与原操作键查询仍可使用。");

    private PluginHttpBinding<ConfigurationCaller> BindResearchForwarding()
        => ResearchHttpContract.Bind<ConfigurationCaller>(_ => RequireHostBackend(CancellationToken.None).ResearchDiagnostics);

    private PluginHttpBinding<ConfigurationCaller> BindOpsForwarding()
        => OpsHttpContract.Bind<ConfigurationCaller>(
            (c, ct) => ForwardOpsAsync(c, "ops.backup.status", null, ct),
            (c, ct) => ForwardOpsAsync(c, "ops.backup.run", null, ct),
            (c, ct) => ForwardOpsAsync(c, "ops.health_report.status", null, ct),
            (c, req, ct) => ForwardOpsAsync(c, "ops.health_report.run", req, ct),
            (c, ct) => ForwardOpsAsync(c, "ops.deploy.status", null, ct),
            (c, req, ct) => ForwardOpsAsync(c, "ops.deploy.upload", req, ct),
            (c, req, ct) => ForwardOpsAsync(c, "ops.deploy.url", req, ct),
            (c, ct) => ForwardOpsAsync(c, "ops.deploy.rollback", null, ct),
            (c, ct) => ForwardOpsAsync(c, "ops.restart", null, ct),
            (c, ct) => ForwardOpsAsync(c, "ops.tools.list", null, ct),
            (c, ct) => ForwardOpsAsync(c, "ops.dashboard.read", null, ct),
            (c, ct) => ForwardOpsAsync(c, "ops.participation.read", null, ct),
            (c, ct) => ForwardOpsAsync(c, "ops.local.status", null, ct),
            (c, req, ct) => ForwardOpsAsync(c, "ops.local.inject", req, ct),
            (c, req, ct) => ForwardOpsAsync(c, "ops.qqlogin.snapshot", req, ct),
            (c, ct) => ForwardOpsAsync(c, "ops.agent.status", null, ct),
            (c, ct) => ForwardOpsAsync(c, "ops.stickers.status", null, ct),
            (c, ct) => ForwardOpsAsync(c, "ops.stickers.curate", null, ct),
            (c, ct) => ForwardOpsAsync(c, "ops.conversations.list", null, ct),
            (c, req, ct) => ForwardOpsAsync(c, "ops.conversations.action", req, ct));

    private PluginHttpBinding<ConfigurationCaller> BindDiagnosticsForwarding()
        => DiagnosticsHttpContract.Bind<ConfigurationCaller>(
            (c, ct) => ForwardDiagnosticsAsync(c, "diagnostics.voice.health", null, ct),
            (c, req, ct) => ForwardDiagnosticsAsync(c, "diagnostics.voice.test", req, ct),
            (c, ct) => ForwardDiagnosticsAsync(c, "diagnostics.music.qr", null, ct),
            (c, req, ct) => ForwardDiagnosticsAsync(c, "diagnostics.music.qr_check", req, ct),
            (c, req, ct) => ForwardDiagnosticsAsync(c, "diagnostics.music.test", req, ct));

    private async ValueTask<JsonObject> ForwardOpsAsync(
        ConfigurationCaller caller, string operation, object? request, CancellationToken ct)
    {
        var host = RequireHostBackend(ct);
        var binding = host.CreateOpsBinding();
        var body = new PreParsedBody(request);
        return (JsonObject)await binding.Invoke(operation, caller, body, ct).ConfigureAwait(false);
    }

    private async ValueTask<JsonObject> ForwardDiagnosticsAsync(
        ConfigurationCaller caller, string operation, object? request, CancellationToken ct)
    {
        var host = RequireHostBackend(ct);
        var binding = host.CreateDiagnosticsBinding();
        var body = new PreParsedBody(request);
        return (JsonObject)await binding.Invoke(operation, caller, body, ct).ConfigureAwait(false);
    }

    private sealed class PreParsedBody(object? value) : PluginHttpBody
    {
        public override T Read<T>() => value is T typed ? typed
            : throw new InvalidOperationException("unexpected_forwarded_request");
    }
}
