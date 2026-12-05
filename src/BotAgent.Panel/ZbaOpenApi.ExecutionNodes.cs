using System.Text.Json.Nodes;

namespace BotAgent.Panel;

internal static partial class ZbaOpenApi
{
    private static void AddExecutionNodeSchemas(JsonObject schemas)
    {
        schemas["ZbaExecutionNodeSummary"] = Object(
            ("nodeId", String()), ("targetId", String()), ("connected", Boolean()),
            ("targetEpoch", Integer()), ("apiEnabled", Boolean()),
            ("os", String()), ("arch", String()), ("shell", String()), ("agentHome", String()),
            ("activeGrants", Integer()), ("connectedAt", NullableDateTimeString()), ("lastActivity", NullableDateTimeString()));
        schemas["ZbaExecutionNodeListResponse"] = Object(
            ("enabled", Boolean()), ("serverPinSha256", String()),
            ("items", Array(Ref("ZbaExecutionNodeSummary"))));
        schemas["ZbaExecutionNodePairingRequest"] = RequiredObject(["nodeId"],
            ("nodeId", String()), ("ttlSeconds", Integer()), ("idempotencyKey", NullableString()));
        schemas["ZbaExecutionNodePairingResponse"] = Object(
            ("pairingId", String()), ("nodeId", String()), ("pairingToken", String()),
            ("serverPinSha256", String()), ("expiresAt", DateTimeString()));
        schemas["ZbaExecutionNodePatchRequest"] = Object(
            ("apiEnabled", NullableBoolean()), ("idempotencyKey", NullableString()));
        schemas["ZbaExecutionNodeKillResponse"] = Object(
            ("ok", Boolean()), ("killedCount", Integer()), ("revokedGrants", Integer()), ("nodeId", NullableString()));
    }
}
