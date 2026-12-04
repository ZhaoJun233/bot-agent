using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Model;
using BotAgent.Domain.Platforms;
using BotAgent.Services.Net;

namespace BotAgent.Storage;

/// <summary>
/// Pure in-memory ownership, normalization, range validation, alias canonicalization, and field-mode extraction
/// for configuration save/validation requests. Holds no SQLite connections and executes no IO.
/// </summary>
internal static class ConfigurationIntentNormalizer
{
    private static readonly char[] ListSeparators = { ',', '，', ';', '；', ' ', '\t', '\r', '\n' };

    internal static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static readonly JsonSerializerOptions Codec = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal sealed class OwnedIntent : IDisposable
    {
        internal required ConfigurationPatch Patch { get; init; }
        internal ConfigurationPatch? FingerprintPatch { get; init; }
        internal required ImmutableArray<OwnedSecret> Secrets { get; init; }
        internal required ImmutableArray<ConfigurationFieldId> Fields { get; init; }
        internal required ImmutableArray<(ConfigurationFieldId Field, UserValueKind Mode)> Modes { get; init; }
        public void Dispose() { foreach (var secret in Secrets) secret.Bytes?.Dispose(); }
    }

    internal sealed record OwnedSecret(WritableSecretSlot Slot, ModelCredentialKey? CredentialKey,
        SecretEditKind Kind, SensitiveInput? Bytes, string? NormalizedValue)
    {
        public override string ToString() => "[redacted]";
    }

    internal sealed class AliasIntentException(ConfigurationFieldId field, string code) : Exception
    {
        internal ConfigurationFieldId Field { get; } = field;
        internal string Code { get; } = code;
    }

    internal sealed class PacingValueException(ConfigurationFieldId field, string code) : ArgumentException(code)
    {
        public ConfigurationFieldId Field { get; } = field;
        public string Code { get; } = code;
    }

    internal static OwnedIntent Own(ConfigurationSaveRequest request)
    {
        var secrets = ImmutableArray.CreateBuilder<OwnedSecret>();
        try
        {
            var slots = new HashSet<WritableSecretSlot>();
            var credentials = new HashSet<string>(StringComparer.Ordinal);
            foreach (var source in request.Secrets)
            {
                if (source is null || !Enum.IsDefined(source.Kind)) throw new ArgumentException("invalid_secret_edit");
                // 固定槽位与已登记凭据是两个命名空间：各自去重，槽位照旧全部补 Keep。
                if (source.CredentialKey is { } credentialKey)
                {
                    if (!credentials.Add(ModelCredentialStore.Name(credentialKey))) throw new ArgumentException("invalid_secret_edit");
                }
                else if (!Enum.IsDefined(source.Slot) || !slots.Add(source.Slot))
                    throw new ArgumentException("invalid_secret_edit");
                SensitiveInput? copy = null;
                string? normalized = null;
                try
                {
                    if (source.Kind == SecretEditKind.Replace)
                    {
                        copy = source.Input?.OwnCopy() ?? throw new ArgumentException("invalid_secret_input");
                        var bytes = copy.CopyBytes();
                        try
                        {
                            if (bytes.Length == 0 || bytes.Length > 16384) throw new ArgumentException("invalid_secret_size");
                            normalized = StrictUtf8.GetString(bytes).Trim();
                            if (normalized.Length == 0 || normalized.Contains('\0')) throw new ArgumentException("invalid_secret_replace");
                        }
                        finally { CryptographicOperations.ZeroMemory(bytes); }
                    }
                    secrets.Add(new(source.Slot, source.CredentialKey, source.Kind, copy, normalized));
                    copy = null;
                }
                finally { copy?.Dispose(); }
            }
            foreach (var slot in Enum.GetValues<WritableSecretSlot>())
                if (!slots.Contains(slot)) secrets.Add(new(slot, null, SecretEditKind.Keep, null, null));
            var fields = ImmutableArray.CreateBuilder<ConfigurationFieldId>();
            var patch = FreezePatch(request.Changes, fields);
            if (secrets.Any(s => s.Kind != SecretEditKind.Keep)) fields.Add(ConfigurationFieldId.AllowedSecretEdits);
            // 槽位在前、已登记凭据在后（从未登记凭据侧没有槽位），两段各自有序，指纹才可复现。
            var ordered = secrets.Where(s => s.CredentialKey is null).OrderBy(s => s.Slot)
                .Concat(secrets.Where(s => s.CredentialKey is not null).OrderBy(s => s.CredentialKey!.Value.Value, StringComparer.Ordinal))
                .ToImmutableArray();
            return new()
            {
                Patch = patch,
                Secrets = ordered,
                Fields = fields.Distinct().OrderBy(f => f).ToImmutableArray(),
                Modes = DesiredModes(patch)
            };
        }
        catch
        {
            foreach (var secret in secrets) secret.Bytes?.Dispose();
            throw;
        }
    }

    internal static OwnedIntent CanonicalizePrimaryAliases(OwnedIntent raw)
    {
        var registered = raw.Patch.Registered!;
        var primary = registered.Providers.FirstOrDefault(provider => provider.Key.Value == "primary");
        // 只有“更新”意图才把 primary 当作模型别名；新建/删除 primary 是显式对象操作。
        if (primary is null || primary.Operation != ProviderEditOperation.Update) return raw;
        var fields = raw.Fields.ToBuilder();
        FieldEdit<string> Merge(ConfigurationFieldId field, FieldEdit<string> direct, FieldEdit<string> alias)
        {
            if (alias.Kind == EditKind.Keep) return direct;
            try { alias = FreezeEdit(field, alias, ImmutableArray.CreateBuilder<ConfigurationFieldId>()); }
            catch (ArgumentException) { throw new AliasIntentException(field, "invalid_alias_intent"); }
            if (direct.Kind != EditKind.Keep && (direct.Kind != alias.Kind
                || direct.Kind == EditKind.Set && (!direct.TryGetValue(out var value)
                    || !alias.TryGetValue(out var other) || !string.Equals(value, other, StringComparison.Ordinal))))
                throw new AliasIntentException(field, "alias_conflict");
            return direct.Kind == EditKind.Keep ? alias : direct;
        }
        var model = raw.Patch.Model!;
        var mergedModel = Merge(ConfigurationFieldId.Model, model.Model, primary.Changes.ModelName);
        var mergedUrl = Merge(ConfigurationFieldId.ModelBaseUrl, model.ModelBaseUrl, primary.Changes.BaseUrl);
        var canonicalModel = new ModelChanges
        {
            AdaptiveSamplingEnabled = model.AdaptiveSamplingEnabled,
            DefaultTemperature = model.DefaultTemperature,
            DefaultTopP = model.DefaultTopP,
            EmotionalTemperature = model.EmotionalTemperature,
            EmotionalTopP = model.EmotionalTopP,
            FastModel = model.FastModel,
            FastReply = model.FastReply,
            FastThinkingBudget = model.FastThinkingBudget,
            FastThinkingCustomBudget = model.FastThinkingCustomBudget,
            MaxTokens = model.MaxTokens,
            Model = mergedModel,
            ModelBaseUrl = mergedUrl,
            RationalTemperature = model.RationalTemperature,
            RationalTopP = model.RationalTopP,
            ThinkingBudget = model.ThinkingBudget,
            ThinkingCustomBudget = model.ThinkingCustomBudget
        };
        var marker = primary with { Changes = primary.Changes with { ModelName = default, BaseUrl = default } };
        var providers = registered.Providers.Select(provider => provider.Key == primary.Key ? marker : provider).ToImmutableArray();
        var canonicalPatch = raw.Patch with { Model = canonicalModel, Registered = registered with { Providers = providers } };
        var fingerprintProviders = providers.Where(provider => !EmptyPrimaryMarker(provider)).ToImmutableArray();
        fields.Remove(ConfigurationFieldId.RegisteredProviders);
        if (!fingerprintProviders.IsEmpty) fields.Add(ConfigurationFieldId.RegisteredProviders);
        if (mergedModel.Kind != EditKind.Keep) fields.Add(ConfigurationFieldId.Model);
        if (mergedUrl.Kind != EditKind.Keep) fields.Add(ConfigurationFieldId.ModelBaseUrl);
        return new()
        {
            Patch = canonicalPatch,
            FingerprintPatch = canonicalPatch with { Registered = registered with { Providers = fingerprintProviders } },
            Fields = fields.Distinct().OrderBy(field => field).ToImmutableArray(),
            Modes = DesiredModes(canonicalPatch),
            Secrets = raw.Secrets
        };
    }

