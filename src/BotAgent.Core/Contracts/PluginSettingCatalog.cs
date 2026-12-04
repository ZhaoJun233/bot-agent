using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Plugins;
using BotAgent.Services.Net;

namespace BotAgent.Services;

/// <summary>Declarative <see cref="PluginConfigurationDefinition"/> catalog for all built-in feature plugins and platform drivers.</summary>
public static class PluginSettingCatalog
{
    private sealed record Entry(
        string Key,
        string Label,
        string Type,
        object DefaultValue,
        int? LegacyFieldId = null,
        (int Min, int Max)? Range = null,
        bool Trim = false);

    private static readonly IReadOnlyDictionary<string, PluginConfigurationDefinition> Definitions =
        new ReadOnlyDictionary<string, PluginConfigurationDefinition>(BuildCatalog());

    public static IReadOnlyDictionary<string, PluginConfigurationDefinition> All => Definitions;

    public static bool TryGetDefinition(string owner, [NotNullWhen(true)] out PluginConfigurationDefinition? definition)
        => Definitions.TryGetValue(owner, out definition);

    public static PluginConfigurationSnapshot ReadSnapshot(string owner, AppSettings settings, long revision = 0)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!Definitions.TryGetValue(owner, out var definition))
            throw new InvalidOperationException("unknown_plugin_configuration_owner");
        return new(revision, LegacyPluginConfigurationFields.Read(owner, definition.Configuration, settings, includeReadOnly: true));
    }

    private static Dictionary<string, PluginConfigurationDefinition> BuildCatalog()
    {
        var defaults = new AppSettings();
        return new Dictionary<string, PluginConfigurationDefinition>(StringComparer.Ordinal)
        {
            ["preset.feature.websearch"] = ResearchSettings.Definition,
            ["preset.feature.profiles"] = BuildEntries(
                Num("profileLookupCount", "画像检索数量", defaults.ProfileLookupCount, 108, (0, 50)),
                Num("profileSummaryLines", "画像注入历史条数", defaults.ProfileSummaryLines, 110, (0, 50)),
                Num("maxProfileChars", "画像字符预算", defaults.MaxProfileChars, 72, (0, 20000)),
                Bool("enableProfileSummary", "启用人物画像总结", defaults.EnableProfileSummary, 44),
                Num("profileSummaryThreshold", "画像触发消息阈值", defaults.ProfileSummaryThreshold, 112, (5, 500)),
                Num("profileSummaryMaxChars", "画像单人字数上限", defaults.ProfileSummaryMaxChars, 111, (40, 2000)),
                Num("profileSummaryIntervalSeconds", "画像巡检间隔（秒）", defaults.ProfileSummaryIntervalSeconds, 109, (0, 86400))),
            ["preset.feature.stickers"] = BuildEntries(
                Bool("enableStickers", "启用表情包", defaults.EnableStickers, 47),
                Num("stickerLibraryMax", "表情包库上限", defaults.StickerLibraryMax, 121, (0, 2000)),
                Num("stickerCandidates", "表情包候选张数", defaults.StickerCandidates, 118, (0, 20)),
                Num("stickerCurateIntervalSeconds", "表情包巡检间隔（秒）", defaults.StickerCurateIntervalSeconds, 120, (0, 86400)),
                Num("stickerCooldownSeconds", "表情包冷却（秒）", defaults.StickerCooldownSeconds, 119, (0, 86400))),
            ["preset.feature.poke"] = BuildEntries(
                Bool("enablePoke", "启用戳一戳回应", defaults.EnablePoke, 42),
                Num("pokeCooldownSeconds", "戳一戳冷却（秒）", defaults.PokeCooldownSeconds, 103, (0, 86400))),
            ["preset.feature.vibes"] = BuildEntries(
                Num("moodTtlSeconds", "心情保留时长（秒）", defaults.MoodTtlSeconds, 77, (0, 604800))),
            ["preset.feature.voice"] = BuildEntries(
                Bool("enableVoice", "启用语音消息", defaults.EnableVoice, 48),
                Num("voiceEagerness", "语音积极性", defaults.VoiceEagerness, 129, (0, 100)),
                Str("voiceName", "音色名称", defaults.VoiceName, 132, trim: true),
                Num("voiceSpeed", "语速百分比", defaults.VoiceSpeed, 134, (50, 200)),
                Num("voicePitch", "音调调整", defaults.VoicePitch, 133, (-12, 12)),
                Num("voiceVol", "音量倍率", defaults.VoiceVol, 135, (0, 1000)),
                Str("voiceEmotion", "语音情绪", defaults.VoiceEmotion, 130, trim: true),
                Num("voiceMaxChars", "单条语音最大字数", defaults.VoiceMaxChars, 131, (10, 300)),
                Str("ttsServiceUrl", "TTS 服务地址", defaults.TtsServiceUrl, 128, trim: true),
                Str("ttsProvider", "TTS 服务商", defaults.TtsProvider, 127, trim: true),
                Str("ttsApiBase", "TTS 云端接口地址", defaults.TtsApiBase, 125, trim: true),
                Str("ttsModel", "TTS 云端模型名", defaults.TtsModel, 126, trim: true)),
            ["preset.feature.music"] = BuildEntries(
                Bool("enableMusic", "启用听音乐", defaults.EnableMusic, 40),
                Str("musicSources", "音源模板列表", defaults.MusicSources, 86),
                Num("musicBitrate", "音频码率", defaults.MusicBitrate, 78, (32, 320)),
                Str("neteaseBaseUrl", "网易云接口地址", defaults.NeteaseBaseUrl, 88, trim: true),
                Num("musicMaxDownloadMb", "音频下载上限（MB）", defaults.MusicMaxDownloadMb, 83, (1, 64)),
                Num("musicMaxAnalysisSeconds", "最大分析秒数", defaults.MusicMaxAnalysisSeconds, 82, (20, 600)),
                Num("musicLibraryMax", "听歌台账上限", defaults.MusicLibraryMax, 80, (10, 5000)),
                Num("musicNoteTtlDays", "乐评缓存天数", defaults.MusicNoteTtlDays, 84, (1, 365)),
                Num("musicListenCooldownSeconds", "听歌冷却（秒）", defaults.MusicListenCooldownSeconds, 81, (0, 86400)),
                Str("musicUnderstandModel", "音频识别模型", defaults.MusicUnderstandModel, 87, trim: true),
                Bool("musicSendAudioToModel", "向模型发送音频片段", defaults.MusicSendAudioToModel, 85),
                ReadOnlyNum("musicAudioToModelMaxKb", "模型音频最大 KB", defaults.MusicAudioToModelMaxKb),
                Bool("musicKeepAudio", "保留本地音频缓存", defaults.MusicKeepAudio, 79)),
            ["system.health-reporting"] = BuildEntries(
                Bool("healthReportEnabled", "启用每日健康日报", defaults.HealthReportEnabled, 60),
                Str("healthReportTime", "健康日报发送时刻", defaults.HealthReportTime, 62, trim: true),
                Str("healthReportTargets", "健康日报接收者", defaults.HealthReportTargets, 61, trim: true)),
            ["system.platform-qq-private"] = BuildEntries(
                Bool("privateChatEnabled", "启用私域聊天", defaults.PrivateChatEnabled, 104),
                Str("whitelistGroups", "私域群白名单", defaults.WhitelistGroups, 141),
                Str("whitelistPrivates", "私域私聊白名单", defaults.WhitelistPrivates, 142),
                Str("messageWhitelist", "通用消息白名单兼容项", defaults.MessageWhitelist, 74)),
            ["system.platform-qq-official"] = BuildEntries(
                Bool("officialEnabled", "启用 QQ 官方平台", defaults.OfficialEnabled, 91),
                Bool("officialChatEnabled", "允许 QQ 官方聊天", defaults.OfficialChatEnabled, 90),
                Str("officialAppId", "QQ 官方 AppID", defaults.OfficialAppId, 89, trim: true),
                Bool("officialSandbox", "QQ 官方沙箱模式", defaults.OfficialSandbox, 92),
                Str("officialWhitelistGroups", "QQ 官方群白名单", defaults.OfficialWhitelistGroups, 93, trim: true),
                Str("officialWhitelistPrivates", "QQ 官方私聊白名单", defaults.OfficialWhitelistPrivates, 94, trim: true)),
            ["system.platform-feishu"] = BuildEntries(
                Bool("feishuEnabled", "启用飞书平台", defaults.FeishuEnabled, 56),
                Str("feishuAppId", "飞书 AppID", defaults.FeishuAppId, 55, trim: true),
                Str("feishuApiBase", "飞书 API 地址", defaults.FeishuApiBase, 54, trim: true),
                Str("feishuWhitelist", "飞书群聊白名单", defaults.FeishuWhitelist, 57, trim: true),
                Str("feishuWhitelistPrivates", "飞书私聊白名单", defaults.FeishuWhitelistPrivates, 147, trim: true)),
            ["system.platform-local"] = BuildEntries(
                Str("localChannelIds", "本地测试通道名单", defaults.LocalChannelIds, 67)),
        };

        static Entry Bool(string key, string label, bool def, int id) => new(key, label, "boolean", def, id);
        static Entry Str(string key, string label, string def, int id, bool trim = false)
            => new(key, label, "string", def, id, Trim: trim);
        static Entry Num(string key, string label, int def, int id, (int Min, int Max)? range = null)
            => new(key, label, "number", def, id, range);
        static Entry ReadOnlyNum(string key, string label, int def) => new(key, label, "number", def, null);

        static PluginConfigurationDefinition BuildEntries(params Entry[] entries)
        {
            var settings = Array.AsReadOnly(entries
                .Where(e => e.LegacyFieldId is not null)
                .Select(e => new PluginSettingDefinition(e.Key, e.Label, e.Type,
                    e.Type == "string" ? (string)e.DefaultValue : JsonSerializer.Serialize(e.DefaultValue))
                {
                    NumberConstraints = e.Range is { } limits ? new(limits.Min, limits.Max, Integer: true) : null
                })
                .ToArray());
            var bindings = Array.AsReadOnly(entries
                .Select(e => new PluginConfigurationBinding(e.Key, e.LegacyFieldId,
                    ReadOnly: e.LegacyFieldId is null, Trim: e.Trim))
                .ToArray());
            return new(settings, new(1, bindings));
        }
    }
}
