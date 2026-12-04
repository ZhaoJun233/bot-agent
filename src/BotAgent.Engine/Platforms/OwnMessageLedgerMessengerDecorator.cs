using BotAgent.Domain.Messaging;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;
using BotAgent.Engine.Runtime;
using BotAgent.Services.Conversations;

namespace BotAgent.Engine.Platforms;

/// <summary>Records confirmed outbound messages into <see cref="OwnMessageLedger" /> keyed by scoped <see cref="MessageRef" />.</summary>
public sealed class OwnMessageLedgerMessengerDecorator : IPlatformMessenger
{
    private readonly IPlatformMessenger _inner;
    private readonly Func<OwnMessageLedger?> _ledger;
    private readonly Func<DateTimeOffset> _now;

    public OwnMessageLedgerMessengerDecorator(
        IPlatformMessenger inner,
        OwnMessageLedger? ledger,
        Func<DateTimeOffset>? now = null)
        : this(inner, () => ledger, now) { }

    public OwnMessageLedgerMessengerDecorator(
        IPlatformMessenger inner,
        Func<OwnMessageLedger?> ledgerProvider,
        Func<DateTimeOffset>? now = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _ledger = ledgerProvider ?? throw new ArgumentNullException(nameof(ledgerProvider));
        _now = now ?? (() => EngineClock.Now);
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

        var result = await _inner.SendAsync(context, message, ct).ConfigureAwait(false);
        var ledgerText = !string.IsNullOrWhiteSpace(message.Text)
            ? message.Text
            : MessageSegmentProjector.ExtractAuditText(message);
        if (result.IsSuccess && !string.IsNullOrWhiteSpace(result.MessageId) && !string.IsNullOrWhiteSpace(ledgerText))
        {
            try
            {
                _ledger()?.Remember(new MessageRef(message.Target, result.MessageId), ledgerText, _now());
            }
            catch
            {
                // Ledger persistence faults must not roll back an already sent delivery receipt.
            }
        }

        return result;
    }

    public Task<(string? Text, string? SenderId)> GetQuotedMessageAsync(
        MessageRef messageRef,
        CancellationToken ct = default)
        => _inner.GetQuotedMessageAsync(messageRef, ct);
}
