using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BotAgent.Adapters.Official;
using BotAgent.Adapters.Persistence;
using BotAgent.Adapters.Platforms.Feishu;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Qq;
using BotAgent.Platforms;
using BotAgent.Platforms.Net;
using BotAgent.Services.Local;
using BotAgent.Services.Official;
using BotAgent.Services.OneBot;
using BotAgent.Services.Platforms;
using BotAgent.Services.Qq;
using BotAgent.Services.Resilience;

namespace BotAgent.Adapters.Platforms;

/// <summary>Concrete host runtime binding holding a constructed platform adapter and its capability ports.</summary>
public sealed class PlatformDriverBinding : IPlatformDriverBinding
{
    private readonly Func<CancellationToken, Task> _startAsync;
    private readonly Func<CancellationToken, Task> _stopAsync;
    private readonly Func<bool> _identityMatchesCurrent;
    private int _disposed;

    public PlatformDriverBinding(
        IPlatformAdapter adapter,
        IPlatformMessenger messenger,
        IChatChannelSource? legacySource,
        IPlatformSelfIdentityProvider? selfIdentity,
        IPlatformDiagnosticsProvider? diagnostics,
        IPlatformDriverConfigurationState? configState,
        IPlatformWebhookHandler? webhook,
        ILocalPlatformIngress? localIngress,
        IPlatformMediaResolver? mediaResolver,
        IPlatformProfileSubjectResolver? profileSubjects,
        IPlatformSettingsSync? settingsSync,
        Func<CancellationToken, Task<bool>>? testConnection,
        Func<CancellationToken, Task> startAsync,
        Func<CancellationToken, Task> stopAsync,
        Func<bool>? identityMatchesCurrent = null)
    {
        Adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        Messenger = messenger ?? throw new ArgumentNullException(nameof(messenger));
        LegacySource = legacySource;
        SelfIdentity = selfIdentity;
        Diagnostics = diagnostics;
        ConfigState = configState;
        Webhook = webhook;
        LocalIngress = localIngress;
        MediaResolver = mediaResolver;
        ProfileSubjects = profileSubjects;
        SettingsSync = settingsSync;
        TestConnection = testConnection;
        _startAsync = startAsync ?? throw new ArgumentNullException(nameof(startAsync));
        _stopAsync = stopAsync ?? throw new ArgumentNullException(nameof(stopAsync));
        _identityMatchesCurrent = identityMatchesCurrent ?? (() => true);
    }

    public string PlatformId => Adapter.Context.PlatformId;
    public string AccountScope => Adapter.Context.AccountScope;
    public string InstanceId => Adapter.Context.InstanceId;
    public string DisplayName => Adapter.DisplayName;
    public string Tag => Adapter.Tag;
    public bool IsConnected => Adapter.IsConnected;
    public string? LastErrorCode => Adapter.LastErrorCode;

    public IPlatformAdapter Adapter { get; }
    public IPlatformMessenger Messenger { get; }
    public IChatChannelSource? LegacySource { get; }
    public IPlatformSelfIdentityProvider? SelfIdentity { get; }
    public IPlatformDiagnosticsProvider? Diagnostics { get; }
    public IPlatformDriverConfigurationState? ConfigState { get; }
    public IPlatformWebhookHandler? Webhook { get; }
    public ILocalPlatformIngress? LocalIngress { get; }
    public IPlatformMediaResolver? MediaResolver { get; }
    public IPlatformProfileSubjectResolver? ProfileSubjects { get; }
    public IPlatformSettingsSync? SettingsSync { get; }
    public Func<CancellationToken, Task<bool>>? TestConnection { get; }

    public bool IdentityMatchesCurrent() => _identityMatchesCurrent();

    public Task StartAsync(CancellationToken ct = default) => _startAsync(ct);

    public Task StopAsync(CancellationToken ct = default) => _stopAsync(ct);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _stopAsync(CancellationToken.None).ConfigureAwait(false);
        (LegacySource as IDisposable)?.Dispose();
        (Adapter as IDisposable)?.Dispose();
    }
}