    private static bool EmptyPrimaryMarker(ProviderEdit provider)
        => provider.Key.Value == "primary" && provider.Operation == ProviderEditOperation.Update
            && provider.Changes.NameRaw.Kind == EditKind.Keep
            && provider.Changes.Priority.Kind == EditKind.Keep && provider.Changes.BaseUrl.Kind == EditKind.Keep
            && provider.Changes.ModelName.Kind == EditKind.Keep && provider.Changes.Enabled.Kind == EditKind.Keep
            && provider.Changes.Credential.Kind == CredentialBindingEditKind.KeepExisting
            // 协议/选项与基础字段同级：带协议变更的“别名”不是空标记。
            && provider.Changes.Protocol.Kind == EditKind.Keep && provider.Changes.Options.Kind == EditKind.Keep;

    private static ConfigurationPatch FreezePatch(ConfigurationPatch source, ImmutableArray<ConfigurationFieldId>.Builder fields)
    {
        var agent = FreezeAgent(source.Agent ?? new AgentChanges(), fields);
        var behavior = FreezeBehavior(source.Behavior ?? new BehaviorChanges(), fields);
        var model = FreezeModel(source.Model ?? new ModelChanges(), fields);
        var music = FreezeMusic(source.Music ?? new MusicChanges(), fields);
        var platform = FreezePlatform(source.Platform ?? new PlatformChanges(), fields);
        var reporting = FreezeReporting(source.Reporting ?? new ReportingChanges(), fields);
        var voice = FreezeVoice(source.Voice ?? new VoiceChanges(), fields);
        var registered = FreezeRegistered(source.Registered, fields);
        if (platform.PlatformPolicies.Kind != EditKind.Keep && registered.Policies.Length != 0)
            throw new ArgumentException("alias_conflict");
        return new(behavior, model, agent, platform, voice, music, reporting, registered);
    }

    private static AgentChanges FreezeAgent(AgentChanges s, ImmutableArray<ConfigurationFieldId>.Builder f) => new()
    {
        AgentAllowedUsers = FreezeEdit(ConfigurationFieldId.AgentAllowedUsers, s.AgentAllowedUsers, f),
        AgentPrefix = FreezeEdit(ConfigurationFieldId.AgentPrefix, s.AgentPrefix, f),
        AgentProgressSeconds = FreezeEdit(ConfigurationFieldId.AgentProgressSeconds, s.AgentProgressSeconds, f),
        AgentPrompt = FreezeEdit(ConfigurationFieldId.AgentPrompt, s.AgentPrompt, f),
        AgentReasoningEffort = FreezeEdit(ConfigurationFieldId.AgentReasoningEffort, s.AgentReasoningEffort, f),
        AgentReasoningLevels = FreezeEdit(ConfigurationFieldId.AgentReasoningLevels, s.AgentReasoningLevels, f),
        AgentReplyMaxChars = FreezeEdit(ConfigurationFieldId.AgentReplyMaxChars, s.AgentReplyMaxChars, f),
        AgentServerBaseUrl = FreezeEdit(ConfigurationFieldId.AgentServerBaseUrl, s.AgentServerBaseUrl, f),
        AgentServerCommandTimeoutSeconds = FreezeEdit(ConfigurationFieldId.AgentServerCommandTimeoutSeconds, s.AgentServerCommandTimeoutSeconds, f),
        AgentServerDocker = FreezeEdit(ConfigurationFieldId.AgentServerDocker, s.AgentServerDocker, f),
        AgentServerKeepContext = FreezeEdit(ConfigurationFieldId.AgentServerKeepContext, s.AgentServerKeepContext, f),
        EnableNaturalAgent = FreezeEdit(ConfigurationFieldId.EnableNaturalAgent, s.EnableNaturalAgent, f),
        AgentServerMaxSteps = FreezeEdit(ConfigurationFieldId.AgentServerMaxSteps, s.AgentServerMaxSteps, f),
        AgentServerModel = FreezeEdit(ConfigurationFieldId.AgentServerModel, s.AgentServerModel, f),
        AgentServerQqActions = FreezeEdit(ConfigurationFieldId.AgentServerQqActions, s.AgentServerQqActions, f),
        AgentServerTools = FreezeEdit(ConfigurationFieldId.AgentServerTools, s.AgentServerTools, f),
        AgentServerUseGate = FreezeEdit(ConfigurationFieldId.AgentServerUseGate, s.AgentServerUseGate, f),
        AgentServerWorkDir = FreezeEdit(ConfigurationFieldId.AgentServerWorkDir, s.AgentServerWorkDir, f),
        EnableAgentBridge = FreezeEdit(ConfigurationFieldId.EnableAgentBridge, s.EnableAgentBridge, f),
        EnableAgentMask = FreezeEdit(ConfigurationFieldId.EnableAgentMask, s.EnableAgentMask, f),
        EnableServerAgent = FreezeEdit(ConfigurationFieldId.EnableServerAgent, s.EnableServerAgent, f),
        PanelDeployEnabled = FreezeEdit(ConfigurationFieldId.PanelDeployEnabled, s.PanelDeployEnabled, f),
        PanelDeployUrl = FreezeEdit(ConfigurationFieldId.PanelDeployUrl, s.PanelDeployUrl, f),
    };

