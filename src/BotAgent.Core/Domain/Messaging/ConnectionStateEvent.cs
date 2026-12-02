using BotAgent.Domain.Platforms;

namespace BotAgent.Domain.Messaging;

/// <summary>Adapter transport connection state transition event.</summary>
public sealed record ConnectionStateEvent(
    PlatformContext Origin,
    DateTimeOffset Timestamp,
    bool IsConnected,
    string? ErrorCode = null) : PlatformEvent(Origin, Timestamp)
{
    public override PlatformEventKind Kind => PlatformEventKind.ConnectionState;
}
