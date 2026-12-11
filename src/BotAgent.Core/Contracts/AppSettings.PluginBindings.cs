using System.Text.Json.Serialization;
using BotAgent.Domain.Configuration;
using BotAgent.Services.Net;

namespace BotAgent.Services;

public sealed partial class AppSettings
{
    // ---------- 联网研究（preset.feature.websearch） ----------

    [LegacyPluginConfigurationField("preset.feature.websearch", "enableLinkPreview", 39)]
    public bool EnableLinkPreview { get; set; } = ResearchSettings.Defaults.EnableLinkPreview;

    [LegacyPluginConfigurationField("preset.feature.websearch", "linkPreviewTimeoutSeconds", 66)]
    public int LinkPreviewTimeoutSeconds { get; set; } = ResearchSettings.Defaults.LinkPreviewTimeoutSeconds;

    [LegacyPluginConfigurationField("preset.feature.websearch", "linkPreviewMax", 65)]
    public int LinkPreviewMax { get; set; } = ResearchSettings.Defaults.LinkPreviewMax;

    [LegacyPluginConfigurationField("preset.feature.websearch", "enableWebSearch", 49)]
    public bool EnableWebSearch { get; set; } = ResearchSettings.Defaults.EnableWebSearch;

    [LegacyPluginConfigurationField("preset.feature.websearch", "webSearchUseModelSearch", 140)]
    public bool WebSearchUseModelSearch { get; set; } = ResearchSettings.Defaults.WebSearchUseModelSearch;

    [LegacyPluginConfigurationField("preset.feature.websearch", "webSearchSources", 138)]
    public string WebSearchSources { get; set; } = ResearchSettings.Defaults.WebSearchSources;

    [LegacyPluginConfigurationField("preset.feature.websearch", "webSearchMaxResults", 137)]
    public int WebSearchMaxResults { get; set; } = ResearchSettings.Defaults.WebSearchMaxResults;

    [LegacyPluginConfigurationField("preset.feature.websearch", "webSearchCooldownSeconds", 136)]
    public int WebSearchCooldownSeconds { get; set; } = ResearchSettings.Defaults.WebSearchCooldownSeconds;

    [LegacyPluginConfigurationField("preset.feature.websearch", "webSearchTimeoutSeconds", 139)]
    public int WebSearchTimeoutSeconds { get; set; } = ResearchSettings.Defaults.WebSearchTimeoutSeconds;

    [LegacyPluginConfigurationField("preset.feature.websearch", "webSearchReadMaxChars")]
    public int WebSearchReadMaxChars { get; set; } = ResearchSettings.Defaults.WebSearchReadMaxChars;

    // ---------- 成员画像（preset.feature.profiles） ----------

    [LegacyPluginConfigurationField("preset.feature.profiles", "profileLookupCount", 108)]
    public int ProfileLookupCount { get; set; } = 8;

    [LegacyPluginConfigurationField("preset.feature.profiles", "profileSummaryLines", 110)]
    public int ProfileSummaryLines { get; set; } = 8;

    [LegacyPluginConfigurationField("preset.feature.profiles", "maxProfileChars", 72)]
    public int MaxProfileChars { get; set; } = 1200;

    [LegacyPluginConfigurationField("preset.feature.profiles", "enableProfileSummary", 44)]
    public bool EnableProfileSummary { get; set; } = true;

    [LegacyPluginConfigurationField("preset.feature.profiles", "profileSummaryThreshold", 112)]
    public int ProfileSummaryThreshold { get; set; } = 20;

    [LegacyPluginConfigurationField("preset.feature.profiles", "profileSummaryMaxChars", 111)]
    public int ProfileSummaryMaxChars { get; set; } = 160;

    [LegacyPluginConfigurationField("preset.feature.profiles", "profileSummaryIntervalSeconds", 109)]
    public int ProfileSummaryIntervalSeconds { get; set; } = 120;

    // ---------- 表情包（preset.feature.stickers） ----------

    [LegacyPluginConfigurationField("preset.feature.stickers", "enableStickers", 47)]
    public bool EnableStickers { get; set; } = true;

    [LegacyPluginConfigurationField("preset.feature.stickers", "stickerLibraryMax", 121)]
    public int StickerLibraryMax { get; set; } = 120;

    [LegacyPluginConfigurationField("preset.feature.stickers", "stickerCandidates", 118)]
    public int StickerCandidates { get; set; } = 6;

    [LegacyPluginConfigurationField("preset.feature.stickers", "stickerCurateIntervalSeconds", 120)]
    public int StickerCurateIntervalSeconds { get; set; } = 3600;

    [LegacyPluginConfigurationField("preset.feature.stickers", "stickerCooldownSeconds", 119)]
    public int StickerCooldownSeconds { get; set; } = 120;

    // ---------- 戳一戳与心情（preset.feature.poke / vibes） ----------

    [LegacyPluginConfigurationField("preset.feature.poke", "enablePoke", 42)]
    public bool EnablePoke { get; set; } = true;

    [LegacyPluginConfigurationField("preset.feature.poke", "pokeCooldownSeconds", 103)]
    public int PokeCooldownSeconds { get; set; } = 45;

    [LegacyPluginConfigurationField("preset.feature.vibes", "moodTtlSeconds", 77)]
    public int MoodTtlSeconds { get; set; } = 7200;

    // ---------- 语音消息 TTS（preset.feature.voice） ----------

    [LegacyPluginConfigurationField("preset.feature.voice", "enableVoice", 48)]
    public bool EnableVoice { get; set; }

