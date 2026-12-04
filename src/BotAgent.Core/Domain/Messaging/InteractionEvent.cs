using BotAgent.Domain.Platforms;

namespace BotAgent.Domain.Messaging;

/// <summary>Interactive button/card callback event emitted by platforms supporting interactive UI.</summary>
public sealed record InteractionEvent(
    PlatformContext Origin,
    DateTimeOffset Timestamp,
    ConversationId Conversation,
    ParticipantId Actor,
    string InteractionId,
    string ActionName,
    IReadOnlyDictionary<string, string>? Payload = null) : PlatformEvent(Origin, Timestamp)
{
    public override PlatformEventKind Kind => PlatformEventKind.Interaction;
}
