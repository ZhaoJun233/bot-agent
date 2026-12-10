extern alias StorageModule;

using System.Collections.Immutable;
using BotAgent.Adapters.Persistence;
using BotAgent.Adapters.Platforms;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Model;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;
using BotAgent.Engine.Platforms;
using BotAgent.Services;
using BotAgent.Services.Agent;
using BotAgent.Services.Conversations;
using BotAgent.Services.Ops;
using BotAgent.Services.Panel;
using BotAgent.Services.Platforms;
using BotAgent.Services.Plugins;
using BotAgent.Services.Qq;
using BotAgent.Services.Resilience;
using BotAgent.Services.Settings;
using ConfigurationModule = StorageModule::BotAgent.Storage;

namespace BotAgent.Host;

internal static partial class CompositionRoot
{
    private static readonly string[] BuiltInPlatformPackageIds =
    [
        "system.platform-qq-private",
        "system.platform-qq-official",
        "system.platform-feishu",
        "system.platform-local",
    ];

    private static (ConversationRegistry Registry, OwnMessageLedger OwnLedger, MoodStore Mood, ThrottledLog Throttled)
        BuildConversationState(ConversationStore store, SettingsBox settingsBox, IChatChannelSource source,
            WhitelistGate whitelist, PanelNotifier ui)
    {
        var registry = new ConversationRegistry(store, settingsBox, source, whitelist.AllowsKey, ui.EmitLog);
        registry.Changed += ui.NotifyConversationsChanged;
        var ownLedger = new OwnMessageLedger(new OwnMessageStore(), ui.EmitLog);
        var mood = new MoodStore(() => settingsBox.Current.MoodTtlSeconds);
        mood.Load(AppPaths.RuntimeRoot);
        var throttled = new ThrottledLog(ui.EmitLog);
        return (registry, ownLedger, mood, throttled);
    }

    private static bool DriverCredentialConfigured(DriverKey key, AppSettings current, bool feishuLongConnection = false)
    {
        if (key.PlatformId == PlatformId.Local) return false;
        if (key.PlatformId == PlatformId.QqPrivate) return !string.IsNullOrWhiteSpace(current.OneBotToken);
        if (key.PlatformId == PlatformId.QqOfficial) return !string.IsNullOrWhiteSpace(current.OfficialAppSecret);
        if (key.PlatformId != PlatformId.Feishu) return false;
        using var connection = AppDatabase.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var metadata = ConfigurationSecretMetadata(connection, current, ImmutableArray<ConfigurationModule.SecretMutation>.Empty);
        var configured = metadata.Any(value => value.Slot == WritableSecretSlot.FeishuAppSecret && value.Configured)
            && (feishuLongConnection || metadata.Any(value => value.Slot is WritableSecretSlot.FeishuEncryptKey or WritableSecretSlot.FeishuVerificationToken && value.Configured));
        transaction.Commit();
        return configured;
    }

    private static ImmutableArray<BotAgent.Domain.Management.ManagedDescriptor> ManagedProviderDescriptors(
        IReadOnlyList<PersistedModelProvider> captured, AppSettings current)
    {
        using var connection = AppDatabase.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var items = ModelProviderStore.LoadAllInTransaction(connection).Select(provider =>
        {
            var runtime = captured.SingleOrDefault(item => item.Id == provider.Id);
            var binding = ModelProviderStore.ClassifyCredentialBinding(provider.SecretKeyRef);
            var configured = binding != CredentialBindingState.Unclassified
                && (provider.Protocol == ModelProtocol.Ollama
                    || binding != CredentialBindingState.Unconfigured
                        && !string.IsNullOrWhiteSpace(ResolveProviderSecretInTransaction(provider.SecretKeyRef, current, connection)));
            var restart = runtime is null || runtime.SecretKeyRef != provider.SecretKeyRef
                || runtime.IsEnabled != provider.IsEnabled || runtime.Priority != provider.Priority
                || runtime.Protocol != provider.Protocol || runtime.Options != provider.Options
                || provider.Id != "primary" && (runtime.BaseUrl != provider.BaseUrl || runtime.ModelName != provider.ModelName);
            return new BotAgent.Domain.Management.ManagedDescriptor(
                new BotAgent.Domain.Management.ManagedObjectKey.Provider(new(provider.Id)), "model-provider", provider.IsEnabled,
                runtime is null ? BotAgent.Domain.Management.ManagedRuntimeState.NotLoaded : BotAgent.Domain.Management.ManagedRuntimeState.Unknown,
                ImmutableArray.Create(new BotAgent.Domain.Management.ActionCapability(BotAgent.Domain.Management.ManagedAction.TestConnection,
                    configured, "provider_credential_required")),
                configured, restart ? "provider_restart_required" : null, "");
        }).ToImmutableArray();
        transaction.Commit();
        return items;
    }

