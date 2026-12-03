using BotAgent.Domain.Configuration;
using BotAgent.Services;

namespace BotAgent.Adapters.Persistence;

/// <summary>Pure scalar mapping of owned configuration intent onto persisted user facts.</summary>
internal static class SettingsScalarPatchApplier
{
    internal static AppSettings Apply(AppSettings persistedBaseline, ConfigurationPatch patch)
    {
        ArgumentNullException.ThrowIfNull(persistedBaseline);
        ArgumentNullException.ThrowIfNull(patch);
        var next = persistedBaseline.Snapshot();
        if (patch.Agent is { } agent) ApplyAgent(next, agent);
        if (patch.Behavior is { } behavior) ApplyBehavior(next, behavior);
        if (patch.Model is { } model) ApplyModel(next, model);
        if (patch.Music is { } music) ApplyMusic(next, music);
        if (patch.Platform is { } platform) ApplyPlatform(next, platform);
        if (patch.Reporting is { } reporting) ApplyReporting(next, reporting);
        if (patch.Voice is { } voice) ApplyVoice(next, voice);
        return next;
    }

    private static void ApplyAgent(AppSettings next, AgentChanges agent)
    {
        ApplyScalar(agent.AgentAllowedUsers, value => next.AgentAllowedUsers = value);
        ApplyScalar(agent.AgentPrefix, value => next.AgentPrefix = value);
        ApplyScalar(agent.AgentProgressSeconds, value => next.AgentProgressSeconds = value);
        ApplyScalar(agent.AgentPrompt, value => next.AgentPrompt = value);
        ApplyScalar(agent.AgentReasoningEffort, value => next.AgentReasoningEffort = value);
        ApplyScalar(agent.AgentReasoningLevels, value => next.AgentReasoningLevels = value);
        ApplyScalar(agent.AgentReplyMaxChars, value => next.AgentReplyMaxChars = value);
        ApplyScalar(agent.AgentServerBaseUrl, value => next.AgentServerBaseUrl = value);
        ApplyScalar(agent.AgentServerCommandTimeoutSeconds, value => next.AgentServerCommandTimeoutSeconds = value);
        ApplyScalar(agent.AgentServerDocker, value => next.AgentServerDocker = value);
        ApplyScalar(agent.AgentServerKeepContext, value => next.AgentServerKeepContext = value);
        ApplyScalar(agent.EnableNaturalAgent, value => next.EnableNaturalAgent = value);
        ApplyScalar(agent.AgentServerMaxSteps, value => next.AgentServerMaxSteps = value);
        ApplyScalar(agent.AgentServerModel, value => next.AgentServerModel = value);
        ApplyScalar(agent.AgentServerQqActions, value => next.AgentServerQqActions = value);
        ApplyScalar(agent.AgentServerTools, value => next.AgentServerTools = value);
        ApplyScalar(agent.AgentServerUseGate, value => next.AgentServerUseGate = value);
        ApplyScalar(agent.AgentServerWorkDir, value => next.AgentServerWorkDir = value);
        ApplyScalar(agent.EnableAgentBridge, value => next.EnableAgentBridge = value);
        ApplyScalar(agent.EnableAgentMask, value => next.AgentMaskSensitive = value);
        ApplyScalar(agent.EnableServerAgent, value => next.EnableServerAgent = value);
        ApplyScalar(agent.PanelDeployEnabled, value => next.PanelDeployEnabled = value);
        ApplyScalar(agent.PanelDeployUrl, value => next.PanelDeployUrl = value);
    }

