using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using BotAgent.Domain.Plugins;

namespace BotAgent.Panel;

public sealed record ZbaOpsHealthReportRunRequest(string Mode = "send");

public sealed record ZbaOpsDeployUploadRequest([property: JsonRequired] string ArchiveBase64);

public sealed record ZbaOpsDeployUrlRequest(string? Url = null);

public sealed record ZbaOpsLocalInjectRequest(
    long Id,
    [property: JsonRequired] string Text,
    string Sender = "",
    bool IsGroup = true,
    bool? Mentioned = null,
    long? ReplyTo = null);

public sealed record ZbaOpsQqLoginRequest(bool Refresh = false, bool IncludeSvg = false);

public sealed record ZbaOpsConversationActionRequest(
    [property: JsonRequired] string Key,
    [property: JsonRequired] string Action,
    string? Name = null,
    string? Text = null);

/// <summary>
/// Safe ops and diagnostics ZBA routes (<c>owner = "system.ops"</c>):
/// strictly redacted/metadata-only projections with zero private message text or member profiles.
/// </summary>
public static class OpsHttpContract
{
    public const string OwnerId = "system.ops";

    public static PluginHttpDescription Describe() => new(OwnerId, Array.AsReadOnly(new PluginHttpRoute[]
    {
        new("GET", "/zba/v1/ops/backup", false, "ops.backup.status", "Read database backup schedule and staleness status", null, "ZbaOpsJsonPayload"),
        new("POST", "/zba/v1/ops/backup", true, "ops.backup.run", "Trigger an immediate SQLite hot backup", null, "ZbaOpsJsonPayload"),
        new("GET", "/zba/v1/ops/health-report", false, "ops.health_report.status", "Read health report schedule and target summary", null, "ZbaOpsJsonPayload"),
        new("POST", "/zba/v1/ops/health-report", true, "ops.health_report.run", "Preview or send an immediate health report", "ZbaOpsHealthReportRunRequest", "ZbaOpsJsonPayload"),
        new("GET", "/zba/v1/ops/deploy", false, "ops.deploy.status", "Read container deployment gate and image status", null, "ZbaOpsJsonPayload"),
        new("POST", "/zba/v1/ops/deploy/upload", true, "ops.deploy.upload", "Upload a gzipped publish bundle for host deployment", "ZbaOpsDeployUploadRequest", "ZbaOpsJsonPayload"),
        new("POST", "/zba/v1/ops/deploy/url", true, "ops.deploy.url", "Trigger host deployment from an http(s) archive URL", "ZbaOpsDeployUrlRequest", "ZbaOpsJsonPayload"),
        new("POST", "/zba/v1/ops/deploy/rollback", true, "ops.deploy.rollback", "Rollback container to previous tagged image", null, "ZbaOpsJsonPayload"),
        new("POST", "/zba/v1/ops/restart", true, "ops.restart", "Request controlled host process restart", null, "ZbaOpsJsonPayload"),
        new("GET", "/zba/v1/ops/tools", false, "ops.tools.list", "Read tool directory, inventory split, and policy summary", null, "ZbaOpsJsonPayload"),
        new("GET", "/zba/v1/ops/dashboard", false, "ops.dashboard.read", "Read safe runtime dashboard metrics and mood state", null, "ZbaOpsJsonPayload"),
        new("GET", "/zba/v1/ops/participation", false, "ops.participation.read", "Read redacted participation state machine snapshot", null, "ZbaOpsJsonPayload"),
        new("GET", "/zba/v1/ops/local", false, "ops.local.status", "Read local channel availability and metadata-only outbox", null, "ZbaOpsJsonPayload"),
        new("POST", "/zba/v1/ops/local/message", true, "ops.local.inject", "Inject an inbound message through local channel gates", "ZbaOpsLocalInjectRequest", "ZbaOpsJsonPayload"),
        new("POST", "/zba/v1/ops/qqlogin", true, "ops.qqlogin.snapshot", "Fetch NapCat QQ login QR snapshot and optional SVG", "ZbaOpsQqLoginRequest", "ZbaOpsJsonPayload"),
        new("GET", "/zba/v1/ops/agent/status", false, "ops.agent.status", "Read server-agent capability and docker availability", null, "ZbaOpsJsonPayload"),
        new("GET", "/zba/v1/ops/stickers", false, "ops.stickers.status", "Read sticker library count and curation metrics", null, "ZbaOpsJsonPayload"),
        new("POST", "/zba/v1/ops/stickers/curate", true, "ops.stickers.curate", "Enqueue manual sticker library curation", null, "ZbaOpsJsonPayload"),
        new("GET", "/zba/v1/ops/conversations", true, "ops.conversations.list", "List conversation metadata without message bodies", null, "ZbaOpsJsonPayload"),
        new("POST", "/zba/v1/ops/conversations/action", true, "ops.conversations.action", "Execute conversation rename/clear/delete/send action", "ZbaOpsConversationActionRequest", "ZbaOpsJsonPayload")
    }), Schemas().ToJsonString());

