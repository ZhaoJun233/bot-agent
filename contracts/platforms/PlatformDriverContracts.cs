using BotAgent.Domain.Plugins;

namespace BotAgent.Services.Platforms;

/// <summary>Normalized platform capability &amp; exclusive-connection descriptor owned by platform driver packages.</summary>
public sealed record PlatformDriverDescriptor(
    string PlatformId,
    string DisplayName,
    bool ExclusiveConnection,
    bool SupportsText,
    bool SupportsImage,
    bool SupportsVoice,
    bool SupportsQuote);

/// <summary>Declarative platform driver instance specification resolved from host configuration and account policy.</summary>
public sealed record PlatformDriverInstanceSpec(
    string PlatformId,
    string AccountScope,
    string InstanceId,
    string DisplayName,
    string Tag,
    bool Enabled,
    bool CredentialsConfigured,
    string? DisabledReason = null);

/// <summary>Managed lifecycle handle owned by the host runtime when a driver package instantiates a driver binding.</summary>
public interface IPlatformDriverHandle : IAsyncDisposable
{
    string PlatformId { get; }

    string AccountScope { get; }

    string InstanceId { get; }

    string DisplayName { get; }

    string Tag { get; }

    bool IsConnected { get; }

    string? LastErrorCode { get; }

    Task StartAsync(CancellationToken ct = default);

    Task StopAsync(CancellationToken ct = default);
}

/// <summary>Host-scoped registration sink passed via <see cref="IServiceProvider" /> when building platform drivers.</summary>
public interface IPlatformDriverRegistrationSink
{
    void Register(IPlatformDriverHandle handle);
}

/// <summary>
/// Generation-bound platform driver descriptor, multi-instance resolver and runtime factory contract
/// owned by <c>system.platform-*</c> packages. Exclusive-connection drivers MUST use cold adoption
/// and two-phase activation so two connections for the same account never run concurrently.
/// Return types strictly comply with <c>PluginContributionProxy.SupportedResult</c> (arrays &amp; primitives only).
/// </summary>
public interface IPlatformDriverContribution : IPluginContribution
{
    PlatformDriverDescriptor Descriptor { get; }

    bool RequiresExclusiveConnection { get; }

    bool AllowsTarget(string nativeTargetId, IReadOnlySet<string> allowlist);

    bool SupportsMultiInstance => false;

    PlatformDriverInstanceSpec[] ResolveInstances(IServiceProvider hostServices)
        => Array.Empty<PlatformDriverInstanceSpec>();

    bool TryCreateDriver(PlatformDriverInstanceSpec instance, IServiceProvider hostServices)
        => false;
}
