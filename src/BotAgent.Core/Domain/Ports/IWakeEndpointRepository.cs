using BotAgent.Domain.Agent;

namespace BotAgent.Domain.Ports;

/// <summary>Persistent SQLite v19 port for controlled Wake endpoints and bounded flood batches.</summary>
public interface IWakeEndpointRepository
{
    WakeEndpointConfig Create(WakeEndpointConfig config, string rawSecret, DateTimeOffset now);
    WakeEndpointConfig? GetById(string endpointId);
    IReadOnlyList<WakeEndpointConfig> ListAll(string? targetSessionId = null);
    WakeEndpointConfig? Update(string endpointId, string? displayName, WakeAuthMode? authMode, bool? enabled, WakeEndpointThrottle? throttle, DateTimeOffset now);
    WakeEndpointConfig? RotateSecret(string endpointId, string newRawSecret, string newSecretSha256, DateTimeOffset now);
    bool Delete(string endpointId);
    int DisableByTargetSession(string targetSessionId, DateTimeOffset now);
    string? ResolveSecretForHmac(string secretRef);
    void RecordTriggered(string endpointId, DateTimeOffset now);
    void IncrementDroppedEvents(string endpointId, int delta, DateTimeOffset now);
    WakeBatchRecord? FindBatch(string batchId);
    void UpsertBatch(WakeBatchRecord batch, DateTimeOffset now);
    IReadOnlyList<WakeBatchRecord> ListBatches(string endpointId, int limit = 50);
    int PruneBatches(DateTimeOffset now);
}