/// <summary>Config resolution and multi-instance runtime factory for built-in platform drivers.</summary>
public sealed class PlatformRuntimeFactory : IPlatformDriverConfigSource, IPlatformRuntimeFactory
{
    private readonly PlatformOptions _startupSettings;
    private readonly IPlatformSettingsBox _settingsBox;
    private readonly ProtocolRiskBackoff? _riskBackoff;
    private readonly IWebhookDedupStore? _inboundDedup;
    private readonly Func<string, IPlatformHttpFetcher> _createHttp;
    private readonly Func<string, IOfficialDeliverySnapshot> _createOfficialSnapshot;
    private readonly Func<PlatformOptions, IEnumerable<string>> _parseActions;
    private readonly Func<string, IReadOnlyDictionary<string, JsonElement>?> _readPluginSettings;
    private readonly Action<string, string> _log;
    private readonly string _dataDir;

    public PlatformRuntimeFactory(
        PlatformOptions startupSettings,
        IPlatformSettingsBox settingsBox,
        ProtocolRiskBackoff? riskBackoff,
        IWebhookDedupStore? inboundDedup,
        Func<string, IPlatformHttpFetcher> createHttp,
        Func<string, IOfficialDeliverySnapshot> createOfficialSnapshot,
        Func<PlatformOptions, IEnumerable<string>> parseActions,
        Func<string, IReadOnlyDictionary<string, JsonElement>?> readPluginSettings,
        Action<string, string> log,
        string dataDir)
    {
        _startupSettings = startupSettings ?? throw new ArgumentNullException(nameof(startupSettings));
        _settingsBox = settingsBox ?? throw new ArgumentNullException(nameof(settingsBox));
        _riskBackoff = riskBackoff;
        _inboundDedup = inboundDedup;
        _createHttp = createHttp ?? throw new ArgumentNullException(nameof(createHttp));
        _createOfficialSnapshot = createOfficialSnapshot ?? throw new ArgumentNullException(nameof(createOfficialSnapshot));
        _parseActions = parseActions ?? throw new ArgumentNullException(nameof(parseActions));
        _readPluginSettings = readPluginSettings ?? throw new ArgumentNullException(nameof(readPluginSettings));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _dataDir = dataDir ?? string.Empty;
    }

    public IReadOnlyList<PlatformDriverInstanceSpec> ResolveInstances(string platformId)
    {
        var normalized = PlatformId.Normalize(platformId);
        var settings = _startupSettings;
        var declared = settings.DeclaredPlatformDrivers
            .Where(key => PlatformId.Normalize(key.PlatformId) == normalized)
            .ToArray();
        if (declared.Length == 0)
        {
            declared = normalized == PlatformId.Feishu
                ? [new DriverKey(normalized, AccountScope.Default, "feishu-main")]
                : [new DriverKey(normalized, AccountScope.Legacy, string.Empty)];
        }

        var result = new List<PlatformDriverInstanceSpec>(declared.Length);
        foreach (var key in declared)
        {
            result.Add(ResolveSingleInstance(normalized, key, settings));
        }
        return result;
    }

    private PlatformDriverInstanceSpec ResolveSingleInstance(string normalized, DriverKey key, PlatformOptions settings)
    {
        var actions = _parseActions(settings).Select(value => new ActionId(value)).ToImmutableArray();
        var (baseName, tag) = normalized switch
        {
            PlatformId.QqPrivate => ("QQ私域", "私域"),
            PlatformId.QqOfficial => ("QQ官方", "官方"),
            PlatformId.Feishu => ("飞书", "飞书"),
            PlatformId.Local => ("本地通道", "本地"),
            _ => (normalized, normalized)
        };
        var displayName = string.IsNullOrEmpty(key.InstanceId)
            || (normalized == PlatformId.Feishu && string.Equals(key.InstanceId, "feishu-main", StringComparison.Ordinal))
            ? baseName
            : $"{baseName} ({key.InstanceId})";

        switch (normalized)
        {
            case PlatformId.QqPrivate:
                return new PlatformDriverInstanceSpec(normalized, key.AccountScope, key.InstanceId, displayName, tag,
                    Enabled: true, CredentialsConfigured: !string.IsNullOrWhiteSpace(settings.OneBotToken));

            case PlatformId.QqOfficial:
            {
                var enabled = settings.RuntimePlatformPolicies.HasValue
                    ? PlatformSwitchSettings.ResolvePolicyRules(settings, new PolicyTarget.Instance(key), ImmutableArray<ActionId>.Empty).Enabled == ToggleRule.Enabled
                    : PlatformSwitchSettings.Read(settings, PlatformId.QqOfficial, key.AccountScope).Enabled;
                var creds = !string.IsNullOrWhiteSpace(settings.OfficialAppId) && !string.IsNullOrWhiteSpace(settings.OfficialAppSecret);
                return new PlatformDriverInstanceSpec(normalized, key.AccountScope, key.InstanceId, displayName, tag,
                    enabled, creds, enabled && !creds ? "credential_missing" : null);
            }

            case PlatformId.Feishu:
            {
                var enabled = settings.RuntimePlatformPolicies.HasValue
                    ? PlatformSwitchSettings.ResolvePolicyRules(settings, new PolicyTarget.Instance(key), ImmutableArray<ActionId>.Empty).Enabled == ToggleRule.Enabled
                    : PlatformSwitchSettings.Read(settings, PlatformId.Feishu, key.AccountScope).Enabled;
                var creds = !string.IsNullOrWhiteSpace(settings.FeishuAppId);
                return new PlatformDriverInstanceSpec(normalized, key.AccountScope, key.InstanceId, displayName, tag,
                    enabled, creds, enabled && !creds ? "credential_missing" : null);
            }

            case PlatformId.Local:
            {
                var enabled = settings.RuntimePlatformPolicies.HasValue
                    ? PlatformSwitchSettings.ResolvePolicyRules(settings, new PolicyTarget.Instance(key), actions).Enabled == ToggleRule.Enabled
                    : PlatformSwitchSettings.Read(settings, PlatformId.Local, key.AccountScope).Enabled
                        && !string.IsNullOrWhiteSpace(settings.LocalChannelIds);
                return new PlatformDriverInstanceSpec(normalized, key.AccountScope, key.InstanceId, displayName, tag,
                    enabled, CredentialsConfigured: true);
            }

            default:
                return new PlatformDriverInstanceSpec(normalized, key.AccountScope, key.InstanceId, displayName, tag,
                    Enabled: false, CredentialsConfigured: false, DisabledReason: "unsupported_platform");
        }
    }