    private static BehaviorChanges FreezeBehavior(BehaviorChanges s, ImmutableArray<ConfigurationFieldId>.Builder f) => new()
    {
        GroupInterjectionProbability = FreezeEdit(ConfigurationFieldId.GroupInterjectionProbability, s.GroupInterjectionProbability, f),
        GroupInterjectionCooldownSeconds = FreezeEdit(ConfigurationFieldId.GroupInterjectionCooldownSeconds, s.GroupInterjectionCooldownSeconds, f),
        GroupContinuationWaitSeconds = FreezeEdit(ConfigurationFieldId.GroupContinuationWaitSeconds, s.GroupContinuationWaitSeconds, f),
        PrivateContinuationWaitSeconds = FreezeEdit(ConfigurationFieldId.PrivateContinuationWaitSeconds, s.PrivateContinuationWaitSeconds, f),
        AiModeEnabled = FreezeEdit(ConfigurationFieldId.AiModeEnabled, s.AiModeEnabled, f),
        ApprovalApprovers = FreezeEdit(ConfigurationFieldId.ApprovalApprovers, s.ApprovalApprovers, f),
        BotPersona = FreezeEdit(ConfigurationFieldId.BotPersona, s.BotPersona, f),
        EnableApprovals = FreezeEdit(ConfigurationFieldId.EnableApprovals, s.EnableApprovals, f),
        EnableLinkPreview = FreezeEdit(ConfigurationFieldId.EnableLinkPreview, s.EnableLinkPreview, f),
        EnablePoke = FreezeEdit(ConfigurationFieldId.EnablePoke, s.EnablePoke, f),
        EnableProactive = FreezeEdit(ConfigurationFieldId.EnableProactive, s.EnableProactive, f),
        EnableProfileSummary = FreezeEdit(ConfigurationFieldId.EnableProfileSummary, s.EnableProfileSummary, f),
        EnableQuestions = FreezeEdit(ConfigurationFieldId.EnableQuestions, s.EnableQuestions, f),
        EnableStickers = FreezeEdit(ConfigurationFieldId.EnableStickers, s.EnableStickers, f),
        EnableWebSearch = FreezeEdit(ConfigurationFieldId.EnableWebSearch, s.EnableWebSearch, f),
        FilterActionNarration = FreezeEdit(ConfigurationFieldId.FilterActionNarration, s.FilterActionNarration, f),
        IgnoreBracketMessages = FreezeEdit(ConfigurationFieldId.IgnoreBracketMessages, s.IgnoreBracketMessages, f),
        LinkPreviewMax = FreezeEdit(ConfigurationFieldId.LinkPreviewMax, s.LinkPreviewMax, f),
        LinkPreviewTimeoutSeconds = FreezeEdit(ConfigurationFieldId.LinkPreviewTimeoutSeconds, s.LinkPreviewTimeoutSeconds, f),
        MaxAgentSteps = FreezeEdit(ConfigurationFieldId.MaxAgentSteps, s.MaxAgentSteps, f),
        MaxConcurrentReplies = FreezeEdit(ConfigurationFieldId.MaxConcurrentReplies, s.MaxConcurrentReplies, f),
        MaxContextMessages = FreezeEdit(ConfigurationFieldId.MaxContextMessages, s.MaxContextMessages, f),
        MaxMessagesPerConversation = FreezeEdit(ConfigurationFieldId.MaxMessagesPerConversation, s.MaxMessagesPerConversation, f),
        MaxProfileChars = FreezeEdit(ConfigurationFieldId.MaxProfileChars, s.MaxProfileChars, f),
        MoodTtlSeconds = FreezeEdit(ConfigurationFieldId.MoodTtlSeconds, s.MoodTtlSeconds, f),
        PokeCooldownSeconds = FreezeEdit(ConfigurationFieldId.PokeCooldownSeconds, s.PokeCooldownSeconds, f),
        ProactiveQuietSeconds = FreezeEdit(ConfigurationFieldId.ProactiveQuietSeconds, s.ProactiveQuietSeconds, f),
        ProfileLookupCount = FreezeEdit(ConfigurationFieldId.ProfileLookupCount, s.ProfileLookupCount, f),
        ProfileSummaryIntervalSeconds = FreezeEdit(ConfigurationFieldId.ProfileSummaryIntervalSeconds, s.ProfileSummaryIntervalSeconds, f),
        ProfileSummaryLines = FreezeEdit(ConfigurationFieldId.ProfileSummaryLines, s.ProfileSummaryLines, f),
        ProfileSummaryMaxChars = FreezeEdit(ConfigurationFieldId.ProfileSummaryMaxChars, s.ProfileSummaryMaxChars, f),
        ProfileSummaryThreshold = FreezeEdit(ConfigurationFieldId.ProfileSummaryThreshold, s.ProfileSummaryThreshold, f),
        ScenarioPreset = FreezeEdit(ConfigurationFieldId.ScenarioPreset, s.ScenarioPreset, f),
        SegmentDelayMs = FreezeEdit(ConfigurationFieldId.SegmentDelayMs, s.SegmentDelayMs, f),
        SplitReplies = FreezeEdit(ConfigurationFieldId.SplitReplies, s.SplitReplies, f),
        StickerCandidates = FreezeEdit(ConfigurationFieldId.StickerCandidates, s.StickerCandidates, f),
        StickerCooldownSeconds = FreezeEdit(ConfigurationFieldId.StickerCooldownSeconds, s.StickerCooldownSeconds, f),
        StickerCurateIntervalSeconds = FreezeEdit(ConfigurationFieldId.StickerCurateIntervalSeconds, s.StickerCurateIntervalSeconds, f),
        StickerLibraryMax = FreezeEdit(ConfigurationFieldId.StickerLibraryMax, s.StickerLibraryMax, f),
        SuitabilityThreshold = FreezeEdit(ConfigurationFieldId.SuitabilityThreshold, s.SuitabilityThreshold, f),
        WebSearchCooldownSeconds = FreezeEdit(ConfigurationFieldId.WebSearchCooldownSeconds, s.WebSearchCooldownSeconds, f),
        WebSearchMaxResults = FreezeEdit(ConfigurationFieldId.WebSearchMaxResults, s.WebSearchMaxResults, f),
        WebSearchSources = FreezeEdit(ConfigurationFieldId.WebSearchSources, s.WebSearchSources, f),
        WebSearchTimeoutSeconds = FreezeEdit(ConfigurationFieldId.WebSearchTimeoutSeconds, s.WebSearchTimeoutSeconds, f),
        WebSearchUseModelSearch = FreezeEdit(ConfigurationFieldId.WebSearchUseModelSearch, s.WebSearchUseModelSearch, f),
    };

    private static ModelChanges FreezeModel(ModelChanges s, ImmutableArray<ConfigurationFieldId>.Builder f) => new()
    {
        AdaptiveSamplingEnabled = FreezeEdit(ConfigurationFieldId.AdaptiveSamplingEnabled, s.AdaptiveSamplingEnabled, f),
        DefaultTemperature = FreezeEdit(ConfigurationFieldId.DefaultTemperature, s.DefaultTemperature, f),
        DefaultTopP = FreezeEdit(ConfigurationFieldId.DefaultTopP, s.DefaultTopP, f),
        EmotionalTemperature = FreezeEdit(ConfigurationFieldId.EmotionalTemperature, s.EmotionalTemperature, f),
        EmotionalTopP = FreezeEdit(ConfigurationFieldId.EmotionalTopP, s.EmotionalTopP, f),
        FastModel = FreezeEdit(ConfigurationFieldId.FastModel, s.FastModel, f),
        FastReply = FreezeEdit(ConfigurationFieldId.FastReply, s.FastReply, f),
        FastThinkingBudget = FreezeEdit(ConfigurationFieldId.FastThinkingBudget, s.FastThinkingBudget, f),
        FastThinkingCustomBudget = FreezeEdit(ConfigurationFieldId.FastThinkingCustomBudget, s.FastThinkingCustomBudget, f),
        MaxTokens = FreezeEdit(ConfigurationFieldId.MaxTokens, s.MaxTokens, f),
        Model = FreezeEdit(ConfigurationFieldId.Model, s.Model, f),
        ModelBaseUrl = FreezeEdit(ConfigurationFieldId.ModelBaseUrl, s.ModelBaseUrl, f),
        RationalTemperature = FreezeEdit(ConfigurationFieldId.RationalTemperature, s.RationalTemperature, f),
        RationalTopP = FreezeEdit(ConfigurationFieldId.RationalTopP, s.RationalTopP, f),
        ThinkingBudget = FreezeEdit(ConfigurationFieldId.ThinkingBudget, s.ThinkingBudget, f),
        ThinkingCustomBudget = FreezeEdit(ConfigurationFieldId.ThinkingCustomBudget, s.ThinkingCustomBudget, f),
    };

    private static MusicChanges FreezeMusic(MusicChanges s, ImmutableArray<ConfigurationFieldId>.Builder f) => new()
    {
        EnableMusic = FreezeEdit(ConfigurationFieldId.EnableMusic, s.EnableMusic, f),
        MusicBitrate = FreezeEdit(ConfigurationFieldId.MusicBitrate, s.MusicBitrate, f),
        MusicKeepAudio = FreezeEdit(ConfigurationFieldId.MusicKeepAudio, s.MusicKeepAudio, f),
        MusicLibraryMax = FreezeEdit(ConfigurationFieldId.MusicLibraryMax, s.MusicLibraryMax, f),
        MusicListenCooldownSeconds = FreezeEdit(ConfigurationFieldId.MusicListenCooldownSeconds, s.MusicListenCooldownSeconds, f),
        MusicMaxAnalysisSeconds = FreezeEdit(ConfigurationFieldId.MusicMaxAnalysisSeconds, s.MusicMaxAnalysisSeconds, f),
        MusicMaxDownloadMb = FreezeEdit(ConfigurationFieldId.MusicMaxDownloadMb, s.MusicMaxDownloadMb, f),
        MusicNoteTtlDays = FreezeEdit(ConfigurationFieldId.MusicNoteTtlDays, s.MusicNoteTtlDays, f),
        MusicSendAudioToModel = FreezeEdit(ConfigurationFieldId.MusicSendAudioToModel, s.MusicSendAudioToModel, f),
        MusicSources = FreezeEdit(ConfigurationFieldId.MusicSources, s.MusicSources, f),
        MusicUnderstandModel = FreezeEdit(ConfigurationFieldId.MusicUnderstandModel, s.MusicUnderstandModel, f),
        NeteaseBaseUrl = FreezeEdit(ConfigurationFieldId.NeteaseBaseUrl, s.NeteaseBaseUrl, f),
    };

