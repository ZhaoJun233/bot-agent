using BotAgent.Domain.Platforms;
using BotAgent.Services.OneBot;

namespace BotAgent.Domain.Messaging;

/// <summary>Strongly typed inbound message event delivered by a platform adapter.</summary>
public sealed record MessageReceivedEvent(
    PlatformContext Origin,
    DateTimeOffset Timestamp,
    InboundMessage Message,
    bool IsReliableIdentity = true) : PlatformEvent(Origin, Timestamp)
{
    public override PlatformEventKind Kind => PlatformEventKind.MessageReceived;

    /// <summary>Stage 5A compatibility projection carrying pre-allocated legacy numeric aliases (e.g., Feishu OpenID mappings).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public InboundChatMessage? CompatibilityMessage { get; init; }
}
