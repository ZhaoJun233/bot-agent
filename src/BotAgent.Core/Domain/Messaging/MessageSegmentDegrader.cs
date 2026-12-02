using System.Text;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Rendering;

namespace BotAgent.Domain.Messaging;

/// <summary>Result of applying <see cref="PlatformCapabilities" /> to a structured <see cref="OutboundMessage" />.</summary>
public sealed record OutboundSegmentPlan(
    string Text,
    string? ReplyToMessageId,
    byte[]? ImageData,
    string? ImageDescription,
    string? VoiceUrl,
    MusicCardSegment? MusicCard,
    bool HasMarkdown,
    IReadOnlyList<string> DegradationReasons)
{
    public bool IsDegraded => DegradationReasons.Count > 0;
}

/// <summary>Declaratively plans outbound delivery and degrades unsupported segments instead of failing whole turns.</summary>
public static class MessageSegmentDegrader
{
    public static OutboundSegmentPlan Plan(OutboundMessage message, PlatformCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(capabilities);

        if (message.Segments is not { Count: > 0 })
            return PlanLegacy(message, capabilities);

        var reasons = new List<string>();
        var text = new StringBuilder();
        var replyTo = message.ReplyToMessageId;
        var imageData = message.ImageData;
        var imageDesc = message.ImageDescription;
        var voiceUrl = message.VoiceUrl;
        MusicCardSegment? musicCard = null;
        var hasMarkdown = false;

        foreach (var seg in message.Segments)
        {
            switch (seg)
            {
                case TextSegment t:
                    AppendSegmentText(text, t.Text);
                    break;
                case MarkdownSegment md:
                    if (capabilities.SupportsMarkdown)
                    {
                        hasMarkdown = true;
                        AppendSegmentText(text, md.Markdown);
                    }
                    else
                    {
                        AddReason(reasons, "markdown_degraded_to_plain");
                        var plain = !string.IsNullOrWhiteSpace(md.PlainFallback) ? md.PlainFallback : QqPlainText.Sanitize(md.Markdown);
                        AppendSegmentText(text, plain);
                    }
                    break;
                case MentionSegment m:
                    if (!capabilities.SupportsMention)
                        AddReason(reasons, "mention_degraded_to_text");
                    AppendSegmentText(text, m.IsAll ? "@全体成员" : "@" + (!string.IsNullOrWhiteSpace(m.DisplayName) ? m.DisplayName : m.TargetUserId));
                    break;
                case ReplyRefSegment r:
                    if (!capabilities.SupportsQuote)
                        AddReason(reasons, "quote_dropped");
                    else if (string.IsNullOrWhiteSpace(replyTo) && !string.IsNullOrWhiteSpace(r.NativeMessageId))
                        replyTo = r.NativeMessageId;
                    break;
                case VoiceSegment v:
                    if (capabilities.SupportsVoice && !string.IsNullOrWhiteSpace(v.Url))
                        voiceUrl ??= v.Url;
                    else
                    {
                        AddReason(reasons, "voice_degraded_to_text");
                        AppendSegmentText(text, !string.IsNullOrWhiteSpace(v.Transcript) ? v.Transcript : "[语音]");
                    }
                    break;
                case ImageSegment img:
                    if (capabilities.SupportsImage && img.InlineBytes is { Length: > 0 })
                    {
                        imageData ??= img.InlineBytes;
                        imageDesc ??= img.Summary;
                    }
                    else if (capabilities.SupportsImage && imageData is { Length: > 0 })
                    {
                        imageDesc ??= img.Summary;
                    }
                    else
                    {
                        AddReason(reasons, "image_degraded_to_text");
                        AppendSegmentText(text, !string.IsNullOrWhiteSpace(img.Summary) ? $"[表情/图片: {img.Summary}]" : "[图片]");
                    }
                    break;
                case MusicCardSegment mc:
                    if (capabilities.SupportsMusic)
                        musicCard ??= mc;
                    else
                    {
                        AddReason(reasons, "music_degraded_to_text");
                        AppendSegmentText(text, FormatMusicFallback(mc));
                    }
                    break;
                case FileSegment f:
                    if (!capabilities.SupportsFile)
                        AddReason(reasons, "file_degraded_to_text");
                    AppendSegmentText(text, $"[文件:{(string.IsNullOrWhiteSpace(f.FileName) ? "未命名" : f.FileName)}]");
                    break;
            }
        }

        if (text.Length == 0 && !string.IsNullOrWhiteSpace(message.Text))
            text.Append(message.Text);

        if (!capabilities.SupportsQuote && !string.IsNullOrWhiteSpace(replyTo))
        {
            replyTo = null;
            AddReason(reasons, "quote_dropped");
        }

        return new OutboundSegmentPlan(text.ToString().Trim(), replyTo, imageData, imageDesc, voiceUrl, musicCard, hasMarkdown, reasons.AsReadOnly());
    }

    private static OutboundSegmentPlan PlanLegacy(OutboundMessage message, PlatformCapabilities capabilities)
    {
        var deg = capabilities.EvaluateDegradation(
            wantsImage: message.ImageData is { Length: > 0 },
            wantsVoice: !string.IsNullOrWhiteSpace(message.VoiceUrl),
            wantsQuote: !string.IsNullOrWhiteSpace(message.ReplyToMessageId));
        var text = message.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text) && !deg.SendImage && !string.IsNullOrWhiteSpace(message.ImageDescription))
            text = $"[表情/图片: {message.ImageDescription}]";

        return new OutboundSegmentPlan(
            text,
            deg.SendQuote ? message.ReplyToMessageId : null,
            deg.SendImage ? message.ImageData : null,
            message.ImageDescription,
            deg.SendVoice ? message.VoiceUrl : null,
            null,
            HasMarkdown: false,
            deg.ReasonCodes);
    }

    private static string FormatMusicFallback(MusicCardSegment mc)
    {
        var title = string.IsNullOrWhiteSpace(mc.Title) ? mc.SongId : mc.Title;
        var artist = string.IsNullOrWhiteSpace(mc.Artist) ? string.Empty : " - " + mc.Artist;
        var url = string.IsNullOrWhiteSpace(mc.Url) ? string.Empty : " " + mc.Url;
        return $"🎵 {title}{artist}{url}".Trim();
    }

    private static void AppendSegmentText(StringBuilder sb, string? piece)
    {
        if (string.IsNullOrWhiteSpace(piece))
            return;

        if (sb.Length > 0 && !char.IsWhiteSpace(sb[^1]) && !char.IsWhiteSpace(piece[0]))
            sb.Append(' ');
        sb.Append(piece);
    }

    private static void AddReason(List<string> reasons, string reason)
    {
        if (!reasons.Contains(reason, StringComparer.Ordinal))
            reasons.Add(reason);
    }
}