    public static PluginHttpBinding<TCaller> Bind<TCaller>(
        Func<TCaller, CancellationToken, ValueTask<JsonObject>> readBackup,
        Func<TCaller, CancellationToken, ValueTask<JsonObject>> runBackup,
        Func<TCaller, CancellationToken, ValueTask<JsonObject>> readHealthReport,
        Func<TCaller, ZbaOpsHealthReportRunRequest, CancellationToken, ValueTask<JsonObject>> runHealthReport,
        Func<TCaller, CancellationToken, ValueTask<JsonObject>> readDeploy,
        Func<TCaller, ZbaOpsDeployUploadRequest, CancellationToken, ValueTask<JsonObject>> uploadDeploy,
        Func<TCaller, ZbaOpsDeployUrlRequest, CancellationToken, ValueTask<JsonObject>> urlDeploy,
        Func<TCaller, CancellationToken, ValueTask<JsonObject>> rollbackDeploy,
        Func<TCaller, CancellationToken, ValueTask<JsonObject>> restartHost,
        Func<TCaller, CancellationToken, ValueTask<JsonObject>> readTools,
        Func<TCaller, CancellationToken, ValueTask<JsonObject>> readDashboard,
        Func<TCaller, CancellationToken, ValueTask<JsonObject>> readParticipation,
        Func<TCaller, CancellationToken, ValueTask<JsonObject>> readLocal,
        Func<TCaller, ZbaOpsLocalInjectRequest, CancellationToken, ValueTask<JsonObject>> injectLocal,
        Func<TCaller, ZbaOpsQqLoginRequest, CancellationToken, ValueTask<JsonObject>> readQqLogin,
        Func<TCaller, CancellationToken, ValueTask<JsonObject>> readAgentStatus,
        Func<TCaller, CancellationToken, ValueTask<JsonObject>> readStickers,
        Func<TCaller, CancellationToken, ValueTask<JsonObject>> curateStickers,
        Func<TCaller, CancellationToken, ValueTask<JsonObject>> listConversations,
        Func<TCaller, ZbaOpsConversationActionRequest, CancellationToken, ValueTask<JsonObject>> actionConversation)
        => new(Describe(), async (operation, caller, body, ct) => operation switch
        {
            "ops.backup.status" => await readBackup(caller, ct).ConfigureAwait(false),
            "ops.backup.run" => await runBackup(caller, ct).ConfigureAwait(false),
            "ops.health_report.status" => await readHealthReport(caller, ct).ConfigureAwait(false),
            "ops.health_report.run" => await runHealthReport(caller, body.Read<ZbaOpsHealthReportRunRequest>(), ct).ConfigureAwait(false),
            "ops.deploy.status" => await readDeploy(caller, ct).ConfigureAwait(false),
            "ops.deploy.upload" => await uploadDeploy(caller, body.Read<ZbaOpsDeployUploadRequest>(), ct).ConfigureAwait(false),
            "ops.deploy.url" => await urlDeploy(caller, body.Read<ZbaOpsDeployUrlRequest>(), ct).ConfigureAwait(false),
            "ops.deploy.rollback" => await rollbackDeploy(caller, ct).ConfigureAwait(false),
            "ops.restart" => await restartHost(caller, ct).ConfigureAwait(false),
            "ops.tools.list" => await readTools(caller, ct).ConfigureAwait(false),
            "ops.dashboard.read" => await readDashboard(caller, ct).ConfigureAwait(false),
            "ops.participation.read" => await readParticipation(caller, ct).ConfigureAwait(false),
            "ops.local.status" => await readLocal(caller, ct).ConfigureAwait(false),
            "ops.local.inject" => await injectLocal(caller, body.Read<ZbaOpsLocalInjectRequest>(), ct).ConfigureAwait(false),
            "ops.qqlogin.snapshot" => await readQqLogin(caller, body.Read<ZbaOpsQqLoginRequest>(), ct).ConfigureAwait(false),
            "ops.agent.status" => await readAgentStatus(caller, ct).ConfigureAwait(false),
            "ops.stickers.status" => await readStickers(caller, ct).ConfigureAwait(false),
            "ops.stickers.curate" => await curateStickers(caller, ct).ConfigureAwait(false),
            "ops.conversations.list" => await listConversations(caller, ct).ConfigureAwait(false),
            "ops.conversations.action" => await actionConversation(caller, body.Read<ZbaOpsConversationActionRequest>(), ct).ConfigureAwait(false),
            _ => throw new PluginHttpException(404, "not_found")
        });

