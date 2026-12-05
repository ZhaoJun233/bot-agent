namespace BotAgent.Engine.Agent;

/// <summary>Engine port for controlled external Wake endpoint ingestion (Phase D / Q9).</summary>
public interface IWakeEventDispatcher
{
    ValueTask<(int HttpStatus, string Code, string? BatchId)> IngestAsync(
        string endpointId,
        string payloadJson,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken ct = default);
}
