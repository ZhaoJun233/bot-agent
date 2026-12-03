using BotAgent.Domain.Conversation;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Plugins;

namespace BotAgent.Services.Plugins;

/// <summary>Aggregated deterministic plugin event dispatch outcome.</summary>
public sealed record PluginEventDispatchResult(
    bool Handled,
    bool SuppressDefaultReply,
    IReadOnlyList<string> Replies);

/// <summary>
/// Dispatches strongly typed <see cref="PlatformEvent"/> notifications to SPI 2.0
/// <see cref="IEventHandlerContribution"/> plugins under Fail-Closed privacy redaction.
/// </summary>
public sealed class PluginEventDispatcher(
    PluginManager plugins,
    Func<string, bool>? allowsMessageText = null,
    Action<string>? log = null,
    Func<string, bool>? allowsMetadata = null)
{
    private readonly PluginManager _plugins = plugins ?? throw new ArgumentNullException(nameof(plugins));
    private readonly Func<string, bool> _allowsMessageText = allowsMessageText ?? (_ => false);
    private readonly Func<string, bool> _allowsMetadata = allowsMetadata ?? (_ => false);

    public PluginEventDispatchResult Dispatch(PlatformEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        if (MapKind(evt.Kind) is not { } kind)
            return new PluginEventDispatchResult(false, false, Array.Empty<string>());
        var subscribers = CollectSubscribers(kind);
        if (subscribers.Count == 0)
            return new PluginEventDispatchResult(false, false, Array.Empty<string>());

        var (baseView, rawText) = ProjectBase(evt, kind);
        var handled = false;
        var suppress = false;
        var replies = new List<string>();

        foreach (var (pluginId, contribution, _) in subscribers)
        {
            var view = _allowsMessageText(pluginId)
                ? baseView with { MessageText = rawText }
                : baseView;
            try
            {
                var outcome = contribution.Handle(view);
                if (!outcome.Handled) continue;
                handled = true;
                if (outcome.SuppressDefaultReply) suppress = true;
                if (!string.IsNullOrWhiteSpace(outcome.ReplyText))
                    replies.Add(outcome.ReplyText.Trim());
            }
            catch (Exception error)
            {
                log?.Invoke($"[SPI2] event handler failed plugin={pluginId} kind={kind}: {error.Message}");
            }
        }

        return new PluginEventDispatchResult(handled, suppress, replies);
    }

    private List<(string PluginId, IEventHandlerContribution Contribution, int Priority)> CollectSubscribers(PluginEventKind kind)
    {
        var list = new List<(string, IEventHandlerContribution, int)>();
        foreach (var (pluginId, contribution) in _plugins.GetNamedContributions<IEventHandlerContribution>())
        {
            if (!_allowsMetadata(pluginId)) continue;
            try
            {
                var subscription = contribution.DescribeSubscription();
                if (subscription?.Kinds is not { Length: > 0 }) continue;
                if (Array.IndexOf(subscription.Kinds, kind) < 0) continue;
                list.Add((pluginId, contribution, subscription.Priority));
            }
            catch (Exception error)
            {
                log?.Invoke($"[SPI2] event subscription failed plugin={pluginId}: {error.Message}");
            }
        }

        return list
            .OrderBy(x => x.Item3)
            .ThenBy(x => x.Item1, StringComparer.Ordinal)
            .ToList();
    }

    private static (PluginEventView View, string? RawMessageText) ProjectBase(PlatformEvent evt, PluginEventKind kind)
    {
        var platform = evt.Origin.PlatformId;
        var account = evt.Origin.AccountScope;
        return evt switch
        {
            MessageReceivedEvent msg => (
                new PluginEventView(
                    kind, platform, account,
                    ConversationIdCodec.Encode(msg.Message.Ref.Conversation),
                    msg.Message.Sender.NativeUserId, null, msg.Message.Ref.NativeMessageId,
                    null, msg.Message.Ref.Conversation.Kind != ConversationKind.PrivateChat,
                    msg.Message.IsMentioned, msg.Timestamp),
                msg.Message.Text),
            PokeNoticeEvent poke => (
                new PluginEventView(
                    kind, platform, account,
                    ConversationIdCodec.Encode(poke.Conversation),
                    poke.Actor.NativeUserId, poke.Target.NativeUserId, null,
                    null, poke.Conversation.Kind != ConversationKind.PrivateChat,
                    poke.TargetsSelf, poke.Timestamp),
                null),
            MessageRecalledNoticeEvent rec => (
                new PluginEventView(
                    kind, platform, account,
                    ConversationIdCodec.Encode(rec.Conversation),
                    rec.Operator?.NativeUserId ?? rec.MessageAuthor?.NativeUserId,
                    rec.MessageAuthor?.NativeUserId, rec.NativeMessageId,
                    null, rec.Conversation.Kind != ConversationKind.PrivateChat,
                    false, rec.Timestamp),
                null),
            FileUploadedNoticeEvent file => (
                new PluginEventView(
                    kind, platform, account,
                    ConversationIdCodec.Encode(file.Conversation),
                    file.Uploader.NativeUserId, null, file.NativeMessageId,
                    null, file.Conversation.Kind != ConversationKind.PrivateChat,
                    false, file.Timestamp),
                null),
            MemberChangedNoticeEvent mem => (
                new PluginEventView(
                    kind, platform, account,
                    ConversationIdCodec.Encode(mem.Conversation),
                    mem.Member.NativeUserId, mem.Action, null,
                    null, mem.Conversation.Kind != ConversationKind.PrivateChat,
                    false, mem.Timestamp),
                null),
            InteractionEvent inter => (
                new PluginEventView(
                    kind, platform, account,
                    ConversationIdCodec.Encode(inter.Conversation),
                    inter.Actor.NativeUserId, inter.ActionName, inter.InteractionId,
                    null, inter.Conversation.Kind != ConversationKind.PrivateChat,
                    false, inter.Timestamp),
                null),
            ConnectionStateEvent conn => (
                new PluginEventView(
                    kind, platform, account, string.Empty,
                    null, conn.IsConnected ? "connected" : "disconnected", conn.ErrorCode,
                    null, false, false, conn.Timestamp),
                null),
            _ => (
                new PluginEventView(kind, platform, account, string.Empty, null, null, null, null, false, false, evt.Timestamp),
                null),
        };
    }

    private static PluginEventKind? MapKind(PlatformEventKind kind) => kind switch
    {
        PlatformEventKind.MessageReceived => PluginEventKind.MessageReceived,
        PlatformEventKind.PokeNotice => PluginEventKind.PokeNotice,
        PlatformEventKind.MessageRecalledNotice => PluginEventKind.MessageRecalledNotice,
        PlatformEventKind.FileUploadedNotice => PluginEventKind.FileUploadedNotice,
        PlatformEventKind.MemberChangedNotice => PluginEventKind.MemberChangedNotice,
        PlatformEventKind.Interaction => PluginEventKind.Interaction,
        PlatformEventKind.ConnectionState => PluginEventKind.ConnectionState,
        _ => null,
    };
}
