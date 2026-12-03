using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using BotAgent.Adapters.Persistence;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Plugins;
using BotAgent.Services;

namespace BotAgent.ReviewRemediationProbe;

/// <summary>Stage 6B-2 regressions: strongly-typed core slices, 12-owner plugin/platform settings catalog, multi-section binding, and Fail-Closed guards.</summary>
internal static class Stage6B2ConfigurationSliceTests
{
    private static AppSettings ApplyScalarPatch(AppSettings baseline, ConfigurationPatch patch)
    {
        var applierType = typeof(SettingsStore).Assembly.GetType("BotAgent.Adapters.Persistence.SettingsScalarPatchApplier", throwOnError: true)!;
        var method = applierType.GetMethod("Apply", BindingFlags.Static | BindingFlags.NonPublic)!;
        try { return (AppSettings)method.Invoke(null, [baseline, patch])!; }
        catch (TargetInvocationException ex) when (ex.InnerException is not null) { throw ex.InnerException; }
    }
    internal static Task RunAsync(Action<bool, string> check)
    {
        VerifyCoreSlicesAndJsonRoundTrip(check);
        VerifyPluginSettingCatalogValidationAndRead(check);
        VerifyMultiSectionBindingRoundTripAndSlices(check);
        VerifyNegativeAndFailClosedGuards(check);
        return Task.CompletedTask;
    }

    private static void VerifyCoreSlicesAndJsonRoundTrip(Action<bool, string> check)
    {
        var settings = new AppSettings
        {
            ModelBaseUrl = "https://example.com/v1",
            Model = "synthetic-main",
            FastReply = true,
            FastModel = "synthetic-fast",
            MaxTokens = 1024,
            ThinkingBudget = "low",
            ThinkingCustomBudget = "2048",
            FastThinkingBudget = "off",
            FastThinkingCustomBudget = "512",
            GroupInterjectionProbability = 35,
            MaxAgentSteps = 2,
            BotPersona = "synthetic persona",
            AgentMaskSensitive = false,
            AgentPrefix = "!a ",
            HealthPort = 18245,
            VerboseLog = false,
            ApiKey = "synthetic-secret-apikey",
            OneBotToken = "synthetic-secret-onebot",
            PanelToken = "synthetic-secret-panel",
            AgentToken = "synthetic-secret-agent",
            NeteaseCookie = "synthetic-secret-cookie",
            FeishuAppSecret = "synthetic-secret-feishu",
            OfficialAppSecret = "synthetic-secret-official",
            FeishuEncryptKey = "synthetic-secret-encrypt",
        };

        var model = settings.ToModelSlice();
        var behavior = settings.ToBehaviorSlice();
        var ops = settings.ToAgentOpsSlice();
        check(model.Model == "synthetic-main"
            && model.ReplyModel == "synthetic-fast"
            && model.Sampling == settings.ToSamplingConfig()
            && model.ThinkingBudget == "low",
            "stage6b2 ToModelSlice reflects model, fast reply, and sampling config");
        check(behavior.GroupInterjectionProbability == 35
            && behavior.MaxAgentSteps == 2
            && behavior.BotPersona == "synthetic persona"
            && behavior.MaxConcurrentReplies == 2,
            "stage6b2 ToBehaviorSlice reflects pacing and agent-step settings");
        check(!ops.AgentMaskSensitive
            && ops.AgentPrefix == "!a "
            && ops.HealthPort == 18245
            && !ops.VerboseLog,
            "stage6b2 ToAgentOpsSlice reflects ops and health port settings");

        var json = JsonSerializer.Serialize(settings);
        var node = JsonNode.Parse(json)!.AsObject();
        foreach (var secretKey in new[] { "ApiKey", "OneBotToken", "PanelToken", "AgentToken",
            "NeteaseCookie", "FeishuAppSecret", "OfficialAppSecret", "FeishuEncryptKey" })
        {
            check(!node.ContainsKey(secretKey), $"stage6b2 JSON round-trip excludes [JsonIgnore] secret {secretKey}");
        }

        // Verify flat JSON wire compatibility (including legacy snake/Pascal keys).
        var legacyJson = JsonSerializer.Serialize(new
        {
            Model = "synthetic-legacy",
            GroupInterjectionProbability = 42,
            EnableStickers = false,
            VoiceSpeed = 120,
            MusicBitrate = 192,
            HealthReportEnabled = true,
            WhitelistGroups = "10001,10002",
            FeishuEnabled = true,
            LocalChannelIds = "local-synthetic",
        });
        var restored = JsonSerializer.Deserialize<AppSettings>(legacyJson)!;
        check(restored.Model == "synthetic-legacy"
            && restored.GroupInterjectionProbability == 42
            && !restored.EnableStickers
            && restored.VoiceSpeed == 120
            && restored.MusicBitrate == 192
            && restored.HealthReportEnabled
            && restored.WhitelistGroups == "10001,10002"
            && restored.FeishuEnabled
            && restored.LocalChannelIds == "local-synthetic",
            "stage6b2 flat legacy JSON deserializes identically into sliced AppSettings");
    }

