using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;
using BotAgent.Services.Platforms;
using BotAgent.Services.Qq;

namespace BotAgent.Adapters.Platforms;

/// <summary>Aggregated channel layer outputs built uniformly from <see cref="IPlatformDriverContribution" /> instances.</summary>
public sealed record PlatformHostBuildResult(
    IReadOnlyList<IPlatformDriverBinding> Bindings,
    IReadOnlyList<IChatChannelSource> LegacySources,
    IPlatformRegistry Registry,
    PlatformDriverOperations Operations);

/// <summary>
/// Declarative host driver assembler iterating <see cref="IPlatformDriverContribution" /> contributions
/// without concrete platform branching in <c>CompositionRoot</c>.
/// </summary>
public static class PlatformDriverHostBuilder
{
    public static PlatformHostBuildResult Build(
        IEnumerable<IPlatformDriverContribution> contributions,
        IServiceProvider hostServices,
        Func<string, IPlatformDriverContribution?>? contributionResolver = null,
        Func<bool>? isPluginRuntimeStarted = null,
        Action<string, string>? log = null,
        Func<IPlatformMessenger, IPlatformMessenger>? wrapMessenger = null)
    {
        ArgumentNullException.ThrowIfNull(contributions);
        ArgumentNullException.ThrowIfNull(hostServices);

        var sink = new DriverRegistrationSink();
        var scopedServices = new ScopedDriverServices(hostServices, sink);
        var adapters = new List<IPlatformAdapter>();
        var messengers = new List<IPlatformMessenger>();
        var legacySources = new List<IChatChannelSource>();
        var registrations = new List<PlatformDriverRegistration>();

        foreach (var contribution in contributions)
        {
            if (contribution is null) continue;
            var instances = contribution.ResolveInstances(scopedServices);
            foreach (var spec in instances)
            {
                if (!spec.Enabled) continue;
                if (!spec.CredentialsConfigured && string.Equals(spec.DisabledReason, "credential_missing", StringComparison.Ordinal))
                {
                    if (PlatformId.Normalize(spec.PlatformId) == PlatformId.QqOfficial)
                        log?.Invoke("Channel", "官方通道开关是开的，但 appid/secret 没配齐 → 这次只跑私域通道");
                    else if (PlatformId.Normalize(spec.PlatformId) == PlatformId.Feishu)
                        log?.Invoke("Channel", "飞书通道开关是开的，但 appid 没配齐 → 这次不启用飞书通道");
                    continue;
                }

                _ = contribution.TryCreateDriver(spec, scopedServices);
            }
        }

        foreach (var binding in sink.Bindings)
        {
            adapters.Add(binding.Adapter);
            messengers.Add(wrapMessenger is not null ? wrapMessenger(binding.Messenger) : binding.Messenger);
            if (binding.LegacySource is { } legacy) legacySources.Add(legacy);
            registrations.Add(new PlatformDriverRegistration(
                binding.Adapter,
                binding.StartAsync,
                binding.StopAsync,
                initiallyRunning: false));
        }

        var registry = new PlatformRegistry(adapters, messengers);
        var operations = new PlatformDriverOperations(registrations, contributionResolver, isPluginRuntimeStarted);
        return new PlatformHostBuildResult(sink.Bindings, legacySources, registry, operations);
    }

    /// <summary>Creates host-side fallback contributions backed by <see cref="IPlatformRuntimeFactory" /> prior to plugin startup.</summary>
    public static IReadOnlyList<IPlatformDriverContribution> CreateBuiltInContributions() =>
    [
        new BuiltInDriverContribution(
            new PlatformDriverDescriptor(PlatformId.QqPrivate, "QQ 私域（OneBot）", true, true, true, true, true),
            requireCredentials: false),
        new BuiltInDriverContribution(
            new PlatformDriverDescriptor(PlatformId.QqOfficial, "QQ 官方开放平台", true, true, true, true, true),
            requireCredentials: true),
        new BuiltInDriverContribution(
            new PlatformDriverDescriptor(PlatformId.Feishu, "飞书", true, true, true, false, true),
            requireCredentials: true),
        new BuiltInDriverContribution(
            new PlatformDriverDescriptor(PlatformId.Local, "本地通道", true, true, false, false, true),
            requireCredentials: false),
    ];

    private sealed class DriverRegistrationSink : IPlatformDriverRegistrationSink
    {
        public List<IPlatformDriverBinding> Bindings { get; } = [];

        public void Register(IPlatformDriverHandle handle)
        {
            if (handle is IPlatformDriverBinding binding) Bindings.Add(binding);
        }
    }

    private sealed class ScopedDriverServices(IServiceProvider inner, IPlatformDriverRegistrationSink sink) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(IPlatformDriverRegistrationSink) ? sink : inner.GetService(serviceType);
    }

    private sealed class BuiltInDriverContribution(
        PlatformDriverDescriptor descriptor,
        bool requireCredentials) : IPlatformDriverContribution
    {
        public PlatformDriverDescriptor Descriptor => descriptor;
        public bool RequiresExclusiveConnection => descriptor.ExclusiveConnection;
        public bool SupportsMultiInstance => true;

        public bool AllowsTarget(string nativeTargetId, IReadOnlySet<string> allowlist)
            => !string.IsNullOrWhiteSpace(nativeTargetId) && allowlist is not null
                && (descriptor.PlatformId != PlatformId.Local || allowlist.Count > 0)
                && allowlist.Contains(nativeTargetId.Trim());

        public PlatformDriverInstanceSpec[] ResolveInstances(IServiceProvider hostServices)
        {
            var config = hostServices.GetService(typeof(IPlatformDriverConfigSource)) as IPlatformDriverConfigSource;
            return config?.ResolveInstances(descriptor.PlatformId).ToArray() ?? Array.Empty<PlatformDriverInstanceSpec>();
        }

        public bool TryCreateDriver(PlatformDriverInstanceSpec instance, IServiceProvider hostServices)
        {
            if (instance is null || !instance.Enabled) return false;
            if (requireCredentials && !instance.CredentialsConfigured) return false;
            var factory = hostServices.GetService(typeof(IPlatformRuntimeFactory)) as IPlatformRuntimeFactory;
            var sink = hostServices.GetService(typeof(IPlatformDriverRegistrationSink)) as IPlatformDriverRegistrationSink;
            var binding = factory?.CreateBinding(instance);
            if (binding is null || sink is null) return false;
            sink.Register(binding);
            return true;
        }
    }
}
