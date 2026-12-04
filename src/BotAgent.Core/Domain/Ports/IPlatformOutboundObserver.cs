using BotAgent.Domain.Messaging;
using BotAgent.Domain.Platforms;

namespace BotAgent.Domain.Ports;

/// <summary>Observability sink notified by outbound messenger decorator pipelines.</summary>
public interface IPlatformOutboundObserver
{
    void RecordOutboundDelivery(
        PlatformContext context,
        OutboundMessage message,
        DeliveryResult result,
        TimeSpan elapsed);
}
