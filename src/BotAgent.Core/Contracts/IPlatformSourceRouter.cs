using BotAgent.Services.OneBot;
namespace BotAgent.Services.Qq;

/// <summary>Router-backed source used by Engine to resolve conversation identity and native targets.</summary>
public interface IPlatformSourceRouter : IChatChannelSource
{
    string? ConversationKey(InboundChatMessage message, Func<string, bool> exists);
    (bool IsGroup, long Id) CompatibilityTarget(string sourceKey);
    PlatformSourceLease? CaptureForConversation(string sourceKey);
}
