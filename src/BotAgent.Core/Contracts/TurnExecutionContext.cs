using BotAgent.Domain.Configuration;
using BotAgent.Domain.Memory;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Ops;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Reply;
using BotAgent.Services.Memory;
using BotAgent.Services.Qq;

namespace BotAgent.Services.Reply;

/// <summary>Authorized outbound target bound to a single send operation for memory disclosure checks.</summary>
public sealed record MemoryOutboundDestination(DriverKey Driver, ConversationId Conversation);

/// <summary>Turn-scoped memory session contract carried by <see cref="TurnExecutionContext" /> across Core and Engine.</summary>
public interface ITurnMemorySession : IDisposable
{
    UnifiedMemoryContext? Context { get; }
    bool HasUnifiedFacts { get; }
    string ReadPrompt(string query);
    string ReadLegacyProfile(ParticipantId? subject, Func<string, string> read);
}

/// <summary>
/// Immutable per-turn execution context consolidating turn-scoped ambient state
/// (source lease, inbound envelope, memory scope, conversation identity, cancellation, trace,
/// delivery binding, outbound destination, command-response flag, and memory turn)
/// behind a single <see cref="AsyncLocal{T}" /> carrier.
/// </summary>
public sealed record TurnExecutionContext(
    PlatformSourceLease? SourceLease = null,
    PlatformInboundEnvelope? InboundEnvelope = null,
    MemoryUseScope? MemoryScope = null,
    ConversationId? ConversationId = null,
    CancellationToken CancellationToken = default,
    TurnTrace? Trace = null,
    ReplyDeliveryBinding? DeliveryBinding = null,
    MemoryOutboundDestination? OutboundDestination = null,
    bool IsCommandResponse = false,
    ITurnMemorySession? MemoryTurn = null)
{
    private static readonly AsyncLocal<TurnExecutionContext?> Ambient = new();

    public static readonly TurnExecutionContext Empty = new();

    public static TurnExecutionContext? Current => Ambient.Value;

    public static TurnExecutionContext? Capture() => Ambient.Value;

    /// <summary>Enters a complete immutable snapshot and restores the exact prior context on dispose.</summary>
    public static IDisposable Enter(TurnExecutionContext? context)
    {
        var previous = Ambient.Value;
        Ambient.Value = Normalize(context);
        return new RestoreFull(previous);
    }

    /// <summary>Enters a command-response context carrying the source lease and command-response flag atomically.</summary>
    public static IDisposable EnterCommandResponse(
        PlatformSourceLease? sourceLease,
        PlatformInboundEnvelope? inboundEnvelope = null,
        ConversationId? conversationId = null,
        CancellationToken cancellationToken = default)
    {
        var baseContext = Ambient.Value ?? Empty;
        return Enter(baseContext with
        {
            SourceLease = sourceLease,
            InboundEnvelope = inboundEnvelope ?? baseContext.InboundEnvelope,
            ConversationId = conversationId ?? baseContext.ConversationId,
            CancellationToken = cancellationToken != default ? cancellationToken : baseContext.CancellationToken,
            IsCommandResponse = true,
        });
    }

    /// <summary>Projects a captured turn context for bounded background work, stripping transient send/trigger bindings.</summary>
    public static TurnExecutionContext ForBackground(TurnExecutionContext? captured, CancellationToken cancellationToken)
        => new(
            SourceLease: captured?.SourceLease,
            InboundEnvelope: captured?.InboundEnvelope,
            MemoryScope: captured?.MemoryScope,
            ConversationId: captured?.ConversationId,
            CancellationToken: cancellationToken,
            Trace: captured?.Trace);

    /// <summary>Binds a trace snapshot into the current turn context until disposed.</summary>
    public static IDisposable EnterTrace(TurnTrace? trace)
    {
        var previous = Ambient.Value?.Trace;
        Mutate(ctx => ctx with { Trace = trace });
        return new RestoreSlot<TurnTrace?>(previous, static (ctx, prev) => ctx with { Trace = prev });
    }

    /// <summary>Binds an active memory turn session (and optional inbound envelope) into the current turn context.</summary>
    public static IDisposable EnterMemoryTurn(ITurnMemorySession? turn, PlatformInboundEnvelope? envelope = null)
    {
        var current = Ambient.Value;
        var previous = (Turn: current?.MemoryTurn, Envelope: current?.InboundEnvelope);
        Mutate(ctx => ctx with
        {
            MemoryTurn = turn,
            InboundEnvelope = envelope ?? ctx.InboundEnvelope,
        });
        return new RestoreSlot<(ITurnMemorySession? Turn, PlatformInboundEnvelope? Envelope)>(
            previous,
            static (ctx, prev) => ctx with { MemoryTurn = prev.Turn, InboundEnvelope = prev.Envelope });
    }

    internal static IDisposable EnterSourceLease(PlatformSourceLease? source)
    {
        var previous = Ambient.Value?.SourceLease;
        Mutate(ctx => ctx with { SourceLease = source });
        return new RestoreSlot<PlatformSourceLease?>(previous, static (ctx, prev) => ctx with { SourceLease = prev });
    }

    internal static void SetMemoryScope(MemoryUseScope? scope)
        => Mutate(ctx => ctx with { MemoryScope = scope });

    internal static IDisposable EnterMemoryScope(MemoryUseScope? scope)
    {
        var previous = Ambient.Value?.MemoryScope;
        Mutate(ctx => ctx with { MemoryScope = scope });
        return new RestoreSlot<MemoryUseScope?>(previous, static (ctx, prev) => ctx with { MemoryScope = prev });
    }

    internal static IDisposable EnterOutboundDestination(MemoryOutboundDestination? destination)
    {
        var previous = Ambient.Value?.OutboundDestination;
        Mutate(ctx => ctx with { OutboundDestination = destination });
        return new RestoreSlot<MemoryOutboundDestination?>(previous, static (ctx, prev) => ctx with { OutboundDestination = prev });
    }

    internal static IDisposable EnterCommandResponseFlag()
    {
        var previous = Ambient.Value?.IsCommandResponse ?? false;
        Mutate(ctx => ctx with { IsCommandResponse = true });
        return new RestoreSlot<bool>(previous, static (ctx, prev) => ctx with { IsCommandResponse = prev });
    }

    internal static IDisposable EnterDeliveryBinding(ReplyDeliveryBinding? binding)
    {
        var previous = Ambient.Value?.DeliveryBinding;
        Mutate(ctx => ctx with { DeliveryBinding = binding });
        return new RestoreSlot<ReplyDeliveryBinding?>(previous, static (ctx, prev) => ctx with { DeliveryBinding = prev });
    }

    private static void Mutate(Func<TurnExecutionContext, TurnExecutionContext> update)
        => Ambient.Value = Normalize(update(Ambient.Value ?? Empty));

    private bool IsEmpty()
        => SourceLease is null && InboundEnvelope is null && MemoryScope is null
            && ConversationId is null && CancellationToken == default && Trace is null
            && DeliveryBinding is null && OutboundDestination is null
            && !IsCommandResponse && MemoryTurn is null;

    private static TurnExecutionContext? Normalize(TurnExecutionContext? context)
        => context is null || ReferenceEquals(context, Empty) || context.IsEmpty() ? null : context;

    private sealed class RestoreFull(TurnExecutionContext? previous) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Ambient.Value = previous;
        }
    }

    private sealed class RestoreSlot<T>(T previous, Func<TurnExecutionContext, T, TurnExecutionContext> restore) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Mutate(ctx => restore(ctx, previous));
        }
    }
}