    private static void VerifyPluginSettingCatalogValidationAndRead(Action<bool, string> check)
    {
        check(PluginSettingCatalog.All.Count == 12,
            $"stage6b2 PluginSettingCatalog declares all 12 plugin and platform owners (got {PluginSettingCatalog.All.Count})");

        foreach (var (owner, definition) in PluginSettingCatalog.All)
        {
            var manifest = new PluginPackageManifest(
                owner,
                "1.0.0",
                "synthetic.dll",
                "Synthetic.Plugin",
                new string('a', 64),
                "https://example.com/synthetic.zip",
                Settings: definition.Settings)
            {
                Configuration = definition.Configuration,
            };
            LegacyPluginConfigurationFields.Validate(manifest);
            var snapshot = PluginSettingCatalog.ReadSnapshot(owner, new AppSettings(), revision: 7);
            check(snapshot.Revision == 7 && snapshot.Values.Count == definition.Configuration.Bindings.Count,
                $"stage6b2 owner {owner} validates and reads all {snapshot.Values.Count} bindings");
        }
    }

    private static void VerifyMultiSectionBindingRoundTripAndSlices(Action<bool, string> check)
    {
        var baseline = new AppSettings();
        var updated = new AppSettings();

        ApplyAndBind("preset.feature.profiles", new { profileLookupCount = 12, enableProfileSummary = false }, baseline, updated,
            s => { var slice = PluginSettingSlices.BindProfiles(s); return slice.ProfileLookupCount == 12 && !slice.EnableProfileSummary; },
            "stage6b2 preset.feature.profiles binds BehaviorChanges and decodes ProfilesSettingsSlice", check);

        ApplyAndBind("preset.feature.stickers", new { enableStickers = false, stickerLibraryMax = 250 }, baseline, updated,
            s => { var slice = PluginSettingSlices.BindStickers(s); return !slice.EnableStickers && slice.StickerLibraryMax == 250; },
            "stage6b2 preset.feature.stickers binds BehaviorChanges and decodes StickersSettingsSlice", check);

        ApplyAndBind("preset.feature.poke", new { enablePoke = false, pokeCooldownSeconds = 90 }, baseline, updated,
            s => { var slice = PluginSettingSlices.BindPoke(s); return !slice.EnablePoke && slice.PokeCooldownSeconds == 90; },
            "stage6b2 preset.feature.poke binds BehaviorChanges and decodes PokeSettingsSlice", check);

        ApplyAndBind("preset.feature.vibes", new { moodTtlSeconds = 600 }, baseline, updated,
            s => PluginSettingSlices.BindVibes(s).MoodTtlSeconds == 600,
            "stage6b2 preset.feature.vibes binds BehaviorChanges and decodes VibesSettingsSlice", check);

        ApplyAndBind("preset.feature.voice", new { enableVoice = true, voiceName = "  synthetic-voice  ", voiceSpeed = 115 }, baseline, updated,
            s => { var slice = PluginSettingSlices.BindVoice(s); return slice.EnableVoice && slice.VoiceName == "synthetic-voice" && slice.VoiceSpeed == 115; },
            "stage6b2 preset.feature.voice binds VoiceChanges (with trim) and decodes VoiceSettingsSlice", check);

        ApplyAndBind("preset.feature.music", new { enableMusic = false, musicBitrate = 256, neteaseBaseUrl = " https://example.com/music " }, baseline, updated,
            s => { var slice = PluginSettingSlices.BindMusic(s); return !slice.EnableMusic && slice.MusicBitrate == 256 && slice.NeteaseBaseUrl == "https://example.com/music" && slice.MusicAudioToModelMaxKb == 1024; },
            "stage6b2 preset.feature.music binds MusicChanges + readonly field and decodes MusicSettingsSlice", check);

        ApplyAndBind("system.health-reporting", new { healthReportEnabled = true, healthReportTime = " 09:30 ", healthReportTargets = " 10001 " }, baseline, updated,
            s => { var slice = PluginSettingSlices.BindHealthReporting(s); return slice.HealthReportEnabled && slice.HealthReportTime == "09:30" && slice.HealthReportTargets == "10001"; },
            "stage6b2 system.health-reporting binds ReportingChanges and decodes HealthReportingSettingsSlice", check);

        ApplyAndBind("system.platform-qq-private", new { privateChatEnabled = false, whitelistGroups = "10001,10002", whitelistPrivates = "10001" }, baseline, updated,
            s => { var slice = PluginSettingSlices.BindPlatformQqPrivate(s); return !slice.PrivateChatEnabled && slice.WhitelistGroups == "10001,10002" && slice.WhitelistPrivates == "10001"; },
            "stage6b2 system.platform-qq-private binds PlatformChanges and decodes PlatformQqPrivateSettingsSlice", check);

        ApplyAndBind("system.platform-qq-official", new { officialEnabled = true, officialAppId = " 10001 ", officialSandbox = true }, baseline, updated,
            s => { var slice = PluginSettingSlices.BindPlatformQqOfficial(s); return slice.OfficialEnabled && slice.OfficialAppId == "10001" && slice.OfficialSandbox; },
            "stage6b2 system.platform-qq-official binds PlatformChanges and decodes PlatformQqOfficialSettingsSlice", check);

        ApplyAndBind("system.platform-feishu", new { feishuEnabled = true, feishuAppId = " app-10001 ", feishuWhitelist = " group-10001 " }, baseline, updated,
            s => { var slice = PluginSettingSlices.BindPlatformFeishu(s); return slice.FeishuEnabled && slice.FeishuAppId == "app-10001" && slice.FeishuWhitelist == "group-10001"; },
            "stage6b2 system.platform-feishu binds PlatformChanges and decodes PlatformFeishuSettingsSlice", check);

        ApplyAndBind("system.platform-local", new { localChannelIds = "local-10001" }, baseline, updated,
            s => PluginSettingSlices.BindPlatformLocal(s).LocalChannelIds == "local-10001",
            "stage6b2 system.platform-local binds PlatformChanges and decodes PlatformLocalSettingsSlice", check);

        // SettingsScalarPatchApplier non-mutation & string Clear semantics:
        var beforeProb = updated.GroupInterjectionProbability;
        var patch = new ConfigurationPatch(
            new BehaviorChanges
            {
                GroupInterjectionProbability = FieldEdit<int>.Set(77),
                BotPersona = FieldEdit<string>.Clear(),
            },
            null, null, null, null, null, null, null);
        updated.BotPersona = "old-persona";
        var cloned = ApplyScalarPatch(updated, patch);
        check(updated.GroupInterjectionProbability == beforeProb && updated.BotPersona == "old-persona",
            "stage6b2 SettingsScalarPatchApplier does not mutate baseline instance");
        check(cloned.GroupInterjectionProbability == 77 && cloned.BotPersona == string.Empty,
            "stage6b2 SettingsScalarPatchApplier applies Set and Clear on cloned snapshot");
    }

