namespace BotAgent.Services.Qq;

/// <summary>Optional history capability of a chat source.</summary>
public interface IPlatformHistorySource : IChatChannelSource
{
    Task<List<BotAgent.Services.OneBot.InboundChatMessage>> GetGroupMsgHistoryAsync(
        long groupId, int count = 20, CancellationToken ct = default);
}
