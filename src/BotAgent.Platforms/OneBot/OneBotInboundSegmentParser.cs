using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using BotAgent.Domain.Messaging;
using BotAgent.Services.Music;

namespace BotAgent.Services.OneBot;

/// <summary>Parses OneBot array segments or raw CQ-code text into ordered immutable <see cref="MessageSegment" /> items.</summary>
internal static class OneBotInboundSegmentParser
{
    public static IReadOnlyList<MessageSegment>? Parse(
        JsonArray? segments,
        string? rawMessage,
        long selfId,
        Dictionary<string, JsonNode?>? forwards = null)
    {
        var list = new List<MessageSegment>();
        if (segments is { Count: > 0 })
        {
            foreach (var seg in segments)
                AppendJsonSegment(seg, selfId, forwards, list);
        }
        else if (!string.IsNullOrEmpty(rawMessage))
        {
            AppendCqSegments(rawMessage, selfId, forwards, list);
        }

        return list.Count > 0 ? list.AsReadOnly() : null;
    }

    private static void AppendJsonSegment(
        JsonNode? seg,
        long selfId,
        Dictionary<string, JsonNode?>? forwards,
        List<MessageSegment> list)
    {
        var type = seg?["type"]?.GetValue<string>();
        var data = seg?["data"];
        switch (type)
        {
            case "reply":
            {
                var id = OneBotInboundParser.ParseId(
                    OneBotInboundParser.NodeAsText(data?["id"]) ?? OneBotInboundParser.NodeAsText(data?["message_id"]));
                var preview = OneBotInboundParser.FirstNonEmpty(
                    OneBotInboundParser.NodeAsText(data?["text"]), OneBotInboundParser.NodeAsText(data?["summary"]));
                var quotedSender = OneBotInboundParser.ParseId(
                    OneBotInboundParser.FirstNonEmpty(
                        OneBotInboundParser.NodeAsText(data?["qq"]),
                        OneBotInboundParser.NodeAsText(data?["user_id"]),
                        OneBotInboundParser.NodeAsText(data?["sender_id"])));
                if (id is not null || !string.IsNullOrEmpty(preview) || quotedSender is not null)
                {
                    list.Add(new ReplyRefSegment(
                        id?.ToString(CultureInfo.InvariantCulture),
                        QuotedSenderName: quotedSender == selfId ? "你" : null,
                        QuotedPreviewText: string.IsNullOrEmpty(preview) ? null : preview,
                        QuotedSenderId: quotedSender?.ToString(CultureInfo.InvariantCulture),
                        IsSelf: quotedSender is long q && selfId > 0 && q == selfId,
                        IsResolved: !string.IsNullOrEmpty(preview)));
                }
                break;
            }
            case "text":
            {
                var text = OneBotInboundParser.NodeAsText(data?["text"]);
                if (!string.IsNullOrEmpty(text))
                    list.Add(new TextSegment(text));
                break;
            }
            case "at":
            {
                var atId = OneBotInboundParser.NodeAsText(data?["qq"]) ?? string.Empty;
                if (string.IsNullOrEmpty(atId)) break;
                var isAll = string.Equals(atId, "all", StringComparison.OrdinalIgnoreCase);
                var isSelf = isAll || (selfId > 0 && string.Equals(atId, selfId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
                var display = isAll ? "全体成员" : OneBotInboundParser.NodeAsText(data?["name"]);
                list.Add(new MentionSegment(atId, DisplayName: display, IsSelf: isSelf, IsAll: isAll));
                break;
            }
            case "image":
            {
                var url = OneBotInboundParser.ValidHttpUrl(
                    OneBotInboundParser.FirstNonEmpty(OneBotInboundParser.NodeAsText(data?["url"]), OneBotInboundParser.NodeAsText(data?["file"])));
                var summary = OneBotInboundParser.FirstNonEmpty(OneBotInboundParser.NodeAsText(data?["summary"]));
                list.Add(new ImageSegment(Url: url, Summary: string.IsNullOrEmpty(summary) ? null : summary));
                break;
            }
            case "record":
            {
                var url = OneBotInboundParser.ValidHttpUrl(OneBotInboundParser.NodeAsText(data?["url"]));
                var fileRef = OneBotInboundParser.SanitizeOpaqueMediaRef(
                    OneBotInboundParser.FirstNonEmpty(OneBotInboundParser.NodeAsText(data?["file"]), OneBotInboundParser.NodeAsText(data?["file_id"])),
                    allowLeadingSlashId: false);
                var secs = OneBotInboundParser.ReadInt(data?["seconds"]);
                list.Add(new VoiceSegment(Url: url, PlatformAudioRef: fileRef, DurationSeconds: secs > 0 ? secs : null));
                break;
            }
            case "file":
            {
                var rawName = OneBotInboundParser.FirstNonEmpty(
                    OneBotInboundParser.NodeAsText(data?["name"]), OneBotInboundParser.NodeAsText(data?["file"]), "未命名");
                var name = OneBotInboundParser.SafeDisplayFileName(rawName);
                var url = OneBotInboundParser.ValidHttpUrl(OneBotInboundParser.NodeAsText(data?["url"]));
                var fileId = OneBotInboundParser.SanitizeOpaqueMediaRef(
                    OneBotInboundParser.FirstNonEmpty(OneBotInboundParser.NodeAsText(data?["file_id"]), OneBotInboundParser.NodeAsText(data?["file"])),
                    allowLeadingSlashId: true);
                var size = OneBotInboundParser.ReadLong(data?["file_size"]);
                list.Add(new FileSegment(name, url, fileId, size > 0 ? size : null));
                break;
            }
            case "music":
            case "json":
            {
                if (seg is not null && MusicShareParser.TryParseSegment(seg) is { } share)
                {
                    if (OneBotInboundParser.IsMusicShare(share))
                    {
                        list.Add(new MusicCardSegment(
                            share.Platform,
                            share.SongId ?? string.Empty,
                            share.Title,
                            share.Artist,
                            share.PageUrl,
                            share.DirectAudioUrl));
                    }
                    else
                    {
                        var card = new StringBuilder("[分享卡片:").Append(share.Title ?? "未命名");
                        if (!string.IsNullOrWhiteSpace(share.Artist))
                            card.Append(' ').Append(share.Artist);
                        card.Append(']');
                        if (!string.IsNullOrWhiteSpace(share.PageUrl))
                            card.Append(' ').Append(share.PageUrl);
                        list.Add(new TextSegment(card.ToString()));
                    }
                }
                else
                {
                    list.Add(new TextSegment(type == "music" ? "[音乐分享]" : "[分享卡片]"));
                }
                break;
            }
            case "face":
                list.Add(new TextSegment($"[表情:{QqFaceCatalog.Describe(OneBotInboundParser.NodeAsText(data?["id"]))}]"));
                break;
            case "mface":
                list.Add(new TextSegment($"[动画表情:{OneBotInboundParser.FirstNonEmpty(OneBotInboundParser.NodeAsText(data?["summary"]), "未命名")}]"));
                break;
            case "forward":
            {
                var fid = OneBotInboundParser.NodeAsText(data?["id"]);
                var rendered = fid is not null && forwards is not null && forwards.TryGetValue(fid, out var node)
                    ? ForwardRecord.Render(node, 20, 1200)
                    : null;
                list.Add(new TextSegment(rendered ?? "[合并转发的聊天记录，内容未能取回]"));
                break;
            }
            default:
            {
                var fallback = RenderOtherTypeText(type, data);
                if (!string.IsNullOrEmpty(fallback))
                    list.Add(new TextSegment(fallback));
                break;
            }
        }
    }

    private static string? RenderOtherTypeText(string? type, JsonNode? data) => type switch
    {
        "sface" or "bface" => $"[超级表情:{OneBotInboundParser.FirstNonEmpty(OneBotInboundParser.NodeAsText(data?["text"]), QqFaceCatalog.Describe(OneBotInboundParser.NodeAsText(data?["id"])))}]",
        "dice" => $"[骰子:{OneBotInboundParser.FirstNonEmpty(OneBotInboundParser.NodeAsText(data?["result"]), "?")}]",
        "rps" => $"[猜拳:{OneBotInboundParser.FirstNonEmpty(OneBotInboundParser.NodeAsText(data?["result"]), "?")}]",
        "poke" => "[戳一戳]",
        "video" => "[视频]",
        _ => null,
    };

    private static void AppendCqSegments(
        string raw,
        long selfId,
        Dictionary<string, JsonNode?>? forwards,
        List<MessageSegment> list)
    {
        var i = 0;
        while (i < raw.Length)
        {
            var marker = raw.IndexOf("[CQ:", i, StringComparison.Ordinal);
            if (marker < 0)
            {
                var tail = raw[i..];
                if (!string.IsNullOrEmpty(tail)) list.Add(new TextSegment(tail));
                break;
            }

            if (marker > i)
                list.Add(new TextSegment(raw[i..marker]));

            var end = raw.IndexOf(']', marker);
            if (end < 0)
            {
                var rest = raw[marker..];
                if (!string.IsNullOrEmpty(rest)) list.Add(new TextSegment(rest));
                break;
            }

            var body = raw.Substring(marker + 4, end - marker - 4);
            var comma = body.IndexOf(',');
            var type = comma < 0 ? body : body[..comma];
            var args = comma < 0 ? string.Empty : body[(comma + 1)..];
            AppendSingleCqSegment(type, args, selfId, forwards, list);
            i = end + 1;
        }
    }

    private static void AppendSingleCqSegment(
        string type,
        string args,
        long selfId,
        Dictionary<string, JsonNode?>? forwards,
        List<MessageSegment> list)
    {
        switch (type)
        {
            case "reply":
            {
                var id = OneBotInboundParser.ParseId(OneBotInboundParser.GetArg(args, "id"));
                var senderId = OneBotInboundParser.ParseId(OneBotInboundParser.GetArg(args, "qq"));
                list.Add(new ReplyRefSegment(
                    id?.ToString(CultureInfo.InvariantCulture),
                    QuotedSenderName: senderId is long q && selfId > 0 && q == selfId ? "你" : null,
                    QuotedSenderId: senderId?.ToString(CultureInfo.InvariantCulture),
                    IsSelf: senderId is long qs && selfId > 0 && qs == selfId,
                    IsResolved: false));
                break;
            }
            case "at":
            {
                var atId = OneBotInboundParser.GetArg(args, "qq");
                if (string.IsNullOrEmpty(atId)) break;
                var isAll = string.Equals(atId, "all", StringComparison.OrdinalIgnoreCase);
                var isSelf = isAll || (selfId > 0 && string.Equals(atId, selfId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
                list.Add(new MentionSegment(atId, IsSelf: isSelf, IsAll: isAll));
                break;
            }
            case "image":
                list.Add(new ImageSegment(Url: OneBotInboundParser.ValidHttpUrl(OneBotInboundParser.GetArg(args, "url"))));
                break;
            case "record":
                list.Add(new VoiceSegment(
                    Url: OneBotInboundParser.ValidHttpUrl(OneBotInboundParser.GetArg(args, "url")),
                    PlatformAudioRef: OneBotInboundParser.SanitizeOpaqueMediaRef(
                        OneBotInboundParser.FirstNonEmpty(OneBotInboundParser.GetArg(args, "file"), OneBotInboundParser.GetArg(args, "file_id")), false)));
                break;
            case "file":
                list.Add(new FileSegment(
                    OneBotInboundParser.SafeDisplayFileName(OneBotInboundParser.FirstNonEmpty(
                        OneBotInboundParser.GetArg(args, "name"), OneBotInboundParser.GetArg(args, "file"), "未命名")),
                    DownloadUrl: OneBotInboundParser.ValidHttpUrl(OneBotInboundParser.GetArg(args, "url")),
                    PlatformFileRef: OneBotInboundParser.SanitizeOpaqueMediaRef(
                        OneBotInboundParser.FirstNonEmpty(OneBotInboundParser.GetArg(args, "file_id"), OneBotInboundParser.GetArg(args, "file")), true)));
                break;
            case "face":
                list.Add(new TextSegment($"[表情:{QqFaceCatalog.Describe(OneBotInboundParser.GetArg(args, "id"))}]"));
                break;
            case "forward":
            {
                var fid = OneBotInboundParser.GetArg(args, "id");
                var rendered = fid.Length > 0 && forwards is not null && forwards.TryGetValue(fid, out var node)
                    ? ForwardRecord.Render(node, 20, 1200)
                    : null;
                list.Add(new TextSegment(rendered ?? "[合并转发的聊天记录，内容未能取回]"));
                break;
            }
            default:
                if (type is "mface" or "music" or "json" or "video" or "poke" or "dice" or "rps")
                    list.Add(new TextSegment(OneBotInboundParser.StripCqCode($"[CQ:{type},{args}]", selfId, out _)));
                break;
        }
    }
}
