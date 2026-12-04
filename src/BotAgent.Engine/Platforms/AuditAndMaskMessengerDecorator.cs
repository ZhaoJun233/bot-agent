using BotAgent.Domain.Conversation;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Qq;
using BotAgent.Domain.Rendering;
using BotAgent.Services.Ops;

namespace BotAgent.Engine.Platforms;

/// <summary>Applies deterministic DLP filtering and writes masked audit events on blocked outbound deliveries.</summary>
public sealed class AuditAndMaskMessengerDecorator : IPlatformMessenger
{
    private readonly IPlatformMessenger _inner;
    private readonly Func<IAuditChain?> _audit;
    private readonly Func<string, string> _maskKey;

    public AuditAndMaskMessengerDecorator(
        IPlatformMessenger inner,
        IAuditChain? audit,
        Func<string, string>? maskKey = null)
        : this(inner, () => audit, maskKey) { }

    public AuditAndMaskMessengerDecorator(
        IPlatformMessenger inner,
        Func<IAuditChain?> auditProvider,
        Func<string, string>? maskKey = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _audit = auditProvider ?? throw new ArgumentNullException(nameof(auditProvider));
        _maskKey = maskKey ?? (raw => TextRules.Shorten(raw, 24));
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

        var auditText = MessageSegmentProjector.ExtractAuditText(message);
        if (!message.SkipDlpCheck && !string.IsNullOrEmpty(auditText))
        {
            var verdict = ReplyAuditRules.Judge(auditText, message.AllowLocalPaths);
            if (verdict != ReplyAuditVerdict.Allow)
            {
                var rawKey = !string.IsNullOrWhiteSpace(message.SourceKey)
                    ? message.SourceKey
                    : ConversationIdCodec.Encode(message.Target);
                var safeTenant = _maskKey(rawKey);
                try
                {
                    _audit()?.Append(new AuditEvent(
                        "dlp_block",
                        string.IsNullOrWhiteSpace(message.AuditTag) ? "messenger" : message.AuditTag,
                        safeTenant,
                        $"{context.PlatformId}:{verdict}",
                        "v1"));
                }
                catch
                {
                    // Audit failures must not downgrade a fail-closed DLP block.
                }
                return DeliveryResult.Rejected("dlp_blocked", verdict.ToString());
            }
        }

        return await _inner.SendAsync(context, message, ct).ConfigureAwait(false);
    }

    public Task<(string? Text, string? SenderId)> GetQuotedMessageAsync(
        MessageRef messageRef,
        CancellationToken ct = default)
        => _inner.GetQuotedMessageAsync(messageRef, ct);
}