    private static JsonObject Schemas() => new()
    {
        ["ZbaOpsJsonPayload"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = true },
        ["ZbaOpsHealthReportRunRequest"] = Object(("mode", String())),
        ["ZbaOpsDeployUploadRequest"] = RequiredObject(new[] { "archiveBase64" }, ("archiveBase64", String())),
        ["ZbaOpsDeployUrlRequest"] = Object(("url", NullableString())),
        ["ZbaOpsLocalInjectRequest"] = RequiredObject(
            new[] { "text" },
            ("id", Integer()), ("text", String()), ("sender", String()),
            ("isGroup", Boolean()), ("mentioned", NullableBoolean()), ("replyTo", NullableInteger())),
        ["ZbaOpsQqLoginRequest"] = Object(("refresh", Boolean()), ("includeSvg", Boolean())),
        ["ZbaOpsConversationActionRequest"] = RequiredObject(
            new[] { "key", "action" },
            ("key", String()), ("action", String()), ("name", NullableString()), ("text", NullableString()))
    };

    private static JsonObject Object(params (string Name, JsonObject Schema)[] properties) => new() { ["type"] = "object", ["properties"] = Properties(properties) };
    private static JsonObject RequiredObject(string[] required, params (string Name, JsonObject Schema)[] properties)
    {
        var schema = Object(properties);
        schema["required"] = new JsonArray(required.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray());
        return schema;
    }
    private static JsonObject Properties(params (string Name, JsonObject Schema)[] properties)
    {
        var obj = new JsonObject();
        foreach (var (name, schema) in properties) obj[name] = schema;
        return obj;
    }
    private static JsonObject String() => new() { ["type"] = "string" };
    private static JsonObject NullableString() => new() { ["type"] = new JsonArray("string", "null") };
    private static JsonObject Integer() => new() { ["type"] = "integer" };
    private static JsonObject NullableInteger() => new() { ["type"] = new JsonArray("integer", "null") };
    private static JsonObject Boolean() => new() { ["type"] = "boolean" };
    private static JsonObject NullableBoolean() => new() { ["type"] = new JsonArray("boolean", "null") };
}
