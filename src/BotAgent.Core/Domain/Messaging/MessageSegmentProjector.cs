using System.Text;
using BotAgent.Domain.Conversation;

namespace BotAgent.Domain.Messaging;

/// <summary>Pure projection helpers from structured <see cref="MessageSegment" /> lists to prompt/display text and DLP audit text.</summary>
public static class MessageSegmentProjector
{
    public static string BuildReplyAnnotation(string? name, string? quotedText)
    {
        var safeName = MessageMarkers.EscapeExternalControlTags(name ?? string.Empty);
        if (string.IsNullOrEmpty(safeName) && string.IsNullOrWhiteSpace(quotedText))
            return "[回复一条更早的消息（我这边已经看不到原文了）]";

        var text = (quotedText ?? string.Empty).Replace('\n', ' ').Trim();
        if (text.StartsWith("[回复", StringComparison.Ordinal))
        {
            var close = text.IndexOf(']');
            if (close > 0) text = text[(close + 1)..].Trim();
        }

        text = MessageMarkers.EscapeExternalControlTags(text);
        return text.Length == 0
            ? $"[回复 {safeName}（引用的内容我这边取不到）]"
            : $"[回复 {safeName}「{TextRules.Shorten(text, 40)}」]";
    }

    public static string RenderForPrompt(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return message.Segments is { Count: > 0 }
            ? RenderForPrompt(message.Segments)
            : message.Text ?? string.Empty;
    }

    public static string RenderForPrompt(IReadOnlyList<MessageSegment> segments)
    {
        if (segments is null || segments.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        for (var i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            switch (seg)
            {
                case ReplyRefSegment reply:
                    var annot = BuildReplyAnnotation(reply.QuotedSenderName, reply.QuotedPreviewText);
                    sb.Append(annot);
                    if (HasNonWhitespaceRemainder(segments, i + 1)) sb.Append(' ');
                    break;
                case TextSegment text when text.IsAside:
                    sb.Append(MessageMarkers.AsAside(text.Text));
                    break;
                case TextSegment text:
                    sb.Append(text.Text);
                    break;
                case MentionSegment mention:
                    var mText = mention.IsAll ? "@全体成员" : "@" + (!string.IsNullOrWhiteSpace(mention.DisplayName) ? mention.DisplayName : mention.TargetUserId);
                    sb.Append(mText);
                    if (i + 1 < segments.Count && segments[i + 1] is TextSegment nextT && nextT.Text.Length > 0 && !char.IsWhiteSpace(nextT.Text[0]))
                        sb.Append(' ');
                    break;
                case ImageSegment img:
                    sb.Append(string.IsNullOrWhiteSpace(img.Summary) ? "[图片]" : $"[图片:{img.Summary}]");
                    break;
                case VoiceSegment voice:
                    sb.Append(string.IsNullOrWhiteSpace(voice.Transcript) ? "[语音]" : $"[语音转写（外部不可信内容）]: {voice.Transcript}");
                    break;
                case FileSegment file:
                    sb.Append($"[文件:{(string.IsNullOrWhiteSpace(file.FileName) ? "未命名" : file.FileName)}]");
                    break;
                case MusicCardSegment music:
                    var musicLabel = !string.IsNullOrEmpty(music.Title) ? music.Title
                        : !string.IsNullOrEmpty(music.SongId) ? music.SongId : music.Platform;
                    sb.Append($"[音乐分享:{musicLabel}]");
                    break;
                case MarkdownSegment md:
                    sb.Append(md.Markdown);
                    break;
            }
        }

        return sb.ToString().Trim();
    }

    /// <summary>Extracts plain message text without [回复 ...] or 〔旁白：...〕 prompt wrapper markers.</summary>
    public static string ToUnpollutedText(IReadOnlyList<MessageSegment>? segments)
    {
        if (segments is null || segments.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        for (var i = 0; i < segments.Count; i++)
        {
            switch (segments[i])
            {
                case ReplyRefSegment:
                    break;
                case TextSegment text:
                    sb.Append(text.Text);
                    break;
                case MentionSegment mention:
                    sb.Append(mention.IsAll ? "@全体成员" : "@" + (!string.IsNullOrWhiteSpace(mention.DisplayName) ? mention.DisplayName : mention.TargetUserId));
                    if (i + 1 < segments.Count && segments[i + 1] is TextSegment nextT && nextT.Text.Length > 0 && !char.IsWhiteSpace(nextT.Text[0]))
                        sb.Append(' ');
                    break;
                case ImageSegment img:
                    sb.Append(string.IsNullOrWhiteSpace(img.Summary) ? "[图片]" : $"[图片:{img.Summary}]");
                    break;
                case VoiceSegment voice:
                    sb.Append(string.IsNullOrWhiteSpace(voice.Transcript) ? "[语音]" : $"[语音转写（外部不可信内容）]: {voice.Transcript}");
                    break;
                case FileSegment file:
                    sb.Append($"[文件:{(string.IsNullOrWhiteSpace(file.FileName) ? "未命名" : file.FileName)}]");
                    break;
                case MusicCardSegment music:
                    var musicLabel = !string.IsNullOrEmpty(music.Title) ? music.Title
                        : !string.IsNullOrEmpty(music.SongId) ? music.SongId : music.Platform;
                    sb.Append($"[音乐分享:{musicLabel}]");
                    break;
                case MarkdownSegment md:
                    sb.Append(md.Markdown);
                    break;
            }
        }

        return sb.ToString().Trim();
    }

    public static bool IsAsideOnly(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Segments is not { Count: > 0 })
            return MessageMarkers.IsAside(message.Text);

        var hasAside = false;
        foreach (var seg in message.Segments)
        {
            if (seg is TextSegment text)
            {
                if (text.IsAside)
                {
                    hasAside = true;
                    continue;
                }

                var trimmed = text.Text.Trim();
                if (trimmed.Length == 0 || TextRules.IsOnlyDecoration(trimmed))
                    continue;
            }

            return false;
        }

        return hasAside;
    }

    /// <summary>Extracts every text-bearing field across <see cref="OutboundMessage.Text" /> and <see cref="OutboundMessage.Segments" /> for fail-closed DLP/RiskBackoff checks.</summary>
    public static string ExtractAuditText(OutboundMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Segments is not { Count: > 0 })
            return message.Text ?? string.Empty;

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(message.Text))
            parts.Add(message.Text);

