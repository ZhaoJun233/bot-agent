using System.Text.Json.Serialization;

namespace BotAgent.Panel;

public sealed record ZbaWakeEndpointSummary(
    string EndpointId,
    string TargetSessionId,
    string DisplayName,
    string AuthMode,
    string SecretMasked,
    bool Enabled,
    int RateLimitPerMin,
    int CoalesceWindowMs,
    int MaxBufferEvents,
    DateTimeOffset? LastTriggeredAt,
    long DroppedEventsTotal,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public override string ToString() => "ZbaWakeEndpointSummary";
}

public sealed record ZbaWakeListResponse(IReadOnlyList<ZbaWakeEndpointSummary> Items)
{
    public override string ToString() => "ZbaWakeListResponse";
}

public sealed record ZbaWakeCreateRequest(
    [property: JsonRequired] string TargetSessionId,
    [property: JsonRequired] string DisplayName,
    [property: JsonRequired] string AuthMode,
    int RateLimitPerMin = 10,
    int CoalesceWindowMs = 3000,
    int MaxBufferEvents = 32,
    string? IdempotencyKey = null)
{
    public override string ToString() => "ZbaWakeCreateRequest";
}

public sealed record ZbaWakeCreateResponse(
    ZbaWakeEndpointSummary Endpoint,
    string Secret)
{
    public override string ToString() => "ZbaWakeCreateResponse";
}

public sealed record ZbaWakeUpdateRequest(
    string? DisplayName = null,
    string? AuthMode = null,
    bool? Enabled = null,
    int? RateLimitPerMin = null,
    int? CoalesceWindowMs = null,
    int? MaxBufferEvents = null,
    string? IdempotencyKey = null)
{
    public override string ToString() => "ZbaWakeUpdateRequest";
}

public sealed record ZbaWakeRotateSecretResponse(
    ZbaWakeEndpointSummary Endpoint,
    string Secret)
{
    public override string ToString() => "ZbaWakeRotateSecretResponse";
}

public sealed record ZbaWakeDeleteResponse(
    bool Deleted,
    string EndpointId)
{
    public override string ToString() => "ZbaWakeDeleteResponse";
}

public sealed record ZbaWakeTriggerResponse(
    bool Accepted,
    bool Replayed,
    string Code,
    string? BatchId)
{
    public override string ToString() => "ZbaWakeTriggerResponse";
}
