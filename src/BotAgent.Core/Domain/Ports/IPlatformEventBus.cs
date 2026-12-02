using BotAgent.Domain.Messaging;

namespace BotAgent.Domain.Ports;

/// <summary>
/// Unified multi-platform event bus and outbound messenger resolution port for host &amp; engine trunks.
/// </summary>
public interface IPlatformEventBus
{
    event Action<PlatformEvent>? EventReceived;

    IPlatformRegistry Registry { get; }

    IPlatformMessenger? ResolveMessenger(ConversationId conversation);
}

/// <summary>Internal transport bridge allowing legacy sources to emit typed <see cref="PlatformEvent" /> instances.</summary>
public interface IPlatformEventSource
{
    event Action<PlatformEvent>? PlatformEventReceived;
}