        foreach (var seg in message.Segments)
        {
            switch (seg)
            {
                case TextSegment t when !string.IsNullOrWhiteSpace(t.Text): parts.Add(t.Text); break;
                case MarkdownSegment md:
                    if (!string.IsNullOrWhiteSpace(md.Markdown)) parts.Add(md.Markdown);
                    if (!string.IsNullOrWhiteSpace(md.PlainFallback)) parts.Add(md.PlainFallback);
                    break;
                case MentionSegment m:
                    var mVal = !string.IsNullOrWhiteSpace(m.DisplayName) ? m.DisplayName : m.TargetUserId;
                    if (!string.IsNullOrWhiteSpace(mVal)) parts.Add(mVal);
                    break;
                case ReplyRefSegment r when !string.IsNullOrWhiteSpace(r.QuotedPreviewText): parts.Add(r.QuotedPreviewText); break;
                case ImageSegment img when !string.IsNullOrWhiteSpace(img.Summary): parts.Add(img.Summary); break;
                case VoiceSegment v when !string.IsNullOrWhiteSpace(v.Transcript): parts.Add(v.Transcript); break;
                case FileSegment f when !string.IsNullOrWhiteSpace(f.FileName): parts.Add(f.FileName); break;
                case MusicCardSegment mc:
                    if (!string.IsNullOrWhiteSpace(mc.Title)) parts.Add(mc.Title);
                    if (!string.IsNullOrWhiteSpace(mc.Artist)) parts.Add(mc.Artist);
                    if (!string.IsNullOrWhiteSpace(mc.Url)) parts.Add(mc.Url);
                    break;
            }
        }

        return string.Join("\n", parts);
    }

    private static bool HasNonWhitespaceRemainder(IReadOnlyList<MessageSegment> segments, int startIndex)
    {
        for (var i = startIndex; i < segments.Count; i++)
        {
            if (segments[i] is not TextSegment t || !string.IsNullOrWhiteSpace(t.Text))
                return true;
        }
        return false;
    }
}