    private static PlatformChanges FreezePlatform(PlatformChanges s, ImmutableArray<ConfigurationFieldId>.Builder f)
    {
        // Expand the compatibility alias before freezing so values, field modes and fingerprints agree.
        // Explicit side edits win; clearing the shared field alone does not clear either side.
        var groupEdit = s.MessageWhitelist.Kind == EditKind.Set && s.WhitelistGroups.Kind == EditKind.Keep
            ? s.MessageWhitelist : s.WhitelistGroups;
        var privateEdit = s.MessageWhitelist.Kind == EditKind.Set && s.WhitelistPrivates.Kind == EditKind.Keep
            ? s.MessageWhitelist : s.WhitelistPrivates;
        return new()
        {
            FeishuApiBase = FreezeEdit(ConfigurationFieldId.FeishuApiBase, s.FeishuApiBase, f),
            FeishuAppId = FreezeEdit(ConfigurationFieldId.FeishuAppId, s.FeishuAppId, f),
            FeishuEnabled = FreezeEdit(ConfigurationFieldId.FeishuEnabled, s.FeishuEnabled, f),
            FeishuWhitelist = FreezeEdit(ConfigurationFieldId.FeishuWhitelist, s.FeishuWhitelist, f),
            FeishuWhitelistPrivates = FreezeEdit(ConfigurationFieldId.FeishuWhitelistPrivates, s.FeishuWhitelistPrivates, f),
            LocalChannelIds = FreezeEdit(ConfigurationFieldId.LocalChannelIds, s.LocalChannelIds, f),
            MessageWhitelist = FreezeEdit(ConfigurationFieldId.MessageWhitelist, s.MessageWhitelist, f),
            OfficialAppId = FreezeEdit(ConfigurationFieldId.OfficialAppId, s.OfficialAppId, f),
            OfficialChatEnabled = FreezeEdit(ConfigurationFieldId.OfficialChatEnabled, s.OfficialChatEnabled, f),
            OfficialEnabled = FreezeEdit(ConfigurationFieldId.OfficialEnabled, s.OfficialEnabled, f),
            OfficialSandbox = FreezeEdit(ConfigurationFieldId.OfficialSandbox, s.OfficialSandbox, f),
            OfficialWhitelistGroups = FreezeEdit(ConfigurationFieldId.OfficialWhitelistGroups, s.OfficialWhitelistGroups, f),
            OfficialWhitelistPrivates = FreezeEdit(ConfigurationFieldId.OfficialWhitelistPrivates, s.OfficialWhitelistPrivates, f),
            PlatformPolicies = FreezePolicies(ConfigurationFieldId.PlatformPolicies, s.PlatformPolicies, f),
            PrivateChatEnabled = FreezeEdit(ConfigurationFieldId.PrivateChatEnabled, s.PrivateChatEnabled, f),
            WhitelistGroups = FreezeEdit(ConfigurationFieldId.WhitelistGroups, groupEdit, f),
            WhitelistPrivates = FreezeEdit(ConfigurationFieldId.WhitelistPrivates, privateEdit, f),
        };
    }

    private static ReportingChanges FreezeReporting(ReportingChanges s, ImmutableArray<ConfigurationFieldId>.Builder f) => new()
    {
        HealthReportEnabled = FreezeEdit(ConfigurationFieldId.HealthReportEnabled, s.HealthReportEnabled, f),
        HealthReportTargets = FreezeEdit(ConfigurationFieldId.HealthReportTargets, s.HealthReportTargets, f),
        HealthReportTime = FreezeEdit(ConfigurationFieldId.HealthReportTime, s.HealthReportTime, f),
    };

    private static VoiceChanges FreezeVoice(VoiceChanges s, ImmutableArray<ConfigurationFieldId>.Builder f) => new()
    {
        EnableVoice = FreezeEdit(ConfigurationFieldId.EnableVoice, s.EnableVoice, f),
        TtsApiBase = FreezeEdit(ConfigurationFieldId.TtsApiBase, s.TtsApiBase, f),
        TtsModel = FreezeEdit(ConfigurationFieldId.TtsModel, s.TtsModel, f),
        TtsProvider = FreezeEdit(ConfigurationFieldId.TtsProvider, s.TtsProvider, f),
        TtsServiceUrl = FreezeEdit(ConfigurationFieldId.TtsServiceUrl, s.TtsServiceUrl, f),
        VoiceEagerness = FreezeEdit(ConfigurationFieldId.VoiceEagerness, s.VoiceEagerness, f),
        VoiceEmotion = FreezeEdit(ConfigurationFieldId.VoiceEmotion, s.VoiceEmotion, f),
        VoiceMaxChars = FreezeEdit(ConfigurationFieldId.VoiceMaxChars, s.VoiceMaxChars, f),
        VoiceName = FreezeEdit(ConfigurationFieldId.VoiceName, s.VoiceName, f),
        VoicePitch = FreezeEdit(ConfigurationFieldId.VoicePitch, s.VoicePitch, f),
        VoiceSpeed = FreezeEdit(ConfigurationFieldId.VoiceSpeed, s.VoiceSpeed, f),
        VoiceVol = FreezeEdit(ConfigurationFieldId.VoiceVol, s.VoiceVol, f),
    };

    private static FieldEdit<T> FreezeEdit<T>(ConfigurationFieldId field, FieldEdit<T> edit,
        ImmutableArray<ConfigurationFieldId>.Builder fields)
    {
        if (!Enum.IsDefined(edit.Kind)) throw new ArgumentException("invalid_edit");
        if (edit.Kind == EditKind.Keep) return default;
        fields.Add(field);
        if (edit.Kind == EditKind.Clear)
        {
            if (typeof(T) != typeof(string)) throw new ArgumentException("field_cannot_clear");
            return edit;
        }
        if (!edit.TryGetValue(out var value) || value is null) throw new ArgumentException("invalid_edit_value");
        var range = Range(field);
        if (field is ConfigurationFieldId.GroupInterjectionProbability or ConfigurationFieldId.GroupInterjectionCooldownSeconds
            or ConfigurationFieldId.GroupContinuationWaitSeconds or ConfigurationFieldId.PrivateContinuationWaitSeconds)
        {
            if (value is double seconds && !double.IsFinite(seconds)) throw new PacingValueException(field, "non_finite_number");
            var pacingValue = value is int integer ? integer : Convert.ToDouble(value, CultureInfo.InvariantCulture);
            if (pacingValue < range.Min || pacingValue > range.Max) throw new PacingValueException(field, "out_of_range");
        }
        if (value is int number && (number < range.Min || number > range.Max)) throw new ArgumentException("out_of_range");
        if (value is double fraction && (!double.IsFinite(fraction) || fraction < range.Min || fraction > range.Max))
            throw new ArgumentException("out_of_range");
        if (value is string text) return FieldEdit<T>.Set((T)(object)NormalizeText(field, text));
        return FieldEdit<T>.Set(value);
    }

