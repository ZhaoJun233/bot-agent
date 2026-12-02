using System.Text.Json.Nodes;
using BotAgent.Domain.Ports;
using BotAgent.Services;
using BotAgent.Services.Platforms;

namespace BotAgent.Adapters.Panel;

public sealed partial class WebUiServer
{
    private const int MaxFeishuWebhookBodyBytes = 1_048_576;
    private static readonly (string PlatformId, string AccountScope, string DisplayName, string Tag, Domain.Platforms.PlatformCapabilities Capabilities)[] StandardPlatforms =
    [
        (Domain.Platforms.PlatformId.QqPrivate, Domain.Platforms.AccountScope.Legacy, "QQ私域", "私域", Domain.Platforms.PlatformCapabilities.QqOneBot),
        (Domain.Platforms.PlatformId.QqOfficial, Domain.Platforms.AccountScope.Legacy, "QQ官方", "官方", Domain.Platforms.PlatformCapabilities.QqOfficial),
        (Domain.Platforms.PlatformId.Feishu, Domain.Platforms.AccountScope.Default, "飞书", "飞书", Domain.Platforms.PlatformCapabilities.Feishu),
        (Domain.Platforms.PlatformId.Local, Domain.Platforms.AccountScope.Legacy, "本地通道", "本地", Domain.Platforms.PlatformCapabilities.Local),
    ];

    private void MountPlatformWebhooks()
    {
        if (_platformRegistry is null) return;
        foreach (var adapter in _platformRegistry.Adapters)
        {
            var webhook = adapter.GetCapability<IPlatformWebhookHandler>();
            if (webhook is null || string.IsNullOrWhiteSpace(webhook.RoutePath)) continue;
            var context = adapter.Context;
            _webhooks.RegisterWebhook(new PlatformWebhookRegistration(
                webhook.PlatformId,
                webhook.RoutePath,
                webhook,
                IsEnabled: () => ResolvePlatformWebhookEnabled(context),
                MaxBodyBytes: MaxFeishuWebhookBodyBytes,
                MaxConcurrency: 16,
                BodyReadTimeout: TimeSpan.FromSeconds(30)));
        }
    }