    public IPlatformDriverBinding? CreateBinding(PlatformDriverInstanceSpec instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var normalized = PlatformId.Normalize(instance.PlatformId);
        if (!instance.Enabled) return null;

        return normalized switch
        {
            PlatformId.QqPrivate => CreateQqPrivateBinding(instance),
            PlatformId.QqOfficial => instance.CredentialsConfigured ? CreateQqOfficialBinding(instance) : null,
            PlatformId.Feishu => instance.CredentialsConfigured ? CreateFeishuBinding(instance) : null,
            PlatformId.Local => CreateLocalBinding(instance),
            _ => null
        };
    }

    private PlatformDriverBinding CreateQqPrivateBinding(PlatformDriverInstanceSpec instance)
    {
        var gateway = new OneBotGateway(_settingsBox, _riskBackoff)
        {
            SelfIdHint = _startupSettings.UinOrZero
        };
        var context = new PlatformContext(PlatformId.QqPrivate, instance.AccountScope, instance.InstanceId);
        var adapter = new ChannelSourcePlatformAdapter(
            gateway, context, PlatformCapabilities.QqOneBot, instance.DisplayName, instance.Tag);
        return new PlatformDriverBinding(
            adapter, adapter, gateway, gateway, gateway, gateway,
            webhook: null, localIngress: null, mediaResolver: null, profileSubjects: null, settingsSync: null, testConnection: null,
            startAsync: gateway.StartAsync,
            stopAsync: gateway.StopAsync,
            identityMatchesCurrent: () => IdentityMatches(_startupSettings, _settingsBox.Current, PlatformId.QqPrivate));
    }