    private static (double Min, double Max) Range(ConfigurationFieldId field)
        => ResearchSettings.TryGetNumericRange(field.ToString(), out var researchRange) ? researchRange : field switch
    {
        ConfigurationFieldId.AgentMaxQueued => (1, 20),
        ConfigurationFieldId.AgentProgressSeconds => (0, 3600),
        ConfigurationFieldId.AgentReplyMaxChars => (200, 3000),
        ConfigurationFieldId.AgentServerCommandTimeoutSeconds => (5, 300),
        ConfigurationFieldId.AgentServerMaxSteps => (1, 30),
        ConfigurationFieldId.AgentTimeoutSeconds => (30, 7200),
        ConfigurationFieldId.GroupInterjectionProbability => (0, 100),
        ConfigurationFieldId.GroupInterjectionCooldownSeconds => (0, 3600),
        ConfigurationFieldId.GroupContinuationWaitSeconds => (0, 30),
        ConfigurationFieldId.PrivateContinuationWaitSeconds => (0, 30),
        ConfigurationFieldId.DefaultTemperature => (0.0, 2.0),
        ConfigurationFieldId.DefaultTopP => (0.0, 1.0),
        ConfigurationFieldId.EmotionalTemperature => (0.0, 2.0),
        ConfigurationFieldId.EmotionalTopP => (0.0, 1.0),
        ConfigurationFieldId.MaxAgentSteps => (1, 3),
        ConfigurationFieldId.MaxConcurrentReplies => (1, 16),
        ConfigurationFieldId.MaxContextMessages => (10, 1000),
        ConfigurationFieldId.MaxMessagesPerConversation => (20, 100000),
        ConfigurationFieldId.MaxProfileChars => (0, 20000),
        ConfigurationFieldId.MaxTokens => (64, 32000),
        ConfigurationFieldId.MoodTtlSeconds => (0, 604800),
        ConfigurationFieldId.MusicBitrate => (32, 320),
        ConfigurationFieldId.MusicLibraryMax => (10, 5000),
        ConfigurationFieldId.MusicListenCooldownSeconds => (0, 86400),
        ConfigurationFieldId.MusicMaxAnalysisSeconds => (20, 600),
        ConfigurationFieldId.MusicMaxDownloadMb => (1, 64),
        ConfigurationFieldId.MusicNoteTtlDays => (1, 365),
        ConfigurationFieldId.PokeCooldownSeconds => (0, 86400),
        ConfigurationFieldId.ProactiveQuietSeconds => (1, 3600),
        ConfigurationFieldId.ProfileLookupCount => (0, 50),
        ConfigurationFieldId.ProfileSummaryIntervalSeconds => (0, 86400),
        ConfigurationFieldId.ProfileSummaryLines => (0, 50),
        ConfigurationFieldId.ProfileSummaryMaxChars => (40, 2000),
        ConfigurationFieldId.ProfileSummaryThreshold => (5, 500),
        ConfigurationFieldId.RationalTemperature => (0.0, 2.0),
        ConfigurationFieldId.RationalTopP => (0.0, 1.0),
        ConfigurationFieldId.SegmentDelayMs => (0, int.MaxValue),
        ConfigurationFieldId.StickerCandidates => (0, 20),
        ConfigurationFieldId.StickerCooldownSeconds => (0, 86400),
        ConfigurationFieldId.StickerCurateIntervalSeconds => (0, 86400),
        ConfigurationFieldId.StickerLibraryMax => (0, 2000),
        ConfigurationFieldId.SuitabilityThreshold => (0, 100),
        ConfigurationFieldId.VoiceEagerness => (0, 100),
        ConfigurationFieldId.VoiceMaxChars => (10, 300),
        ConfigurationFieldId.VoicePitch => (-12, 12),
        ConfigurationFieldId.VoiceSpeed => (50, 200),
        ConfigurationFieldId.VoiceVol => (0, 1000),
        _ => (double.MinValue, double.MaxValue)
    };

    private static string NormalizeText(ConfigurationFieldId field, string text)
    {
        if (StrictUtf8.GetByteCount(text) > 32768) throw new ArgumentException("string_too_large");
        if (ResearchSettings.TryNormalizeText(field.ToString(), text, out var researchText)) text = researchText;
        if (field is
            ConfigurationFieldId.AgentModel
            or ConfigurationFieldId.AgentPrefix
            or ConfigurationFieldId.AgentPrompt
            or ConfigurationFieldId.AgentReasoningEffort
            or ConfigurationFieldId.AgentServerBaseUrl
            or ConfigurationFieldId.AgentServerModel
            or ConfigurationFieldId.AgentServerQqActions
            or ConfigurationFieldId.AgentServerTools
            or ConfigurationFieldId.AgentServerWorkDir
            or ConfigurationFieldId.AgentTarget
            or ConfigurationFieldId.AgentTools
            or ConfigurationFieldId.AgentWorkDir
            or ConfigurationFieldId.ApprovalApprovers
            or ConfigurationFieldId.FastModel
            or ConfigurationFieldId.FastThinkingBudget
            or ConfigurationFieldId.FastThinkingCustomBudget
            or ConfigurationFieldId.FeishuApiBase
            or ConfigurationFieldId.FeishuAppId
            or ConfigurationFieldId.FeishuWhitelist
            or ConfigurationFieldId.FeishuWhitelistPrivates
            or ConfigurationFieldId.HealthReportTargets
            or ConfigurationFieldId.HealthReportTime
            or ConfigurationFieldId.Model
            or ConfigurationFieldId.ModelBaseUrl
            or ConfigurationFieldId.MusicUnderstandModel
            or ConfigurationFieldId.NeteaseBaseUrl
            or ConfigurationFieldId.OfficialAppId
            or ConfigurationFieldId.OfficialWhitelistGroups
            or ConfigurationFieldId.OfficialWhitelistPrivates
            or ConfigurationFieldId.PanelDeployUrl
            or ConfigurationFieldId.ScenarioPreset
            or ConfigurationFieldId.ThinkingBudget
            or ConfigurationFieldId.ThinkingCustomBudget
            or ConfigurationFieldId.TtsApiBase
            or ConfigurationFieldId.TtsModel
            or ConfigurationFieldId.TtsProvider
            or ConfigurationFieldId.TtsServiceUrl
            or ConfigurationFieldId.VoiceEmotion
            or ConfigurationFieldId.VoiceName) text = text.Trim();
        if (field is ConfigurationFieldId.AgentReasoningEffort or ConfigurationFieldId.ThinkingBudget
            or ConfigurationFieldId.FastThinkingBudget) text = text.ToLowerInvariant();
        if (field == ConfigurationFieldId.AgentReasoningEffort && text is "" or "default") text = "auto";
        var limit = field switch
        {
            ConfigurationFieldId.AgentPrompt => 8000,
            ConfigurationFieldId.AgentReasoningLevels => 1000,
            ConfigurationFieldId.ApprovalApprovers => 300,
            _ => int.MaxValue
        };
        if (text.Length > limit) text = text[..limit];
        StrictUtf8.GetByteCount(text);
        if (field is ConfigurationFieldId.Model or ConfigurationFieldId.AgentModel or ConfigurationFieldId.AgentServerModel
            or ConfigurationFieldId.FastModel or ConfigurationFieldId.MusicUnderstandModel or ConfigurationFieldId.TtsModel)
            if (text.Length > 1024) throw new ArgumentException("model_name_too_large");
        if (field is ConfigurationFieldId.ModelBaseUrl or ConfigurationFieldId.AgentServerBaseUrl or ConfigurationFieldId.FeishuApiBase
            or ConfigurationFieldId.TtsApiBase or ConfigurationFieldId.TtsServiceUrl or ConfigurationFieldId.NeteaseBaseUrl
            or ConfigurationFieldId.PanelDeployUrl) ValidateUrl(text);
        return text;
    }

    private static FieldEdit<ImmutableArray<PlatformPolicyEntry>> FreezePolicies(ConfigurationFieldId field,
        FieldEdit<ImmutableArray<PlatformPolicyEntry>> edit, ImmutableArray<ConfigurationFieldId>.Builder fields)
    {
        if (edit.Kind == EditKind.Keep) return default;
        fields.Add(field);
        if (edit.Kind == EditKind.Clear) return edit;
        if (!edit.TryGetValue(out var array) || array.IsDefault || array.Length > 32)
            throw new ArgumentException("invalid_policies");
        var copy = array.Select(p => p is null ? throw new ArgumentException("invalid_policy")
            : new PlatformPolicyEntry(FreezeTarget(p.Target), FreezePolicy(p.Configuration))).ToImmutableArray();
        if (copy.Select(p => p.Target).Distinct().Count() != copy.Length) throw new ArgumentException("duplicate_policy");
        return FieldEdit<ImmutableArray<PlatformPolicyEntry>>.Set(copy.OrderBy(p => TargetOrder(p.Target), StringComparer.Ordinal).ToImmutableArray());
    }

