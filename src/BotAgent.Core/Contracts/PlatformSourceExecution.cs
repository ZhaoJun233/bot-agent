using BotAgent.Domain.Messaging;
using BotAgent.Domain.Platforms;
using BotAgent.Services.OneBot;
using BotAgent.Services.Reply;

namespace BotAgent.Services.Qq;

/// <summary>The routing owner that can resolve a conversation key for a leased source.</summary>
public interface IPlatformSourceOwner
{
    string? ConversationKey(InboundChatMessage message, Func<string, bool> exists);
}

/// <summary>A host-created execution lease; message bodies cannot construct or renew it.</summary>
public sealed class PlatformSourceLease
{
    private readonly Func<bool> _isCurrent;
    public IPlatformSourceOwner Owner { get; }
    public IChatChannelSource Source { get; }
    public PlatformMessageOrigin Origin { get; }
    public PlatformContext Context { get; }
    public CancellationToken Lifetime { get; }
    public bool IsCurrent => !Lifetime.IsCancellationRequested && _isCurrent();

    public PlatformSourceLease(IPlatformSourceOwner owner, IChatChannelSource source, PlatformMessageOrigin origin,
        CancellationToken lifetime, Func<bool> isCurrent)
    {
        Owner = owner;
        Source = source;
        Origin = origin;
        Context = new(origin.Driver.PlatformId, origin.Driver.AccountScope, origin.Driver.InstanceId);
        Lifetime = lifetime;
        _isCurrent = isCurrent;
    }

    public override string ToString() => "PlatformSourceLease";
}

/// <summary>Per-execution routing façade backed by <see cref="TurnExecutionContext" />.</summary>
public static class PlatformSourceExecution
{
    public static PlatformSourceLease? Current => TurnExecutionContext.Current?.SourceLease;

    public static IDisposable Enter(PlatformSourceLease? source)
        => TurnExecutionContext.EnterSourceLease(source);
}
