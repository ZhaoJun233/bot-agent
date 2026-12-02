using BotAgent.Domain.Conversation;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;
using BotAgent.Services.Resilience;

namespace BotAgent.Engine.Platforms;

/// <summary>Enforces fail-closed per-conversation protocol risk backoff and observes risk failures.</summary>
public sealed class RiskBackoffMessengerDecorator : IPlatformMessenger
{
    private readonly IPlatformMessenger _inner;
    private readonly Func<IProtocolRiskBackoff?> _backoff;

    public RiskBackoffMessengerDecorator(IPlatformMessenger inner, IProtocolRiskBackoff? backoff)
        : this(inner, () => backoff) { }

    public RiskBackoffMessengerDecorator(IPlatformMessenger inner, Func<IProtocolRiskBackoff?> backoffProvider)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _backoff = backoffProvider ?? throw new ArgumentNullException(nameof(backoffProvider));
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

        var backoff = _backoff();
        var key = !string.IsNullOrWhiteSpace(message.SourceKey)
            ? message.SourceKey
            : ConversationIdCodec.Encode(message.Target);

        if (backoff is not null && !string.IsNullOrWhiteSpace(key) && backoff.IsActive(key))
        {
            var rawText = MessageSegmentProjector.ExtractAuditText(message);
            var decision = backoff.EvaluateText(key, message.DirectAddress, rawText);
            if (!decision.Allowed)
                return DeliveryResult.Rejected("risk_backoff", decision.ReasonCode);
            if (!string.Equals(decision.Text, rawText, StringComparison.Ordinal))
            {
                message = message with
                {
                    Text = decision.Text,
                    Segments = message.Segments is { Count: > 0 } ? [new TextSegment(decision.Text)] : null
                };
            }
        }

        var result = await _inner.SendAsync(context, message, ct).ConfigureAwait(false);
        if (!result.IsSuccess && backoff is not null && !string.IsNullOrWhiteSpace(key))
        {
            var signal = !string.IsNullOrWhiteSpace(result.Wording) ? result.Wording : result.ReasonCode;
            backoff.ObserveFailure(key, "messenger.send", 0, signal);
        }

        return result;
    }

    public Task<(string? Text, string? SenderId)> GetQuotedMessageAsync(
        MessageRef messageRef,
        CancellationToken ct = default)
        => _inner.GetQuotedMessageAsync(messageRef, ct);
}