    private static RegisteredConfigurationChanges FreezeRegistered(RegisteredConfigurationChanges? source,
        ImmutableArray<ConfigurationFieldId>.Builder fields)
    {
        if (source is null) return new(ImmutableArray<PluginEnabledEdit>.Empty,
            ImmutableArray<ProviderEdit>.Empty, ImmutableArray<PolicyEdit>.Empty,
            ImmutableArray<ConversationProfileEdit>.Empty);
        var rawProfiles = source.ConversationProfiles.IsDefault
            ? ImmutableArray<ConversationProfileEdit>.Empty : source.ConversationProfiles;
        if (source.Plugins.IsDefault || source.Providers.IsDefault || source.Policies.IsDefault
            || source.Plugins.Length > 128 || source.Providers.Length > 64 || source.Policies.Length > 32
            || rawProfiles.Length > ConversationProfileValidator.MaxProfiles)
            throw new ArgumentException("invalid_registered_configuration");
        var plugins = source.Plugins.Select(p => p is null ? throw new ArgumentException("invalid_plugin")
            : new PluginEnabledEdit(new(CheckKey(p.Key.Value)), p.Enabled)).OrderBy(p => p.Key.Value, StringComparer.Ordinal).ToImmutableArray();
        var providers = source.Providers.Select(p => FreezeProvider(p, fields)).OrderBy(p => p.Key.Value, StringComparer.Ordinal).ToImmutableArray();
        var policies = source.Policies.Select(p => p is null ? throw new ArgumentException("invalid_policy")
            : new PolicyEdit(FreezeTarget(p.Target), FreezePolicy(p.Configuration))).OrderBy(p => TargetOrder(p.Target), StringComparer.Ordinal).ToImmutableArray();
        var conversationProfiles = rawProfiles.Select(ConversationProfileValidator.FreezeEdit)
            .OrderBy(p => ConversationProfileValidator.KeyOrder(p.Key), StringComparer.Ordinal).ToImmutableArray();
        if (plugins.Select(p => p.Key).Distinct().Count() != plugins.Length
            || providers.Select(p => p.Key).Distinct().Count() != providers.Length
            || policies.Select(p => p.Target).Distinct().Count() != policies.Length
            || conversationProfiles.Select(p => p.Key).Distinct().Count() != conversationProfiles.Length)
            throw new ArgumentException("duplicate_registered_object");
        if (plugins.Length != 0) fields.Add(ConfigurationFieldId.RegisteredPlugins);
        if (providers.Length != 0) fields.Add(ConfigurationFieldId.RegisteredProviders);
        if (policies.Length != 0) fields.Add(ConfigurationFieldId.PlatformPolicies);
        if (conversationProfiles.Length != 0) fields.Add(ConfigurationFieldId.ConversationProfiles);
        return new(plugins, providers, policies, conversationProfiles);
    }

    private static ProviderEdit FreezeProvider(ProviderEdit provider, ImmutableArray<ConfigurationFieldId>.Builder fields)
    {
        if (provider is null || provider.Changes is not { } changes || changes.Credential is null)
            throw new ArgumentException("invalid_provider");
        if (!Enum.IsDefined(provider.Operation)) throw new ArgumentException("invalid_provider_operation");
        var field = ConfigurationFieldId.RegisteredProviders;
        var result = new ProviderMetadataPatch(FreezeEdit(field, changes.NameRaw, fields),
            FreezeEdit(field, changes.Priority, fields), FreezeEdit(field, changes.BaseUrl, fields),
            FreezeEdit(field, changes.ModelName, fields), FreezeEdit(field, changes.Enabled, fields), changes.Credential,
            FreezeEdit(field, changes.Protocol, fields), FreezeEdit(field, changes.Options, fields));
        if (result.BaseUrl.TryGetValue(out var url)) ValidateUrl(url);
        if (result.Options.TryGetValue(out var options))
            result = result with { Options = FieldEdit<ModelProtocolOptions>.Set(FreezeProtocolOptions(options)) };
        return new(new(CheckKey(provider.Key.Value)), result, provider.Operation);
    }