    [LegacyPluginConfigurationField("preset.feature.voice", "voiceEagerness", 129)]
    public int VoiceEagerness { get; set; } = 50;

    [LegacyPluginConfigurationField("preset.feature.voice", "voiceName", 132)]
    public string VoiceName { get; set; } = "zh_CN-huayan-medium";

    [LegacyPluginConfigurationField("preset.feature.voice", "voiceSpeed", 134)]
    public int VoiceSpeed { get; set; } = 100;

    [LegacyPluginConfigurationField("preset.feature.voice", "voicePitch", 133)]
    public int VoicePitch { get; set; }

    [LegacyPluginConfigurationField("preset.feature.voice", "voiceVol", 135)]
    public int VoiceVol { get; set; }

    [LegacyPluginConfigurationField("preset.feature.voice", "voiceEmotion", 130)]
    public string VoiceEmotion { get; set; } = "";

    [LegacyPluginConfigurationField("preset.feature.voice", "voiceMaxChars", 131)]
    public int VoiceMaxChars { get; set; } = 80;

    [LegacyPluginConfigurationField("preset.feature.voice", "ttsServiceUrl", 128)]
    public string TtsServiceUrl { get; set; } = "http://tts:5000";

    [LegacyPluginConfigurationField("preset.feature.voice", "ttsProvider", 127)]
    public string TtsProvider { get; set; } = "minimax";

    [LegacyPluginConfigurationField("preset.feature.voice", "ttsApiBase", 125)]
    public string TtsApiBase { get; set; } = string.Empty;

    [LegacyPluginConfigurationField("preset.feature.voice", "ttsModel", 126)]
    public string TtsModel { get; set; } = string.Empty;

    // ---------- 听音乐（preset.feature.music） ----------

    public const string DefaultMusicSources =
        "meting|https://api.qijieya.cn/meting/?type=url&id={id}&br={br};" +
        "gdstudio|https://music-api.gdstudio.xyz/api.php?types=url&source=netease&id={id}&br={br}&s={crc32}";

    [LegacyPluginConfigurationField("preset.feature.music", "enableMusic", 40)]
    public bool EnableMusic { get; set; } = true;

    [LegacyPluginConfigurationField("preset.feature.music", "musicSources", 86)]
    public string MusicSources { get; set; } = DefaultMusicSources;

    [LegacyPluginConfigurationField("preset.feature.music", "musicBitrate", 78)]
    public int MusicBitrate { get; set; } = 128;

    [LegacyPluginConfigurationField("preset.feature.music", "neteaseBaseUrl", 88)]
    public string NeteaseBaseUrl { get; set; } = "https://music.163.com";

    [LegacyPluginConfigurationField("preset.feature.music", "musicMaxDownloadMb", 83)]
    public int MusicMaxDownloadMb { get; set; } = 12;

    [LegacyPluginConfigurationField("preset.feature.music", "musicMaxAnalysisSeconds", 82)]
    public int MusicMaxAnalysisSeconds { get; set; } = 180;

    [LegacyPluginConfigurationField("preset.feature.music", "musicLibraryMax", 80)]
    public int MusicLibraryMax { get; set; } = 300;

    [LegacyPluginConfigurationField("preset.feature.music", "musicNoteTtlDays", 84)]
    public int MusicNoteTtlDays { get; set; } = 30;

    [LegacyPluginConfigurationField("preset.feature.music", "musicListenCooldownSeconds", 81)]
    public int MusicListenCooldownSeconds { get; set; } = 120;

    [LegacyPluginConfigurationField("preset.feature.music", "musicUnderstandModel", 87)]
    public string MusicUnderstandModel { get; set; } = string.Empty;

    [LegacyPluginConfigurationField("preset.feature.music", "musicSendAudioToModel", 85)]
    public bool MusicSendAudioToModel { get; set; } = true;

    [LegacyPluginConfigurationField("preset.feature.music", "musicAudioToModelMaxKb")]
    public int MusicAudioToModelMaxKb { get; set; } = 1024;

    [LegacyPluginConfigurationField("preset.feature.music", "musicKeepAudio", 79)]
    public bool MusicKeepAudio { get; set; }

    /// <summary>网易云 Cookie（环境变量专属 BOTAGENT_NETEASE_COOKIE，不落配置 JSON）。</summary>
    [JsonIgnore]
    public string NeteaseCookie { get; set; } = string.Empty;

    // ---------- 服务器健康日报（system.health-reporting） ----------

    [LegacyPluginConfigurationField("system.health-reporting", "healthReportEnabled", 60)]
    public bool HealthReportEnabled { get; set; }

    [LegacyPluginConfigurationField("system.health-reporting", "healthReportTime", 62)]
    public string HealthReportTime { get; set; } = "18:00";

    [LegacyPluginConfigurationField("system.health-reporting", "healthReportTargets", 61)]
    public string HealthReportTargets { get; set; } = string.Empty;

    /// <summary>解析 <see cref="HealthReportTime" />（容忍 <c>18:00</c>/<c>18：00</c>/<c>1800</c>）。解析不出来按 18:00。</summary>
    public static (int Hour, int Minute) ParseHealthReportClock(string? text)
    {
        var raw = (text ?? string.Empty).Trim().Replace('：', ':');
        if (raw.Length is 4 && int.TryParse(raw, out var packed))
            raw = $"{packed / 100:00}:{packed % 100:00}";
        var parts = raw.Split(':', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 &&
            int.TryParse(parts[0], out var hour) && int.TryParse(parts[1], out var minute) &&
            hour is >= 0 and <= 23 && minute is >= 0 and <= 59)
            return (hour, minute);
        return (18, 0);
    }
}
