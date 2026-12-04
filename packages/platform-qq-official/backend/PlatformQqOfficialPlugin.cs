using System.Reflection;
using BotAgent.Domain.Plugins;
using BotAgent.Domain.Ports;
using BotAgent.Services.Platforms;

namespace BotAgent.Packages.PlatformQqOfficial;

/// <summary>Exclusive-connection platform driver package for QQ Official Open Platform.</summary>
public sealed class PlatformQqOfficialPlugin : IBotPlugin, IPluginContributionSource, IPluginTwoPhaseLifecycle
{
    private QqOfficialDriver? _driver;

    public string Id => "system.platform-qq-official";
    public string Name => "QQ 官方开放平台";
    public string Version => typeof(PlatformQqOfficialPlugin).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+', 2)[0];
    public string Description => "QQ 开放平台官方机器人通道（独占网关连接、多实例工厂、冷采用 + 两阶段激活）。";
    public PluginCategory Category => PluginCategory.Management;
    public bool RequiresTwoPhaseActivation => true;

    public Task PrepareAsync(PluginContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _driver = new QqOfficialDriver(context.Services);
        return Task.CompletedTask;
    }

    public Task ActivateAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task InitializeAsync(PluginContext context, CancellationToken ct)
        => PrepareAsync(context, ct);

    public object? GetContribution(Type contract)
        => contract == typeof(IPlatformDriverContribution) ? _driver : null;

    public Task ShutdownAsync(CancellationToken ct)
    {
        _driver = null;
        return Task.CompletedTask;
    }

    private sealed class QqOfficialDriver(IServiceProvider? fallbackServices) : IPlatformDriverContribution
    {
        public PlatformDriverDescriptor Descriptor { get; } = new(
            "qq.official", "QQ 官方开放平台", ExclusiveConnection: true,
            SupportsText: true, SupportsImage: true, SupportsVoice: true, SupportsQuote: true);

        public bool RequiresExclusiveConnection => true;

        public bool SupportsMultiInstance => true;

        public bool AllowsTarget(string nativeTargetId, IReadOnlySet<string> allowlist)
            => !string.IsNullOrWhiteSpace(nativeTargetId) && allowlist is not null && allowlist.Contains(nativeTargetId.Trim());

        public PlatformDriverInstanceSpec[] ResolveInstances(IServiceProvider hostServices)
        {
            var services = hostServices ?? fallbackServices;
            var config = services?.GetService(typeof(IPlatformDriverConfigSource)) as IPlatformDriverConfigSource;
            return config?.ResolveInstances(Descriptor.PlatformId).ToArray() ?? Array.Empty<PlatformDriverInstanceSpec>();
        }

        public bool TryCreateDriver(PlatformDriverInstanceSpec instance, IServiceProvider hostServices)
        {
            if (instance is null || !instance.Enabled || !instance.CredentialsConfigured) return false;
            var services = hostServices ?? fallbackServices;
            var factory = services?.GetService(typeof(IPlatformRuntimeFactory)) as IPlatformRuntimeFactory;
            var sink = services?.GetService(typeof(IPlatformDriverRegistrationSink)) as IPlatformDriverRegistrationSink;
            var binding = factory?.CreateBinding(instance);
            if (binding is null || sink is null) return false;
            sink.Register(binding);
            return true;
        }
    }
}