    private static string CheckKey(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 128) throw new ArgumentException("invalid_object_key");
        StrictUtf8.GetByteCount(text);
        return text;
    }

    internal static PolicyTarget FreezeTarget(PolicyTarget target)
    {
        string Normalize(string platform)
        {
            CheckKey(platform);
            return PlatformId.Normalize(platform);
        }
        return target switch
        {
            PolicyTarget.AccountDefault account => new PolicyTarget.AccountDefault(Normalize(account.PlatformId), CheckKey(account.AccountScope)),
            PolicyTarget.Instance instance => new PolicyTarget.Instance(new DriverKey(Normalize(instance.Key.PlatformId),
                CheckKey(instance.Key.AccountScope), instance.Key.InstanceId is null ? throw new ArgumentException("invalid_instance") : instance.Key.InstanceId)),
            _ => throw new ArgumentException("invalid_policy_target")
        };
    }

    internal static string TargetOrder(PolicyTarget target) => JsonSerializer.Serialize(target, Codec);

    internal static PlatformPolicyConfiguration FreezePolicy(PlatformPolicyConfiguration policy)
    {
        if (policy is null || !Enum.IsDefined(policy.Enabled) || !Enum.IsDefined(policy.ChatEnabled)
            || policy.AllowedActions is null || !Enum.IsDefined(policy.AllowedActions.Kind)
            || policy.AllowedActions.Actions.IsDefault || policy.Features.IsDefault || policy.Features.Length > 32
            || policy.AllowedActions.Actions.Length > 64) throw new ArgumentException("invalid_policy");
        var knownActions = new HashSet<string>(new[] { "like", "poke", "emoji_like", "recall", "ban", "kick", "card", "group_name", "leave", "send" }, StringComparer.Ordinal);
        var actions = policy.AllowedActions.Actions.ToArray();
        if (actions.Any(a => !knownActions.Contains(a.Value)) || actions.Distinct().Count() != actions.Length
            || (policy.AllowedActions.Kind == ActionRuleKind.Inherit && actions.Length != 0))
            throw new ArgumentException("invalid_policy_actions");
        var features = policy.Features.Select(f => f is null || !Enum.IsDefined(f.Feature)
            ? throw new ArgumentException("invalid_feature") : f with { }).OrderBy(f => f.Feature).ToImmutableArray();
        if (features.Select(f => f.Feature).Distinct().Count() != features.Length) throw new ArgumentException("duplicate_feature");
        return new(policy.Enabled, policy.ChatEnabled, FreezeList(policy.GroupWhitelist), FreezeList(policy.PrivateWhitelist),
            new(policy.AllowedActions.Kind, actions.OrderBy(a => a.Value, StringComparer.Ordinal).ToImmutableArray()), features);
    }

    private static ListRule FreezeList(ListRule rule)
    {
        if (rule is null || !Enum.IsDefined(rule.Kind)) throw new ArgumentException("invalid_list_rule");
        if (rule.TryGetExplicitValue(out var text))
        {
            if (text.Length > 4096) throw new ArgumentException("list_too_large");
            StrictUtf8.GetByteCount(text);
            return ListRule.Explicit(NormalizeListText(text));
        }
        return rule.Kind == ListRuleKind.Inherit ? ListRule.Inherit() : ListRule.AllowAll();
    }

    private static string NormalizeListText(string text)
    {
        if (text.Length == 0) return text;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<string>();
        foreach (var token in text.Split(ListSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (seen.Add(token)) kept.Add(token);
        return kept.Count == 0 ? string.Empty : string.Join(",", kept);
    }

    private static ModelProtocolOptions FreezeProtocolOptions(ModelProtocolOptions options)
    {
        static string? Text(string? value, int max)
        {
            if (value is null) return null;
            var trimmed = value.Trim();
            if (trimmed.Length == 0) return null;
            if (trimmed.Length > max) throw new ArgumentException("invalid_provider_options");
            return trimmed;
        }
        var deployment = Text(options.AzureDeployment, 256);
        var azureVersion = Text(options.AzureApiVersion, 64) ?? "2024-10-21";
        var anthropicVersion = Text(options.AnthropicVersion, 64) ?? "2023-06-01";
        var timeout = options.TimeoutSeconds is { } seconds ? Math.Clamp(seconds, 1, 300) : (int?)null;
        return options with { AzureDeployment = deployment, AzureApiVersion = azureVersion, AnthropicVersion = anthropicVersion, TimeoutSeconds = timeout };
    }

    private static void ValidateUrl(string text)
    {
        if (text.Length == 0) return;
        if (text.Length > 2048 || !Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0)
            throw new ArgumentException("invalid_url");
    }

    internal static ImmutableArray<(ConfigurationFieldId Field, UserValueKind Mode)> DesiredModes(ConfigurationPatch patch)
    {
        var modes = ImmutableArray.CreateBuilder<(ConfigurationFieldId, UserValueKind)>();
        AddAgentModes(modes, patch.Agent!);
        AddBehaviorModes(modes, patch.Behavior!);
        AddModelModes(modes, patch.Model!);
        AddMusicModes(modes, patch.Music!);
        AddPlatformModes(modes, patch.Platform!, patch.Registered!);
        AddReportingModes(modes, patch.Reporting!);
        AddVoiceModes(modes, patch.Voice!);
        return modes.ToImmutable();
    }

    private static void AddMode<T>(ImmutableArray<(ConfigurationFieldId, UserValueKind)>.Builder modes,
        ConfigurationFieldId field, FieldEdit<T> edit)
    {
        if (edit.Kind == EditKind.Keep) return;
        var inherit = edit.Kind == EditKind.Clear && field is ConfigurationFieldId.Model or ConfigurationFieldId.ModelBaseUrl;
        modes.Add((field, inherit ? UserValueKind.Inherited : UserValueKind.Explicit));
    }

    private static void AddAgentModes(ImmutableArray<(ConfigurationFieldId, UserValueKind)>.Builder m, AgentChanges a)
    {
        AddMode(m, ConfigurationFieldId.AgentAllowedUsers, a.AgentAllowedUsers);
        AddMode(m, ConfigurationFieldId.AgentPrefix, a.AgentPrefix);
        AddMode(m, ConfigurationFieldId.AgentProgressSeconds, a.AgentProgressSeconds);
        AddMode(m, ConfigurationFieldId.AgentPrompt, a.AgentPrompt);
        AddMode(m, ConfigurationFieldId.AgentReasoningEffort, a.AgentReasoningEffort);
        AddMode(m, ConfigurationFieldId.AgentReasoningLevels, a.AgentReasoningLevels);
        AddMode(m, ConfigurationFieldId.AgentReplyMaxChars, a.AgentReplyMaxChars);
        AddMode(m, ConfigurationFieldId.AgentServerBaseUrl, a.AgentServerBaseUrl);
        AddMode(m, ConfigurationFieldId.AgentServerCommandTimeoutSeconds, a.AgentServerCommandTimeoutSeconds);
        AddMode(m, ConfigurationFieldId.AgentServerDocker, a.AgentServerDocker);
        AddMode(m, ConfigurationFieldId.AgentServerKeepContext, a.AgentServerKeepContext);
        AddMode(m, ConfigurationFieldId.EnableNaturalAgent, a.EnableNaturalAgent);
        AddMode(m, ConfigurationFieldId.AgentServerMaxSteps, a.AgentServerMaxSteps);
        AddMode(m, ConfigurationFieldId.AgentServerModel, a.AgentServerModel);
        AddMode(m, ConfigurationFieldId.AgentServerQqActions, a.AgentServerQqActions);
        AddMode(m, ConfigurationFieldId.AgentServerTools, a.AgentServerTools);
        AddMode(m, ConfigurationFieldId.AgentServerUseGate, a.AgentServerUseGate);
        AddMode(m, ConfigurationFieldId.AgentServerWorkDir, a.AgentServerWorkDir);
        AddMode(m, ConfigurationFieldId.EnableAgentBridge, a.EnableAgentBridge);
        AddMode(m, ConfigurationFieldId.EnableAgentMask, a.EnableAgentMask);
        AddMode(m, ConfigurationFieldId.EnableServerAgent, a.EnableServerAgent);
        AddMode(m, ConfigurationFieldId.PanelDeployEnabled, a.PanelDeployEnabled);
        AddMode(m, ConfigurationFieldId.PanelDeployUrl, a.PanelDeployUrl);
    }

    private static void AddBehaviorModes(ImmutableArray<(ConfigurationFieldId, UserValueKind)>.Builder m, BehaviorChanges b)
    {
        AddMode(m, ConfigurationFieldId.GroupInterjectionProbability, b.GroupInterjectionProbability);
        AddMode(m, ConfigurationFieldId.GroupInterjectionCooldownSeconds, b.GroupInterjectionCooldownSeconds);
        AddMode(m, ConfigurationFieldId.GroupContinuationWaitSeconds, b.GroupContinuationWaitSeconds);
        AddMode(m, ConfigurationFieldId.PrivateContinuationWaitSeconds, b.PrivateContinuationWaitSeconds);
        AddMode(m, ConfigurationFieldId.AiModeEnabled, b.AiModeEnabled);
        AddMode(m, ConfigurationFieldId.ApprovalApprovers, b.ApprovalApprovers);
        AddMode(m, ConfigurationFieldId.BotPersona, b.BotPersona);
        AddMode(m, ConfigurationFieldId.EnableApprovals, b.EnableApprovals);
        AddMode(m, ConfigurationFieldId.EnableLinkPreview, b.EnableLinkPreview);
        AddMode(m, ConfigurationFieldId.EnablePoke, b.EnablePoke);
        AddMode(m, ConfigurationFieldId.EnableProactive, b.EnableProactive);
        AddMode(m, ConfigurationFieldId.EnableProfileSummary, b.EnableProfileSummary);
        AddMode(m, ConfigurationFieldId.EnableQuestions, b.EnableQuestions);
        AddMode(m, ConfigurationFieldId.EnableStickers, b.EnableStickers);
        AddMode(m, ConfigurationFieldId.EnableWebSearch, b.EnableWebSearch);
        AddMode(m, ConfigurationFieldId.FilterActionNarration, b.FilterActionNarration);
        AddMode(m, ConfigurationFieldId.IgnoreBracketMessages, b.IgnoreBracketMessages);
        AddMode(m, ConfigurationFieldId.LinkPreviewMax, b.LinkPreviewMax);
        AddMode(m, ConfigurationFieldId.LinkPreviewTimeoutSeconds, b.LinkPreviewTimeoutSeconds);
        AddMode(m, ConfigurationFieldId.MaxAgentSteps, b.MaxAgentSteps);
        AddMode(m, ConfigurationFieldId.MaxConcurrentReplies, b.MaxConcurrentReplies);
        AddMode(m, ConfigurationFieldId.MaxContextMessages, b.MaxContextMessages);
        AddMode(m, ConfigurationFieldId.MaxMessagesPerConversation, b.MaxMessagesPerConversation);
        AddMode(m, ConfigurationFieldId.MaxProfileChars, b.MaxProfileChars);
        AddMode(m, ConfigurationFieldId.MoodTtlSeconds, b.MoodTtlSeconds);
        AddMode(m, ConfigurationFieldId.PokeCooldownSeconds, b.PokeCooldownSeconds);
        AddMode(m, ConfigurationFieldId.ProactiveQuietSeconds, b.ProactiveQuietSeconds);
        AddMode(m, ConfigurationFieldId.ProfileLookupCount, b.ProfileLookupCount);
        AddMode(m, ConfigurationFieldId.ProfileSummaryIntervalSeconds, b.ProfileSummaryIntervalSeconds);
        AddMode(m, ConfigurationFieldId.ProfileSummaryLines, b.ProfileSummaryLines);
        AddMode(m, ConfigurationFieldId.ProfileSummaryMaxChars, b.ProfileSummaryMaxChars);
        AddMode(m, ConfigurationFieldId.ProfileSummaryThreshold, b.ProfileSummaryThreshold);
        AddMode(m, ConfigurationFieldId.ScenarioPreset, b.ScenarioPreset);
        AddMode(m, ConfigurationFieldId.SegmentDelayMs, b.SegmentDelayMs);
        AddMode(m, ConfigurationFieldId.SplitReplies, b.SplitReplies);
        AddMode(m, ConfigurationFieldId.StickerCandidates, b.StickerCandidates);
        AddMode(m, ConfigurationFieldId.StickerCooldownSeconds, b.StickerCooldownSeconds);
        AddMode(m, ConfigurationFieldId.StickerCurateIntervalSeconds, b.StickerCurateIntervalSeconds);
        AddMode(m, ConfigurationFieldId.StickerLibraryMax, b.StickerLibraryMax);
        AddMode(m, ConfigurationFieldId.SuitabilityThreshold, b.SuitabilityThreshold);
        AddMode(m, ConfigurationFieldId.WebSearchCooldownSeconds, b.WebSearchCooldownSeconds);
        AddMode(m, ConfigurationFieldId.WebSearchMaxResults, b.WebSearchMaxResults);
        AddMode(m, ConfigurationFieldId.WebSearchSources, b.WebSearchSources);
        AddMode(m, ConfigurationFieldId.WebSearchTimeoutSeconds, b.WebSearchTimeoutSeconds);
        AddMode(m, ConfigurationFieldId.WebSearchUseModelSearch, b.WebSearchUseModelSearch);
    }

    private static void AddModelModes(ImmutableArray<(ConfigurationFieldId, UserValueKind)>.Builder m, ModelChanges mc)
    {
        AddMode(m, ConfigurationFieldId.AdaptiveSamplingEnabled, mc.AdaptiveSamplingEnabled);
        AddMode(m, ConfigurationFieldId.DefaultTemperature, mc.DefaultTemperature);
        AddMode(m, ConfigurationFieldId.DefaultTopP, mc.DefaultTopP);
        AddMode(m, ConfigurationFieldId.EmotionalTemperature, mc.EmotionalTemperature);
        AddMode(m, ConfigurationFieldId.EmotionalTopP, mc.EmotionalTopP);
        AddMode(m, ConfigurationFieldId.FastModel, mc.FastModel);
        AddMode(m, ConfigurationFieldId.FastReply, mc.FastReply);
        AddMode(m, ConfigurationFieldId.FastThinkingBudget, mc.FastThinkingBudget);
        AddMode(m, ConfigurationFieldId.FastThinkingCustomBudget, mc.FastThinkingCustomBudget);
        AddMode(m, ConfigurationFieldId.MaxTokens, mc.MaxTokens);
        AddMode(m, ConfigurationFieldId.Model, mc.Model);
        AddMode(m, ConfigurationFieldId.ModelBaseUrl, mc.ModelBaseUrl);
        AddMode(m, ConfigurationFieldId.RationalTemperature, mc.RationalTemperature);
        AddMode(m, ConfigurationFieldId.RationalTopP, mc.RationalTopP);
        AddMode(m, ConfigurationFieldId.ThinkingBudget, mc.ThinkingBudget);
        AddMode(m, ConfigurationFieldId.ThinkingCustomBudget, mc.ThinkingCustomBudget);
    }

    private static void AddMusicModes(ImmutableArray<(ConfigurationFieldId, UserValueKind)>.Builder m, MusicChanges mu)
    {
        AddMode(m, ConfigurationFieldId.EnableMusic, mu.EnableMusic);
        AddMode(m, ConfigurationFieldId.MusicBitrate, mu.MusicBitrate);
        AddMode(m, ConfigurationFieldId.MusicKeepAudio, mu.MusicKeepAudio);
        AddMode(m, ConfigurationFieldId.MusicLibraryMax, mu.MusicLibraryMax);
        AddMode(m, ConfigurationFieldId.MusicListenCooldownSeconds, mu.MusicListenCooldownSeconds);
        AddMode(m, ConfigurationFieldId.MusicMaxAnalysisSeconds, mu.MusicMaxAnalysisSeconds);
        AddMode(m, ConfigurationFieldId.MusicMaxDownloadMb, mu.MusicMaxDownloadMb);
        AddMode(m, ConfigurationFieldId.MusicNoteTtlDays, mu.MusicNoteTtlDays);
        AddMode(m, ConfigurationFieldId.MusicSendAudioToModel, mu.MusicSendAudioToModel);
        AddMode(m, ConfigurationFieldId.MusicSources, mu.MusicSources);
        AddMode(m, ConfigurationFieldId.MusicUnderstandModel, mu.MusicUnderstandModel);
        AddMode(m, ConfigurationFieldId.NeteaseBaseUrl, mu.NeteaseBaseUrl);
    }

    private static void AddPlatformModes(ImmutableArray<(ConfigurationFieldId, UserValueKind)>.Builder m,
        PlatformChanges p, RegisteredConfigurationChanges r)
    {
        AddMode(m, ConfigurationFieldId.FeishuApiBase, p.FeishuApiBase);
        AddMode(m, ConfigurationFieldId.FeishuAppId, p.FeishuAppId);
        AddMode(m, ConfigurationFieldId.FeishuEnabled, p.FeishuEnabled);
        AddMode(m, ConfigurationFieldId.FeishuWhitelist, p.FeishuWhitelist);
        AddMode(m, ConfigurationFieldId.FeishuWhitelistPrivates, p.FeishuWhitelistPrivates);
        AddMode(m, ConfigurationFieldId.LocalChannelIds, p.LocalChannelIds);
        AddMode(m, ConfigurationFieldId.MessageWhitelist, p.MessageWhitelist);
        AddMode(m, ConfigurationFieldId.OfficialAppId, p.OfficialAppId);
        AddMode(m, ConfigurationFieldId.OfficialChatEnabled, p.OfficialChatEnabled);
        AddMode(m, ConfigurationFieldId.OfficialEnabled, p.OfficialEnabled);
        AddMode(m, ConfigurationFieldId.OfficialSandbox, p.OfficialSandbox);
        AddMode(m, ConfigurationFieldId.OfficialWhitelistGroups, p.OfficialWhitelistGroups);
        AddMode(m, ConfigurationFieldId.OfficialWhitelistPrivates, p.OfficialWhitelistPrivates);
        AddMode(m, ConfigurationFieldId.PlatformPolicies, p.PlatformPolicies);
        if (p.PlatformPolicies.Kind == EditKind.Keep && r.Policies.Length != 0)
            m.Add((ConfigurationFieldId.PlatformPolicies, UserValueKind.Explicit));
        AddMode(m, ConfigurationFieldId.PrivateChatEnabled, p.PrivateChatEnabled);
        AddMode(m, ConfigurationFieldId.WhitelistGroups, p.WhitelistGroups);
        AddMode(m, ConfigurationFieldId.WhitelistPrivates, p.WhitelistPrivates);
    }

    private static void AddReportingModes(ImmutableArray<(ConfigurationFieldId, UserValueKind)>.Builder m, ReportingChanges r)
    {
        AddMode(m, ConfigurationFieldId.HealthReportEnabled, r.HealthReportEnabled);
        AddMode(m, ConfigurationFieldId.HealthReportTargets, r.HealthReportTargets);
        AddMode(m, ConfigurationFieldId.HealthReportTime, r.HealthReportTime);
    }

    private static void AddVoiceModes(ImmutableArray<(ConfigurationFieldId, UserValueKind)>.Builder m, VoiceChanges v)
    {
        AddMode(m, ConfigurationFieldId.EnableVoice, v.EnableVoice);
        AddMode(m, ConfigurationFieldId.TtsApiBase, v.TtsApiBase);
        AddMode(m, ConfigurationFieldId.TtsModel, v.TtsModel);
        AddMode(m, ConfigurationFieldId.TtsProvider, v.TtsProvider);
        AddMode(m, ConfigurationFieldId.TtsServiceUrl, v.TtsServiceUrl);
        AddMode(m, ConfigurationFieldId.VoiceEagerness, v.VoiceEagerness);
        AddMode(m, ConfigurationFieldId.VoiceEmotion, v.VoiceEmotion);
        AddMode(m, ConfigurationFieldId.VoiceMaxChars, v.VoiceMaxChars);
        AddMode(m, ConfigurationFieldId.VoiceName, v.VoiceName);
        AddMode(m, ConfigurationFieldId.VoicePitch, v.VoicePitch);
        AddMode(m, ConfigurationFieldId.VoiceSpeed, v.VoiceSpeed);
        AddMode(m, ConfigurationFieldId.VoiceVol, v.VoiceVol);
    }
}
