using BotAgent.Domain.Platforms;

namespace BotAgent.Domain.Messaging;

/// <summary>Discriminates strongly typed platform events emitted onto <see cref="Ports.IPlatformEventBus" />.</summary>
public enum PlatformEventKind
{
    MessageReceived = 0,
    PokeNotice = 1,
    MessageRecalledNotice = 2,
    FileUploadedNotice = 3,
    MemberChangedNotice = 4,
    Interaction = 5,
    ConnectionState = 6,
}

/// <summary>Immutable base record for all strongly typed platform events across adapters.</summary>
public abstract record PlatformEvent(
    PlatformContext Origin,
    DateTimeOffset Timestamp)
{
    public abstract PlatformEventKind Kind { get; }

    public CancellationToken SourceLifetime { get; init; }
}