    private PlatformDriverBinding CreateQqOfficialBinding(PlatformDriverInstanceSpec instance)
    {
        var appId = _startupSettings.OfficialAppId;
        var officialHttp = _createHttp("official");
        var official = new OfficialBotGateway(
            _settingsBox,
            officialHttp,
            () => new OfficialIdentityMap(Path.Combine(_dataDir, "official-ids.json")),
            msg => _log("Official", msg),
            () => new OfficialDeliveryLedger(
                _createOfficialSnapshot(Path.Combine(_dataDir, "official-delivery",
                    Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(appId))) + ".json")),
                appId))
            .BindPluginSettings(() => _readPluginSettings("system.platform-qq-official"));
        _log("Channel", $"官方通道已启用（appid={appId}，{(_startupSettings.OfficialSandbox ? "沙箱" : "正式")}环境，与私域通道隔离）");
        if (_startupSettings.OfficialSandbox)
        {
            _log("Channel", "⚠ 官方通道跑在**沙箱环境**：只能收到开放平台「沙箱配置」里那些沙箱群/沙箱单聊的事件；"
                + "正式群里 @ 机器人不会被推送，日志里也不会有任何行。要在正式群用，取消面板「用沙箱环境」并重启。");
        }
        var context = new PlatformContext(PlatformId.QqOfficial, instance.AccountScope, instance.InstanceId);
        var adapter = new ChannelSourcePlatformAdapter(
            official, context, PlatformCapabilities.QqOfficial, instance.DisplayName, instance.Tag);
        return new PlatformDriverBinding(
            adapter, adapter, official, selfIdentity: null, diagnostics: null, configState: official,
            webhook: null, localIngress: null, mediaResolver: null, profileSubjects: official, settingsSync: official, testConnection: null,
            startAsync: official.StartAsync,
            stopAsync: official.StopAsync,
            identityMatchesCurrent: () => IdentityMatches(_startupSettings, _settingsBox.Current, PlatformId.QqOfficial));
    }

    private PlatformDriverBinding CreateFeishuBinding(PlatformDriverInstanceSpec instance)
    {
        var feishuHttp = _createHttp("feishu");
        var context = new PlatformContext(PlatformId.Feishu, instance.AccountScope, instance.InstanceId);
        var feishu = new FeishuBotGateway(
            _settingsBox,
            feishuHttp,
            msg => _log("Feishu", msg),
            ids: new FeishuIdMap(Path.Combine(_dataDir, "feishu-ids-v2.json")),
            dedupStore: _inboundDedup,
            readPluginSettings: () => _readPluginSettings("system.platform-feishu"),
            context: context);
        _log("Channel", $"飞书通道已启用（appid={_startupSettings.FeishuAppId}，mode={(feishu.IsLongConnectionMode ? "long_connection" : "webhook")}）");
        return new PlatformDriverBinding(
            feishu, feishu, feishu, selfIdentity: null, diagnostics: null, configState: feishu,
            webhook: feishu, localIngress: null, mediaResolver: feishu, profileSubjects: feishu, settingsSync: feishu, testConnection: null,
            startAsync: feishu.StartAsync,
            stopAsync: feishu.StopAsync,
            identityMatchesCurrent: () => IdentityMatches(_startupSettings, _settingsBox.Current, PlatformId.Feishu));
    }

    private PlatformDriverBinding CreateLocalBinding(PlatformDriverInstanceSpec instance)
    {
        var local = new LocalChannelSource(msg => _log("Local", msg));
        var context = new PlatformContext(PlatformId.Local, instance.AccountScope, instance.InstanceId);
        var adapter = new ChannelSourcePlatformAdapter(
            local, context, PlatformCapabilities.Local, instance.DisplayName, instance.Tag);
        _log("Channel", "本地通道已启用（名单非空；入口：面板 POST /zba/v1/ops/local/message，与另两条上行隔离）");
        return new PlatformDriverBinding(
            adapter, adapter, local, selfIdentity: null, diagnostics: null, configState: local,
            webhook: null, localIngress: local, mediaResolver: null, profileSubjects: null, settingsSync: null, testConnection: null,
            startAsync: local.StartAsync,
            stopAsync: local.StopAsync,
            identityMatchesCurrent: () => true);
    }

    public static bool IdentityMatches(PlatformOptions startup, PlatformOptions current, string platform)
        => PlatformId.Normalize(platform) switch
        {
            PlatformId.QqPrivate => startup.NormalizedUin == current.NormalizedUin
                && startup.OneBotProtocol == current.OneBotProtocol && startup.OneBotAddress == current.OneBotAddress
                && startup.OneBotToken == current.OneBotToken,
            PlatformId.QqOfficial => !string.IsNullOrWhiteSpace(startup.OfficialAppId)
                && !string.IsNullOrWhiteSpace(startup.OfficialAppSecret)
                && startup.OfficialAppId == current.OfficialAppId && startup.OfficialAppSecret == current.OfficialAppSecret
                && startup.OfficialSandbox == current.OfficialSandbox
                && startup.OfficialApiBase == current.OfficialApiBase && startup.OfficialTokenUrl == current.OfficialTokenUrl,
            PlatformId.Feishu => !string.IsNullOrWhiteSpace(startup.FeishuAppId)
                && startup.FeishuAppId == current.FeishuAppId && startup.FeishuAppSecret == current.FeishuAppSecret
                && startup.FeishuApiBase == current.FeishuApiBase
                && startup.FeishuEncryptKey == current.FeishuEncryptKey && startup.FeishuVerificationToken == current.FeishuVerificationToken,
            PlatformId.Local => true,
            _ => false
        };
}
