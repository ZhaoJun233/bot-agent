using BotAgent.Domain.Conversation;
using BotAgent.Services.Music;

namespace BotAgent.Domain.Messaging;

/// <summary>
/// 平台中立会话标识值对象。原生 id 保持原始大小写与字符串，不转 long。
/// </summary>
public sealed record ConversationId(
    string PlatformId,
    string AccountScope,
    ConversationKind Kind,
    string NativeTargetId,
    string? ThreadId = null);

/// <summary>
/// 平台中立参与者身份值对象。
/// </summary>
public sealed record ParticipantId(
    string PlatformId,
    string AccountScope,
    string NativeUserId);

/// <summary>
/// 平台中立单消息引用。
/// </summary>
public sealed record MessageRef(
    ConversationId Conversation,
    string NativeMessageId);

/// <summary>
/// 归一化入站消息。
/// </summary>
public sealed record InboundMessage(
    MessageRef Ref,
    ParticipantId Sender,
    string SenderName,
    string Text,
    DateTimeOffset Timestamp,
    string? ReplyToMessageId = null,
    bool IsMentioned = false,
    IReadOnlyList<string>? ImageUrls = null)
{
    public bool AllowsCommands { get; init; } = true;
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<InboundVoiceAttachment>? VoiceAttachments { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<InboundFileAttachment>? FileAttachments { get; init; }
    public string? ReplyToPreviewText { get; init; }
    public string? ReplyToSenderId { get; init; }
    public string? SenderRole { get; init; }
    public string? SenderTitle { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<MusicShare>? MusicShares { get; init; }
    public IReadOnlyList<MessageSegment>? Segments { get; init; }
}

/// <summary>
/// 归一化出站消息。
/// </summary>
public sealed record OutboundMessage(
    ConversationId Target,
    string Text,
    string? ReplyToMessageId = null,
    byte[]? ImageData = null,
    string? VoiceUrl = null,
    string? ImageDescription = null)
{
    public bool AllowLocalPaths { get; init; }
    public bool SkipDlpCheck { get; init; }
    public bool DirectAddress { get; init; }
    public string? SourceKey { get; init; }
    public string? AuditTag { get; init; }
    public IReadOnlyList<MessageSegment>? Segments { get; init; }
}
