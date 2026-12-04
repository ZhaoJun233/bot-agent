using System.Text.Json.Serialization;

namespace BotAgent.Domain.Messaging;

/// <summary>Immutable structured message segment shared across inbound parsing, storage and outbound degradation.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(TextSegment), "text")]
[JsonDerivedType(typeof(MentionSegment), "mention")]
[JsonDerivedType(typeof(ReplyRefSegment), "reply_ref")]
[JsonDerivedType(typeof(ImageSegment), "image")]
[JsonDerivedType(typeof(VoiceSegment), "voice")]
[JsonDerivedType(typeof(FileSegment), "file")]
[JsonDerivedType(typeof(MusicCardSegment), "music_card")]
[JsonDerivedType(typeof(MarkdownSegment), "markdown")]
public abstract record MessageSegment;

/// <summary>Plain text or bracket-aside segment; raw text never embeds 〔旁白：...〕 wrapper tags.</summary>
public sealed record TextSegment(
    string Text,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsAside = false)
    : MessageSegment;

/// <summary>Mention segment targeting one participant or all members.</summary>
public sealed record MentionSegment(
    string TargetUserId,
    string? DisplayName = null,
    bool IsSelf = false,
    bool IsAll = false)
    : MessageSegment;

/// <summary>Structured reply-reference segment carried cleanly instead of injecting [回复 ...] into raw text.</summary>
public sealed record ReplyRefSegment(
    string? NativeMessageId,
    string? QuotedSenderName = null,
    string? QuotedPreviewText = null,
    string? QuotedSenderId = null,
    bool IsSelf = false,
    bool IsResolved = true)
    : MessageSegment;

/// <summary>Image segment with optional remote/media URI, caption summary, and transient outbound bytes.</summary>
public sealed record ImageSegment(
    string? Url = null,
    string? Summary = null,
    [property: JsonIgnore] byte[]? InlineBytes = null)
    : MessageSegment;

/// <summary>Voice segment with optional URL, opaque platform handle, duration, and transcript.</summary>
public sealed record VoiceSegment(
    string? Url = null,
    string? PlatformAudioRef = null,
    int? DurationSeconds = null,
    string? Transcript = null)
    : MessageSegment;

/// <summary>File attachment segment with safe display name, optional download URI and opaque handle.</summary>
public sealed record FileSegment(
    string FileName,
    string? DownloadUrl = null,
    string? PlatformFileRef = null,
    long? SizeBytes = null)
    : MessageSegment;

/// <summary>Music card segment preserving platform metadata for native cards or readable text fallback.</summary>
public sealed record MusicCardSegment(
    string Platform,
    string SongId,
    string? Title = null,
    string? Artist = null,
    string? Url = null,
    string? AudioUrl = null,
    string? CoverUrl = null)
    : MessageSegment;

/// <summary>Structured Markdown segment rendered natively or downgraded to plain text by platform capabilities.</summary>
public sealed record MarkdownSegment(
    string Markdown,
    string? PlainFallback = null)
    : MessageSegment;