    private sealed class ChannelBootstrapServices(
        IPlatformDriverConfigSource configSource,
        IPlatformRuntimeFactory factory) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(IPlatformDriverConfigSource) ? configSource
                : serviceType == typeof(IPlatformRuntimeFactory) ? factory
                : null;
    }

    /// <summary>
    /// ② 装配阶段二：通过 <see cref="IPlatformDriverContribution" /> 与 <see cref="PlatformDriverHostBuilder" />
    /// 统一装配平台驱动、多实例注册表与 4 层出站拦截链（零具体平台分支）。
    /// </summary>
    private static void AssembleChannels(Assembly a)
    {
        var runtimeFactory = new PlatformRuntimeFactory(
            a.Settings,
            a.Box,
            a.RiskBackoff,
            a.InboundDedup,
            name =>
            {
                var fetcher = new HttpFetcher(TimeSpan.FromSeconds(30), msg => FileLog.Write("Net", msg), name);
                a.OwnedTransports.Add(fetcher);
                return fetcher;
            },
            path => new OfficialDeliverySnapshotFile(path),
            options => QqActionCatalog.ParseAllowed(((AppSettings)options).AgentServerQqActions),
            pluginId => a.PluginRuntime.TryReadEffectiveValues(pluginId),
            FileLog.Write,
            AppPaths.DataDir);
        a.PlatformConfigSource = runtimeFactory;
        a.PlatformFactory = runtimeFactory;

        var loadedContributions = a.PluginRuntime.Registry.GetContributions<IPlatformDriverContribution>();
        var contributions = loadedContributions.Count > 0
            ? loadedContributions
            : PlatformDriverHostBuilder.CreateBuiltInContributions();

        var bootstrapServices = new ChannelBootstrapServices(runtimeFactory, runtimeFactory);
        var built = PlatformDriverHostBuilder.Build(
            contributions,
            bootstrapServices,
            platformId =>
            {
                var packageId = PlatformId.Normalize(platformId) switch
                {
                    PlatformId.QqPrivate => "system.platform-qq-private",
                    PlatformId.QqOfficial => "system.platform-qq-official",
                    PlatformId.Feishu => "system.platform-feishu",
                    PlatformId.Local => "system.platform-local",
                    _ => null
                };
                return packageId is not null && a.PluginRuntime.Registry.TryGetContribution<IPlatformDriverContribution>(packageId, out var contribution)
                    ? contribution
                    : null;
            },
            () => a.PluginRuntime.HasStarted,
            FileLog.Write,
            inner => PlatformMessengerPipeline.Wrap(
                inner,
                () => a.RiskBackoff,
                () => a.Audit,
                () => a.OwnLedger,
                () => a.Traces,
                AgentMask.Shorten,
                () => BotAgent.Adapters.Time.Clock.Now));

        var byContext = built.Bindings.ToDictionary(b => b.Adapter.Context);
        var router = new ChannelRouter(
            built.LegacySources,
            built.Registry,
            built.Operations,
            msg => FileLog.Write("Channel", msg),
            adapter => !byContext.TryGetValue(adapter.Context, out var binding) || binding.IdentityMatchesCurrent());

        a.PlatformBindings = built.Bindings;
        a.Source = router;
        a.EventBus = router;
        a.PlatformRegistry = built.Registry;
        a.DriverOperations = built.Operations;
        a.PlatformPolicies = new PlatformPolicyResolver(a.Box, built.Registry, options =>
            QqActionCatalog.ParseAllowed(((AppSettings)options).AgentServerQqActions)
                .Select(value => new ActionId(value)).ToImmutableArray());
    }
}
