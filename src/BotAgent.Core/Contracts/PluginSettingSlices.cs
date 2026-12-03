using System.Text.Json;
using BotAgent.Domain.Plugins;

namespace BotAgent.Services;

public sealed record ProfilesSettingsSlice(
    int ProfileLookupCount,
    int ProfileSummaryLines,
    int MaxProfileChars,
    bool EnableProfileSummary,
    int ProfileSummaryThreshold,
    int ProfileSummaryMaxChars,
    int ProfileSummaryIntervalSeconds);

public sealed record StickersSettingsSlice(
    bool EnableStickers,
    int StickerLibraryMax,
    int StickerCandidates,
    int StickerCurateIntervalSeconds,
    int StickerCooldownSeconds);

public sealed record PokeSettingsSlice(bool EnablePoke, int PokeCooldownSeconds);

public sealed record VibesSettingsSlice(int MoodTtlSeconds);

public sealed record VoiceSettingsSlice(
    bool EnableVoice,
    int VoiceEagerness,
    string VoiceName,
    int VoiceSpeed,
    int VoicePitch,
    int VoiceVol,
    string VoiceEmotion,
    int VoiceMaxChars,
    string TtsServiceUrl,
    string TtsProvider,
    string TtsApiBase,
    string TtsModel);

public sealed record MusicSettingsSlice(
    bool EnableMusic,
    string MusicSources,
    int MusicBitrate,
    string NeteaseBaseUrl,
    int MusicMaxDownloadMb,
    int MusicMaxAnalysisSeconds,
    int MusicLibraryMax,
    int MusicNoteTtlDays,
    int MusicListenCooldownSeconds,
    string MusicUnderstandModel,
    bool MusicSendAudioToModel,
    int MusicAudioToModelMaxKb,
    bool MusicKeepAudio);

public sealed record HealthReportingSettingsSlice(
    bool HealthReportEnabled,
    string HealthReportTime,
    string HealthReportTargets);

public sealed record PlatformQqPrivateSettingsSlice(
    bool PrivateChatEnabled,
    string WhitelistGroups,
    string WhitelistPrivates,
    string MessageWhitelist);

public sealed record PlatformQqOfficialSettingsSlice(
    bool OfficialEnabled,
    bool OfficialChatEnabled,
    string OfficialAppId,
    bool OfficialSandbox,
    string OfficialWhitelistGroups,
    string OfficialWhitelistPrivates);

public sealed record PlatformFeishuSettingsSlice(
    bool FeishuEnabled,
    string FeishuAppId,
    string FeishuApiBase,
    string FeishuWhitelist,
    string FeishuWhitelistPrivates);

public sealed record PlatformLocalSettingsSlice(string LocalChannelIds);

