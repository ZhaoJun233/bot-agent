using BotAgent.Domain.Messaging;
using BotAgent.Domain.Platforms;
using BotAgent.Services.Platforms;
using BotAgent.Services.Qq;

namespace BotAgent.Domain.Ports;

/// <summary>Adapter-neutral self-identity and account online probe capability port.</summary>
public interface IPlatformSelfIdentityProvider
{
    long SelfIdHint { get; set; }

    Task<long?> GetSelfIdAsync(CancellationToken ct = default);

    Task<bool?> CheckAccountOnlineAsync(CancellationToken ct = default);
}

/// <summary>Adapter-neutral diagnostic counter port.</summary>
public interface IPlatformDiagnosticsProvider
{
    long InboundChannelDropped { get; }
}

/// <summary>Adapter-neutral configuration &amp; transport mode inspection port.</summary>
public interface IPlatformDriverConfigurationState
{
    bool IsConfigured { get; }

    bool IsLongConnectionMode { get; }

    bool CredentialsConfigured { get; }
}

/// <summary>Declarative platform inbound HTTP webhook endpoint capability.</summary>
public interface IPlatformWebhookHandler
{
    string PlatformId { get; }

    string RoutePath { get; }

    Task<(bool Accepted, int StatusCode, string ResponseBody)> HandleWebhookAsync(
        string body,
        IReadOnlyDictionary<string, string?> headers,
        CancellationToken ct = default);
}

/// <summary>Shape-only outbox projection item for local channel diagnostics.</summary>
public sealed record LocalOutboxEntry(
    long MessageId,
    string SourceKey,
    int TextLength,
    DateTimeOffset SentAt);

/// <summary>Local test ingress capability decoupled from concrete transport classes.</summary>
public interface ILocalPlatformIngress
{
    IReadOnlyList<LocalOutboxEntry> ReadOutbox(int maxCount);

    (bool Accepted, string Key, long MessageId) InjectText(
        bool isGroup,
        long targetId,
        string senderName,
        string text,
        bool? mentioned,
        long? replyToMessageId);
}

/// <summary>Platform-private media URI downloader capability (e.g., Feishu media handles).</summary>
public interface IPlatformMediaResolver
{
    bool CanResolve(string mediaUri);

    Task<byte[]?> DownloadMediaUriAsync(string mediaUri, CancellationToken ct = default);
}

/// <summary>Resolves scoped profile subject identifiers from legacy numeric aliases.</summary>
public interface IPlatformProfileSubjectResolver
{
    string? ResolveProfileSubject(long alias, ConversationId? conversation);
}

/// <summary>Live plugin settings synchronization port implemented by stateful platform drivers.</summary>
public interface IPlatformSettingsSync
{
    bool ApplyLiveSettings();

    bool IsInteractiveMarkdownEnabled => false;

    bool IsMarkdownPermissionDenied => false;
}

/// <summary>Complete host runtime binding produced by a platform driver factory.</summary>
public interface IPlatformDriverBinding : IPlatformDriverHandle
{
    IPlatformAdapter Adapter { get; }

    IPlatformMessenger Messenger { get; }

    IChatChannelSource? LegacySource { get; }

    IPlatformSelfIdentityProvider? SelfIdentity { get; }

    IPlatformDiagnosticsProvider? Diagnostics { get; }

    IPlatformDriverConfigurationState? ConfigState { get; }

    IPlatformWebhookHandler? Webhook { get; }

    ILocalPlatformIngress? LocalIngress { get; }

    IPlatformMediaResolver? MediaResolver { get; }

    IPlatformProfileSubjectResolver? ProfileSubjects { get; }

    IPlatformSettingsSync? SettingsSync { get; }

    Func<CancellationToken, Task<bool>>? TestConnection { get; }

    bool IdentityMatchesCurrent();
}

/// <summary>Host-provided configuration &amp; multi-instance descriptor feed for platform driver packages.</summary>
public interface IPlatformDriverConfigSource
{
    IReadOnlyList<PlatformDriverInstanceSpec> ResolveInstances(string platformId);
}

/// <summary>Runtime driver binding factory injected into platform driver packages.</summary>
public interface IPlatformRuntimeFactory
{
    IPlatformDriverBinding? CreateBinding(PlatformDriverInstanceSpec instance);
}
