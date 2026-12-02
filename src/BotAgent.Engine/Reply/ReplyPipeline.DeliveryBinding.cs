using System.Globalization;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Reply;
using BotAgent.Platforms;
using BotAgent.Services.Conversations;
using BotAgent.Services.Qq;

namespace BotAgent.Services.Reply;

public sealed partial class ReplyPipeline
{
    private static IDisposable BindReplyDelivery(BotConversation conversation, long? messageId, bool proactive)
    {
        var source = PlatformSourceExecution.Current;
        MessageRef? trigger = null;
        if (source?.Origin.Driver.PlatformId == PlatformId.QqOfficial
            && !proactive && messageId is > 0 && source.Origin.Trigger is { } original
            && ConversationIdCodec.TryParse(conversation.SourceKey, out var target))
        {
            if (original.Conversation == target)
                trigger = new(target, messageId.Value.ToString(CultureInfo.InvariantCulture));
            else if (source.Source is IOfficialTargetMap official
                && official.TryGetTargetAlias(target, out var alias)
                && original.Conversation == target with { AccountScope = AccountScope.Legacy, NativeTargetId = alias.ToString(CultureInfo.InvariantCulture) })
                trigger = new(original.Conversation, messageId.Value.ToString(CultureInfo.InvariantCulture));
        }
        return ReplyDeliveryExecution.Enter(source, trigger);
    }
}