/// <summary>Strong-typed snapshot binders for declarative feature plugin and platform driver slices.</summary>
public static class PluginSettingSlices
{
    private static IReadOnlyDictionary<string, JsonElement> RequireComplete(
        PluginConfigurationSnapshot snapshot, params string[] keys)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Values is null || snapshot.Values.Count != keys.Length
            || keys.Any(key => !snapshot.Values.ContainsKey(key)))
            throw new InvalidOperationException("plugin_configuration_incomplete");
        return snapshot.Values;
    }

    public static ProfilesSettingsSlice BindProfiles(PluginConfigurationSnapshot snapshot)
    {
        var v = RequireComplete(snapshot, "profileLookupCount", "profileSummaryLines", "maxProfileChars",
            "enableProfileSummary", "profileSummaryThreshold", "profileSummaryMaxChars", "profileSummaryIntervalSeconds");
        return new(v["profileLookupCount"].GetInt32(), v["profileSummaryLines"].GetInt32(), v["maxProfileChars"].GetInt32(),
            v["enableProfileSummary"].GetBoolean(), v["profileSummaryThreshold"].GetInt32(),
            v["profileSummaryMaxChars"].GetInt32(), v["profileSummaryIntervalSeconds"].GetInt32());
    }

    public static StickersSettingsSlice BindStickers(PluginConfigurationSnapshot snapshot)
    {
        var v = RequireComplete(snapshot, "enableStickers", "stickerLibraryMax", "stickerCandidates",
            "stickerCurateIntervalSeconds", "stickerCooldownSeconds");
        return new(v["enableStickers"].GetBoolean(), v["stickerLibraryMax"].GetInt32(), v["stickerCandidates"].GetInt32(),
            v["stickerCurateIntervalSeconds"].GetInt32(), v["stickerCooldownSeconds"].GetInt32());
    }

    public static PokeSettingsSlice BindPoke(PluginConfigurationSnapshot snapshot)
    {
        var v = RequireComplete(snapshot, "enablePoke", "pokeCooldownSeconds");
        return new(v["enablePoke"].GetBoolean(), v["pokeCooldownSeconds"].GetInt32());
    }

    public static VibesSettingsSlice BindVibes(PluginConfigurationSnapshot snapshot)
    {
        var v = RequireComplete(snapshot, "moodTtlSeconds");
        return new(v["moodTtlSeconds"].GetInt32());
    }

    public static VoiceSettingsSlice BindVoice(PluginConfigurationSnapshot snapshot)
    {
        var v = RequireComplete(snapshot, "enableVoice", "voiceEagerness", "voiceName", "voiceSpeed", "voicePitch",
            "voiceVol", "voiceEmotion", "voiceMaxChars", "ttsServiceUrl", "ttsProvider", "ttsApiBase", "ttsModel");
        return new(v["enableVoice"].GetBoolean(), v["voiceEagerness"].GetInt32(), v["voiceName"].GetString()!,
            v["voiceSpeed"].GetInt32(), v["voicePitch"].GetInt32(), v["voiceVol"].GetInt32(),
            v["voiceEmotion"].GetString()!, v["voiceMaxChars"].GetInt32(), v["ttsServiceUrl"].GetString()!,
            v["ttsProvider"].GetString()!, v["ttsApiBase"].GetString()!, v["ttsModel"].GetString()!);
    }

    public static MusicSettingsSlice BindMusic(PluginConfigurationSnapshot snapshot)
    {
        var v = RequireComplete(snapshot, "enableMusic", "musicSources", "musicBitrate", "neteaseBaseUrl",
            "musicMaxDownloadMb", "musicMaxAnalysisSeconds", "musicLibraryMax", "musicNoteTtlDays",
            "musicListenCooldownSeconds", "musicUnderstandModel", "musicSendAudioToModel",
            "musicAudioToModelMaxKb", "musicKeepAudio");
        return new(v["enableMusic"].GetBoolean(), v["musicSources"].GetString()!, v["musicBitrate"].GetInt32(),
            v["neteaseBaseUrl"].GetString()!, v["musicMaxDownloadMb"].GetInt32(), v["musicMaxAnalysisSeconds"].GetInt32(),
            v["musicLibraryMax"].GetInt32(), v["musicNoteTtlDays"].GetInt32(), v["musicListenCooldownSeconds"].GetInt32(),
            v["musicUnderstandModel"].GetString()!, v["musicSendAudioToModel"].GetBoolean(),
            v["musicAudioToModelMaxKb"].GetInt32(), v["musicKeepAudio"].GetBoolean());
    }

    public static HealthReportingSettingsSlice BindHealthReporting(PluginConfigurationSnapshot snapshot)
    {
        var v = RequireComplete(snapshot, "healthReportEnabled", "healthReportTime", "healthReportTargets");
        return new(v["healthReportEnabled"].GetBoolean(), v["healthReportTime"].GetString()!, v["healthReportTargets"].GetString()!);
    }

    public static PlatformQqPrivateSettingsSlice BindPlatformQqPrivate(PluginConfigurationSnapshot snapshot)
    {
        var v = RequireComplete(snapshot, "privateChatEnabled", "whitelistGroups", "whitelistPrivates", "messageWhitelist");
        return new(v["privateChatEnabled"].GetBoolean(), v["whitelistGroups"].GetString()!,
            v["whitelistPrivates"].GetString()!, v["messageWhitelist"].GetString()!);
    }

    public static PlatformQqOfficialSettingsSlice BindPlatformQqOfficial(PluginConfigurationSnapshot snapshot)
    {
        var v = RequireComplete(snapshot, "officialEnabled", "officialChatEnabled", "officialAppId",
            "officialSandbox", "officialWhitelistGroups", "officialWhitelistPrivates");
        return new(v["officialEnabled"].GetBoolean(), v["officialChatEnabled"].GetBoolean(),
            v["officialAppId"].GetString()!, v["officialSandbox"].GetBoolean(),
            v["officialWhitelistGroups"].GetString()!, v["officialWhitelistPrivates"].GetString()!);
    }

    public static PlatformFeishuSettingsSlice BindPlatformFeishu(PluginConfigurationSnapshot snapshot)
    {
        var v = RequireComplete(snapshot, "feishuEnabled", "feishuAppId", "feishuApiBase",
            "feishuWhitelist", "feishuWhitelistPrivates");
        return new(v["feishuEnabled"].GetBoolean(), v["feishuAppId"].GetString()!, v["feishuApiBase"].GetString()!,
            v["feishuWhitelist"].GetString()!, v["feishuWhitelistPrivates"].GetString()!);
    }

    public static PlatformLocalSettingsSlice BindPlatformLocal(PluginConfigurationSnapshot snapshot)
    {
        var v = RequireComplete(snapshot, "localChannelIds");
        return new(v["localChannelIds"].GetString()!);
    }
}