    private async Task HandlePlatformsAsync(IInboundHttpContext context)
    {
        var rawSnapshots = _platformRegistry?.GetSnapshots() ?? Array.Empty<Domain.Ports.PlatformStatusSnapshot>();
        var policies = _platformPolicies ?? new PlatformPolicyResolver(_box, _platformRegistry);
        var settings = _box.Current;
        // Keep every real instance; an account display row is never an authenticated source.
        var allSnapshots = rawSnapshots.ToList();
        foreach (var std in StandardPlatforms)
        {
            if (rawSnapshots.Any(live => Domain.Platforms.PlatformId.Normalize(live.PlatformId) == std.PlatformId
                && live.AccountScope == std.AccountScope)) continue;
            allSnapshots.Add(new Domain.Ports.PlatformStatusSnapshot(std.PlatformId, std.AccountScope,
                std.DisplayName, std.Tag, false, false, std.Capabilities, null));
        }
        var instanceCounts = rawSnapshots.GroupBy(snapshot => (Domain.Platforms.PlatformId.Normalize(snapshot.PlatformId),
            snapshot.AccountScope, snapshot.InstanceId)).ToDictionary(group => group.Key, group => group.Count());

        var arr = new JsonArray();
        foreach (var s in allSnapshots)
        {
            var loaded = rawSnapshots.Contains(s);
            var contextKey = (Domain.Platforms.PlatformId.Normalize(s.PlatformId), s.AccountScope, s.InstanceId);
            var exact = loaded && instanceCounts.GetValueOrDefault(contextKey) == 1;
            var actual = new Domain.Platforms.PlatformContext(s.PlatformId, s.AccountScope, s.InstanceId);
            var policy = exact ? policies.Resolve(actual) : null;
            var accountView = PlatformSwitchSettings.Read(settings, s.PlatformId, s.AccountScope);
            var configuredChat = exact ? settings.RuntimePlatformPolicies.HasValue
                ? PlatformSwitchSettings.ResolvePolicyRules(settings, actual,
                    System.Collections.Immutable.ImmutableArray<Domain.Configuration.ActionId>.Empty).ChatEnabled == Domain.Configuration.ToggleRule.Enabled
                : accountView.ChatEnabled : !loaded && accountView.ChatEnabled;
            var enabled = exact ? policy!.Enabled : !loaded && accountView.Enabled;
            arr.Add(new JsonObject
            {
                ["platformId"] = s.PlatformId,
                ["accountScope"] = s.AccountScope,
                ["instanceId"] = s.InstanceId,
                ["displayName"] = s.DisplayName,
                ["tag"] = s.Tag,
                ["enabled"] = enabled,
                ["effectiveEnabled"] = enabled,
                ["configuredChatEnabled"] = configuredChat,
                ["chatEnabled"] = enabled && configuredChat,
                ["connected"] = exact && s.Connected,
                ["restartRequired"] = enabled && !loaded,
                ["lastErrorCode"] = s.LastErrorCode,
                ["reasons"] = policy is not null
                    ? new JsonArray(policy.Reasons.Select(r => (JsonNode?)JsonValue.Create(r)).ToArray())
                    : new JsonArray(JsonValue.Create(loaded ? "ambiguous_platform_instance" : "platform_unregistered")),
                ["capabilities"] = new JsonObject
                {
                    ["supportsText"] = s.Capabilities.SupportsText,
                    ["supportsImage"] = s.Capabilities.SupportsImage,
                    ["supportsVoice"] = s.Capabilities.SupportsVoice,
                    ["supportsQuote"] = s.Capabilities.SupportsQuote,
                    ["supportsRecall"] = s.Capabilities.SupportsRecall,
                    ["supportsGroup"] = s.Capabilities.SupportsGroup,
                    ["supportsDirect"] = s.Capabilities.SupportsDirect,
                    ["supportsThread"] = s.Capabilities.SupportsThread,
                    ["supportsStickers"] = s.Capabilities.SupportsStickers,
                    ["supportsMusic"] = s.Capabilities.SupportsMusic,
                    ["supportsPoke"] = s.Capabilities.SupportsPoke,
                },
            });
        }

        var feishuAdapter = FindAdapter(Domain.Platforms.PlatformId.Feishu);
        var feishuConfig = feishuAdapter?.GetCapability<IPlatformDriverConfigurationState>();
        var feishuLoaded = feishuAdapter is not null;
        var feishuEnabled = ResolveFeishuPolicyEnabled(settings);
        var feishuConfigured = feishuConfig?.IsConfigured
            ?? (!string.IsNullOrWhiteSpace(_box.Current.FeishuAppId)
                && !string.IsNullOrWhiteSpace(_box.Current.FeishuAppSecret)
                && (!string.IsNullOrWhiteSpace(_box.Current.FeishuEncryptKey)
                    || !string.IsNullOrWhiteSpace(_box.Current.FeishuVerificationToken)));
        var feishuRestartRequired = feishuEnabled != feishuLoaded;
        var feishuObj = new JsonObject
        {
            ["enabled"] = feishuEnabled,
            ["configured"] = feishuConfigured,
            ["loaded"] = feishuLoaded,
            ["effectiveEnabled"] = feishuEnabled && feishuLoaded,
            ["restartRequired"] = feishuRestartRequired,
            ["connected"] = feishuAdapter?.IsConnected ?? false,
            ["outboxCount"] = 0,
        };

        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["platforms"] = arr,
            ["feishu"] = feishuObj,
        });
    }

    private bool ResolvePlatformWebhookEnabled(Domain.Platforms.PlatformContext context)
    {
        var settings = _box.Current;
        if (settings.RuntimePlatformPolicies.HasValue)
        {
            var rules = PlatformSwitchSettings.ResolvePolicyRules(
                settings,
                context,
                System.Collections.Immutable.ImmutableArray<Domain.Configuration.ActionId>.Empty);
            return rules.Enabled == Domain.Configuration.ToggleRule.Enabled;
        }

        return PlatformSwitchSettings.Read(settings, context.PlatformId, context.AccountScope).Enabled;
    }

    private static bool ResolveFeishuPolicyEnabled(AppSettings settings)
    {
        if (settings.RuntimePlatformPolicies.HasValue)
        {
            var rules = PlatformSwitchSettings.ResolvePolicyRules(
                settings,
                new Domain.Configuration.PolicyTarget.Instance(
                    new Domain.Configuration.DriverKey(
                        Domain.Platforms.PlatformId.Feishu,
                        Domain.Platforms.AccountScope.Default,
                        "feishu-main")),
                System.Collections.Immutable.ImmutableArray<Domain.Configuration.ActionId>.Empty);
            return rules.Enabled == Domain.Configuration.ToggleRule.Enabled;
        }

        return PlatformSwitchSettings.Read(
            settings,
            Domain.Platforms.PlatformId.Feishu,
            Domain.Platforms.AccountScope.Default).Enabled;
    }
}