    private static void ApplyBehavior(AppSettings next, BehaviorChanges behavior)
    {
        ApplyScalar(behavior.GroupInterjectionProbability, value => next.GroupInterjectionProbability = value);
        ApplyScalar(behavior.GroupInterjectionCooldownSeconds, value => next.GroupInterjectionCooldownSeconds = value);
        ApplyScalar(behavior.GroupContinuationWaitSeconds, value => next.GroupContinuationWaitSeconds = value);
        ApplyScalar(behavior.PrivateContinuationWaitSeconds, value => next.PrivateContinuationWaitSeconds = value);
        ApplyScalar(behavior.AiModeEnabled, value => next.AiModeEnabled = value);
        ApplyScalar(behavior.ApprovalApprovers, value => next.ApprovalApprovers = value);
        ApplyScalar(behavior.BotPersona, value => next.BotPersona = value);
        ApplyScalar(behavior.EnableApprovals, value => next.EnableApprovals = value);
        ApplyScalar(behavior.EnableLinkPreview, value => next.EnableLinkPreview = value);
        ApplyScalar(behavior.EnablePoke, value => next.EnablePoke = value);
        ApplyScalar(behavior.EnableProactive, value => next.EnableProactive = value);
        ApplyScalar(behavior.EnableProfileSummary, value => next.EnableProfileSummary = value);
        ApplyScalar(behavior.EnableQuestions, value => next.EnableQuestions = value);
        ApplyScalar(behavior.EnableStickers, value => next.EnableStickers = value);
        ApplyScalar(behavior.EnableWebSearch, value => next.EnableWebSearch = value);
        ApplyScalar(behavior.FilterActionNarration, value => next.FilterActionNarration = value);
        ApplyScalar(behavior.IgnoreBracketMessages, value => next.IgnoreBracketMessages = value);
        ApplyScalar(behavior.LinkPreviewMax, value => next.LinkPreviewMax = value);
        ApplyScalar(behavior.LinkPreviewTimeoutSeconds, value => next.LinkPreviewTimeoutSeconds = value);
        ApplyScalar(behavior.MaxAgentSteps, value => next.MaxAgentSteps = value);
        ApplyScalar(behavior.MaxConcurrentReplies, value => next.MaxConcurrentReplies = value);
        ApplyScalar(behavior.MaxContextMessages, value => next.MaxContextMessages = value);
        ApplyScalar(behavior.MaxMessagesPerConversation, value => next.MaxMessagesPerConversation = value);
        ApplyScalar(behavior.MaxProfileChars, value => next.MaxProfileChars = value);
        ApplyScalar(behavior.MoodTtlSeconds, value => next.MoodTtlSeconds = value);
        ApplyScalar(behavior.PokeCooldownSeconds, value => next.PokeCooldownSeconds = value);
        ApplyScalar(behavior.ProactiveQuietSeconds, value => next.ProactiveQuietSeconds = value);
        ApplyScalar(behavior.ProfileLookupCount, value => next.ProfileLookupCount = value);
        ApplyScalar(behavior.ProfileSummaryIntervalSeconds, value => next.ProfileSummaryIntervalSeconds = value);
        ApplyScalar(behavior.ProfileSummaryLines, value => next.ProfileSummaryLines = value);
        ApplyScalar(behavior.ProfileSummaryMaxChars, value => next.ProfileSummaryMaxChars = value);
        ApplyScalar(behavior.ProfileSummaryThreshold, value => next.ProfileSummaryThreshold = value);
        ApplyScalar(behavior.ScenarioPreset, value => next.ScenarioPreset = value);
        ApplyScalar(behavior.SegmentDelayMs, value => next.SegmentDelayMs = value);
        ApplyScalar(behavior.SplitReplies, value => next.SplitReplies = value);
        ApplyScalar(behavior.StickerCandidates, value => next.StickerCandidates = value);
        ApplyScalar(behavior.StickerCooldownSeconds, value => next.StickerCooldownSeconds = value);
        ApplyScalar(behavior.StickerCurateIntervalSeconds, value => next.StickerCurateIntervalSeconds = value);
        ApplyScalar(behavior.StickerLibraryMax, value => next.StickerLibraryMax = value);
        ApplyScalar(behavior.SuitabilityThreshold, value => next.SuitabilityThreshold = value);
        ApplyScalar(behavior.WebSearchCooldownSeconds, value => next.WebSearchCooldownSeconds = value);
        ApplyScalar(behavior.WebSearchMaxResults, value => next.WebSearchMaxResults = value);
        ApplyScalar(behavior.WebSearchSources, value => next.WebSearchSources = value);
        ApplyScalar(behavior.WebSearchTimeoutSeconds, value => next.WebSearchTimeoutSeconds = value);
        ApplyScalar(behavior.WebSearchUseModelSearch, value => next.WebSearchUseModelSearch = value);
    }

    private static void ApplyModel(AppSettings next, ModelChanges model)
    {
        ApplyScalar(model.AdaptiveSamplingEnabled, value => next.AdaptiveSamplingEnabled = value);
        ApplyScalar(model.DefaultTemperature, value => next.DefaultTemperature = value);
        ApplyScalar(model.DefaultTopP, value => next.DefaultTopP = value);
        ApplyScalar(model.EmotionalTemperature, value => next.EmotionalTemperature = value);
        ApplyScalar(model.EmotionalTopP, value => next.EmotionalTopP = value);
        ApplyScalar(model.FastModel, value => next.FastModel = value);
        ApplyScalar(model.FastReply, value => next.FastReply = value);
        ApplyScalar(model.FastThinkingBudget, value => next.FastThinkingBudget = value);
        ApplyScalar(model.FastThinkingCustomBudget, value => next.FastThinkingCustomBudget = value);
        ApplyScalar(model.MaxTokens, value => next.MaxTokens = value);
        if (model.Model.TryGetValue(out var newModel))
        { next.ModelOverride = newModel; next.Model = newModel; }
        else if (model.Model.Kind == EditKind.Clear)
        { next.ModelOverride = null; next.Model = new AppSettings().Model; }
        if (model.ModelBaseUrl.TryGetValue(out var newModelBaseUrl))
        { next.ModelBaseUrlOverride = newModelBaseUrl; next.ModelBaseUrl = newModelBaseUrl; }
        else if (model.ModelBaseUrl.Kind == EditKind.Clear)
        { next.ModelBaseUrlOverride = null; next.ModelBaseUrl = new AppSettings().ModelBaseUrl; }
        ApplyScalar(model.RationalTemperature, value => next.RationalTemperature = value);
        ApplyScalar(model.RationalTopP, value => next.RationalTopP = value);
        ApplyScalar(model.ThinkingBudget, value => next.ThinkingBudget = value);
        ApplyScalar(model.ThinkingCustomBudget, value => next.ThinkingCustomBudget = value);
    }

