using BotAgent.Domain.Ports;
using BotAgent.Services.Conversations;
using BotAgent.Services.Ops;
using BotAgent.Services.Resilience;

namespace BotAgent.Engine.Platforms;

/// <summary>
/// Wraps every <see cref="IPlatformMessenger" /> in the fixed Stage 5A interceptor chain:
/// RiskBackoff → AuditAndMask → OwnMessageLedger → TraceMetrics → inner.
/// </summary>
public static class PlatformMessengerPipeline
{
    public static IPlatformMessenger Wrap(
        IPlatformMessenger inner,
        Func<IProtocolRiskBackoff?> riskBackoffProvider,
        Func<IAuditChain?> auditProvider,
        Func<OwnMessageLedger?> ownLedgerProvider,
        Func<IPlatformOutboundObserver?> observerProvider,
        Func<string, string>? maskKey = null,
        Func<DateTimeOffset>? nowProvider = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        var traced = new TraceMetricsMessengerDecorator(inner, observerProvider);
        var ledgered = new OwnMessageLedgerMessengerDecorator(traced, ownLedgerProvider, nowProvider);
        var audited = new AuditAndMaskMessengerDecorator(ledgered, auditProvider, maskKey);
        return new RiskBackoffMessengerDecorator(audited, riskBackoffProvider);
    }
}
