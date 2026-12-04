using System.Diagnostics;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;

namespace BotAgent.Engine.Platforms;

/// <summary>Measures outbound delivery duration and forwards sanitized telemetry to <see cref="IPlatformOutboundObserver" />.</summary>
public sealed class TraceMetricsMessengerDecorator : IPlatformMessenger
{
    private readonly IPlatformMessenger _inner;
    private readonly Func<IPlatformOutboundObserver?> _observer;

    public TraceMetricsMessengerDecorator(IPlatformMessenger inner, IPlatformOutboundObserver? observer)
        : this(inner, () => observer) { }

    public TraceMetricsMessengerDecorator(IPlatformMessenger inner, Func<IPlatformOutboundObserver?> observerProvider)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _observer = observerProvider ?? throw new ArgumentNullException(nameof(observerProvider));
    }

    public PlatformContext Context => _inner.Context;
    public PlatformCapabilities Capabilities => _inner.Capabilities;

    public async Task<DeliveryResult> SendAsync(
        PlatformContext context,
        OutboundMessage message,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(message);

        var started = Stopwatch.GetTimestamp();
        var result = await _inner.SendAsync(context, message, ct).ConfigureAwait(false);
        var elapsed = Stopwatch.GetElapsedTime(started);

        try
        {
            _observer()?.RecordOutboundDelivery(context, message, result, elapsed);
        }
        catch
        {
            // Observer failures must never override a completed delivery result.
        }

        return result;
    }

    public Task<(string? Text, string? SenderId)> GetQuotedMessageAsync(
        MessageRef messageRef,
        CancellationToken ct = default)
        => _inner.GetQuotedMessageAsync(messageRef, ct);
}
