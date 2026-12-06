using System.Text.Json.Serialization;

namespace BotAgent.Panel;

public sealed record ZbaExecutionNodeSummary(
    string NodeId,
    string TargetId,
    bool Connected,
    long TargetEpoch,
    bool ApiEnabled,
    string Os,
    string Arch,
    string Shell,
    string AgentHome,
    int ActiveGrants,
    DateTimeOffset? ConnectedAt,
    DateTimeOffset? LastActivity);

public sealed record ZbaExecutionNodeListResponse(
    bool Enabled,
    string ServerPinSha256,
    IReadOnlyList<ZbaExecutionNodeSummary> Items);

public sealed record ZbaExecutionNodePairingRequest(
    [property: JsonRequired] string NodeId,
    int TtlSeconds = 120,
    string? IdempotencyKey = null);

public sealed record ZbaExecutionNodePairingResponse(
    string PairingId,
    string NodeId,
    string PairingToken,
    string ServerPinSha256,
    DateTimeOffset ExpiresAt)
{
    public override string ToString() => "ZbaExecutionNodePairingResponse";
}

public sealed record ZbaExecutionNodePatchRequest(
    bool? ApiEnabled = null,
    string? IdempotencyKey = null);

public sealed record ZbaExecutionNodeKillResponse(
    bool Ok,
    int KilledCount,
    int RevokedGrants,
    string? NodeId = null);