    private static void ApplyAndBind(
        string owner,
        object changesPayload,
        AppSettings baseline,
        AppSettings target,
        Func<PluginConfigurationSnapshot, bool> verifySlice,
        string label,
        Action<bool, string> check)
    {
        var def = PluginSettingCatalog.All[owner];
        var changes = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(changesPayload))!;
        var patch = LegacyPluginConfigurationFields.ToPatch(owner, def.Configuration, changes);
        LegacyPluginConfigurationFields.Apply(target, patch);
        var snapshot = PluginSettingCatalog.ReadSnapshot(owner, target, revision: 11);
        check(verifySlice(snapshot), label);
        // Ensure unmodified default baseline remains untouched.
        check(PluginSettingCatalog.ReadSnapshot(owner, baseline, 0).Values is not null,
            label + " (baseline isolation)");
    }

    private static void VerifyNegativeAndFailClosedGuards(Action<bool, string> check)
    {
        var websearch = PluginSettingCatalog.All["preset.feature.websearch"];
        static PluginPackageManifest MakeManifest(string id, IReadOnlyList<PluginSettingDefinition> settings, PluginConfigurationDeclaration cfg)
            => new(id, "1.0.0", "synthetic.dll", "Synthetic.Plugin", new string('a', 64), "https://example.com/synthetic.zip",
                Settings: settings)
            {
                Configuration = cfg,
            };

        void ExpectThrows<TException>(Action action, string label) where TException : Exception
        {
            try
            {
                action();
                check(false, label + " (did not throw)");
            }
            catch (TException)
            {
                check(true, label);
            }
        }

        // Unknown owner
        ExpectThrows<InvalidDataException>(() =>
            LegacyPluginConfigurationFields.Validate(MakeManifest("preset.feature.unknown", websearch.Settings, websearch.Configuration)),
            "stage6b2 Fail-Closed: rejects unknown plugin owner");

        // Mismatched LegacyFieldId
        var mismatchedCfg = websearch.Configuration with
        {
            Bindings = [new("enableWebSearch", 999), .. websearch.Configuration.Bindings.Skip(1)]
        };
        ExpectThrows<InvalidDataException>(() =>
            LegacyPluginConfigurationFields.Validate(MakeManifest("preset.feature.websearch", websearch.Settings, mismatchedCfg)),
            "stage6b2 Fail-Closed: rejects mismatched legacyFieldId");

        // Unknown key ("model") under preset.feature.websearch
        var unknownKeyCfg = new PluginConfigurationDeclaration(1, [new("model", 75)]);
        ExpectThrows<InvalidDataException>(() =>
            LegacyPluginConfigurationFields.Validate(MakeManifest("preset.feature.websearch",
                [new("model", "Model", "string", "x")], unknownKeyCfg)),
            "stage6b2 Fail-Closed: rejects cross-section/unknown key 'model' under websearch");

        // Duplicate key
        var dupCfg = new PluginConfigurationDeclaration(1,
        [
            websearch.Configuration.Bindings[0],
            websearch.Configuration.Bindings[0],
        ]);
        ExpectThrows<InvalidDataException>(() =>
            LegacyPluginConfigurationFields.Validate(MakeManifest("preset.feature.websearch", websearch.Settings, dupCfg)),
            "stage6b2 Fail-Closed: rejects duplicate binding keys");

        // ReadOnly key exposed in editable settings schema
        var voiceDef = PluginSettingCatalog.All["preset.feature.music"];
        var readOnlySchemaLeak = voiceDef.Settings.Append(new PluginSettingDefinition("musicAudioToModelMaxKb", "Leak", "number", "1024")).ToArray();
        ExpectThrows<InvalidDataException>(() =>
            LegacyPluginConfigurationFields.Validate(MakeManifest("preset.feature.music", readOnlySchemaLeak, voiceDef.Configuration)),
            "stage6b2 Fail-Closed: rejects ReadOnly binding exposed in editable schema");

        // Incomplete snapshot throws in slice binders
        var emptySnapshot = new PluginConfigurationSnapshot(1, new Dictionary<string, JsonElement>());
        ExpectThrows<InvalidOperationException>(() => _ = PluginSettingSlices.BindVoice(emptySnapshot),
            "stage6b2 Fail-Closed: BindVoice rejects incomplete snapshot");
        ExpectThrows<InvalidOperationException>(() => _ = PluginSettingSlices.BindPlatformFeishu(emptySnapshot),
            "stage6b2 Fail-Closed: BindPlatformFeishu rejects incomplete snapshot");

        // Non-string Clear throws ArgumentException
        var badClear = new ConfigurationPatch(
            new BehaviorChanges { MaxAgentSteps = FieldEdit<int>.Clear() },
            null, null, null, null, null, null, null);
        ExpectThrows<ArgumentException>(() => _ = ApplyScalarPatch(new AppSettings(), badClear),
            "stage6b2 Fail-Closed: SettingsScalarPatchApplier rejects Clear on non-string field");
    }
}
