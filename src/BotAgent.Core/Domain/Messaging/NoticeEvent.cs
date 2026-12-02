using BotAgent.Domain.Platforms;

namespace BotAgent.Domain.Messaging;

/// <summary>Base record for non-message platform notice events scoped to a conversation.</summary>
public abstract record NoticeEvent(
    PlatformContext Origin,
    DateTimeOffset Timestamp,
    ConversationId Conversation) : PlatformEvent(Origin, Timestamp);

/// <summary>Poke/nudge notice from an adapter (e.g., OneBot group/friend poke).</summary>
public sealed record PokeNoticeEvent(
    PlatformContext Origin,
    DateTimeOffset Timestamp,
    ConversationId Conversation,
    ParticipantId Actor,
    ParticipantId Target,
    bool TargetsSelf) : NoticeEvent(Origin, Timestamp, Conversation)
{
    public override PlatformEventKind Kind => PlatformEventKind.PokeNotice;
}

/// <summary>Message recall notice from an adapter without fabricating synthetic chat messages.</summary>
public sealed record MessageRecalledNoticeEvent(
    PlatformContext Origin,
    DateTimeOffset Timestamp,
    ConversationId Conversation,
    string NativeMessageId,
    ParticipantId? Operator = null,
    ParticipantId? MessageAuthor = null) : NoticeEvent(Origin, Timestamp, Conversation)
{
    public override PlatformEventKind Kind => PlatformEventKind.MessageRecalledNotice;
}

/// <summary>Inbound file upload notice (group uploads suppress auto-reply by default).</summary>
public sealed record FileUploadedNoticeEvent(
    PlatformContext Origin,
    DateTimeOffset Timestamp,
    ConversationId Conversation,
    ParticipantId Uploader,
    string UploaderName,
    InboundFileAttachment File,
    string? NativeMessageId = null,
    bool SuppressAutoReply = true) : NoticeEvent(Origin, Timestamp, Conversation)
{
    public override PlatformEventKind Kind => PlatformEventKind.FileUploadedNotice;
}

/// <summary>Group or channel membership / role change notice.</summary>
public sealed record MemberChangedNoticeEvent(
    PlatformContext Origin,
    DateTimeOffset Timestamp,
    ConversationId Conversation,
    ParticipantId Member,
    string Action,
    string? NewRole = null,
    string? NewTitle = null) : NoticeEvent(Origin, Timestamp, Conversation)
{
    public override PlatformEventKind Kind => PlatformEventKind.MemberChangedNotice;
}