    private static void ApplyMusic(AppSettings next, MusicChanges music)
    {
        ApplyScalar(music.EnableMusic, value => next.EnableMusic = value);
        ApplyScalar(music.MusicBitrate, value => next.MusicBitrate = value);
        ApplyScalar(music.MusicKeepAudio, value => next.MusicKeepAudio = value);
        ApplyScalar(music.MusicLibraryMax, value => next.MusicLibraryMax = value);
        ApplyScalar(music.MusicListenCooldownSeconds, value => next.MusicListenCooldownSeconds = value);
        ApplyScalar(music.MusicMaxAnalysisSeconds, value => next.MusicMaxAnalysisSeconds = value);
        ApplyScalar(music.MusicMaxDownloadMb, value => next.MusicMaxDownloadMb = value);
        ApplyScalar(music.MusicNoteTtlDays, value => next.MusicNoteTtlDays = value);
        ApplyScalar(music.MusicSendAudioToModel, value => next.MusicSendAudioToModel = value);
        ApplyScalar(music.MusicSources, value => next.MusicSources = value);
        ApplyScalar(music.MusicUnderstandModel, value => next.MusicUnderstandModel = value);
        ApplyScalar(music.NeteaseBaseUrl, value => next.NeteaseBaseUrl = value);
    }

    private static void ApplyPlatform(AppSettings next, PlatformChanges platform)
    {
        ApplyScalar(platform.FeishuApiBase, value => next.FeishuApiBase = value);
        ApplyScalar(platform.FeishuAppId, value => next.FeishuAppId = value);
        ApplyScalar(platform.FeishuEnabled, value => next.FeishuEnabled = value);
        ApplyScalar(platform.FeishuWhitelist, value => next.FeishuWhitelist = value);
        ApplyScalar(platform.FeishuWhitelistPrivates, value => next.FeishuWhitelistPrivates = value);
        ApplyScalar(platform.LocalChannelIds, value => next.LocalChannelIds = value);
        // 共用字段的批量意图已在 FreezePatch 展开，值与来源元数据使用同一补丁。
        ApplyScalar(platform.MessageWhitelist, value => next.MessageWhitelist = value);
        ApplyScalar(platform.OfficialAppId, value => next.OfficialAppId = value);
        ApplyScalar(platform.OfficialChatEnabled, value => next.OfficialChatEnabled = value);
        ApplyScalar(platform.OfficialEnabled, value => next.OfficialEnabled = value);
        ApplyScalar(platform.OfficialSandbox, value => next.OfficialSandbox = value);
        ApplyScalar(platform.OfficialWhitelistGroups, value => next.OfficialWhitelistGroups = value);
        ApplyScalar(platform.OfficialWhitelistPrivates, value => next.OfficialWhitelistPrivates = value);
        ApplyScalar(platform.PrivateChatEnabled, value => next.PrivateChatEnabled = value);
        ApplyScalar(platform.WhitelistGroups, value => next.WhitelistGroups = value);
        ApplyScalar(platform.WhitelistPrivates, value => next.WhitelistPrivates = value);
    }

    private static void ApplyReporting(AppSettings next, ReportingChanges reporting)
    {
        ApplyScalar(reporting.HealthReportEnabled, value => next.HealthReportEnabled = value);
        ApplyScalar(reporting.HealthReportTargets, value => next.HealthReportTargets = value);
        ApplyScalar(reporting.HealthReportTime, value => next.HealthReportTime = value);
    }

    private static void ApplyVoice(AppSettings next, VoiceChanges voice)
    {
        ApplyScalar(voice.EnableVoice, value => next.EnableVoice = value);
        ApplyScalar(voice.TtsApiBase, value => next.TtsApiBase = value);
        ApplyScalar(voice.TtsModel, value => next.TtsModel = value);
        ApplyScalar(voice.TtsProvider, value => next.TtsProvider = value);
        ApplyScalar(voice.TtsServiceUrl, value => next.TtsServiceUrl = value);
        ApplyScalar(voice.VoiceEagerness, value => next.VoiceEagerness = value);
        ApplyScalar(voice.VoiceEmotion, value => next.VoiceEmotion = value);
        ApplyScalar(voice.VoiceMaxChars, value => next.VoiceMaxChars = value);
        ApplyScalar(voice.VoiceName, value => next.VoiceName = value);
        ApplyScalar(voice.VoicePitch, value => next.VoicePitch = value);
        ApplyScalar(voice.VoiceSpeed, value => next.VoiceSpeed = value);
        ApplyScalar(voice.VoiceVol, value => next.VoiceVol = value);
    }

    private static void ApplyScalar<T>(FieldEdit<T> edit, Action<T> assign)
    {
        if (edit.TryGetValue(out var value)) assign(value);
        else if (edit.Kind == EditKind.Clear)
        {
            if (typeof(T) != typeof(string)) throw new ArgumentException("invalid_scalar_clear");
            assign((T)(object)string.Empty);
        }
    }
}
