using System.Text.Json.Nodes;

namespace BotAgent.Panel;

internal static partial class ZbaOpenApi
{
    private static void AddWakeSchemas(JsonObject schemas)
    {
        schemas["ZbaWakeEndpointSummary"] = Object(
            ("endpointId", String()), ("targetSessionId", String()), ("displayName", String()),
            ("authMode", String()), ("secretMasked", String()), ("enabled", Boolean()),
            ("rateLimitPerMin", Integer()), ("coalesceWindowMs", Integer()), ("maxBufferEvents", Integer()),
            ("lastTriggeredAt", NullableDateTimeString()), ("droppedEventsTotal", Integer()),
            ("createdAt", DateTimeString()), ("updatedAt", DateTimeString()));
        schemas["ZbaWakeListResponse"] = Object(
            ("items", Array(Ref("ZbaWakeEndpointSummary"))));
        schemas["ZbaWakeCreateRequest"] = RequiredObject(["targetSessionId", "displayName", "authMode"],
            ("targetSessionId", String()), ("displayName", String()), ("authMode", String()),
            ("rateLimitPerMin", Integer()), ("coalesceWindowMs", Integer()), ("maxBufferEvents", Integer()),
            ("idempotencyKey", NullableString()));
        schemas["ZbaWakeCreateResponse"] = Object(
            ("endpoint", Ref("ZbaWakeEndpointSummary")), ("secret", String()));
        schemas["ZbaWakeUpdateRequest"] = Object(
            ("displayName", NullableString()), ("authMode", NullableString()), ("enabled", NullableBoolean()),
            ("rateLimitPerMin", NullableInteger()), ("coalesceWindowMs", NullableInteger()),
            ("maxBufferEvents", NullableInteger()), ("idempotencyKey", NullableString()));
        schemas["ZbaWakeRotateSecretResponse"] = Object(
            ("endpoint", Ref("ZbaWakeEndpointSummary")), ("secret", String()));
        schemas["ZbaWakeDeleteResponse"] = Object(
            ("deleted", Boolean()), ("endpointId", String()));
        schemas["ZbaWakeTriggerResponse"] = Object(
            ("accepted", Boolean()), ("replayed", Boolean()), ("code", String()), ("batchId", NullableString()));
    }

    private static JsonObject NullableBoolean() => new() { ["type"] = new JsonArray("boolean", "null") };
    private static JsonObject NullableDateTimeString() => new() { ["type"] = new JsonArray("string", "null"), ["format"] = "date-time" };
}
