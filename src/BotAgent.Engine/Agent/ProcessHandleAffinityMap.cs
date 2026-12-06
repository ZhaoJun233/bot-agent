using System.Collections.Concurrent;
using BotAgent.Domain.Agent;

namespace BotAgent.Engine.Agent;

/// <summary>
/// Thread-safe bounded affinity table pinning async process handles to the originating
/// (TargetId, TargetEpoch) binding so mid-session target switches never drift live handles.
/// </summary>
public sealed class ProcessHandleAffinityMap
{
    public const int MaxEntries = 512;

    private readonly ConcurrentDictionary<string, ExecutionBinding> _handles = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _order = new();

    public void Bind(string processHandleId, ExecutionBinding binding)
    {
        if (string.IsNullOrWhiteSpace(processHandleId)) return;
        ArgumentNullException.ThrowIfNull(binding);

        _handles[processHandleId] = binding;
        _order.Enqueue(processHandleId);
        while (_handles.Count > MaxEntries && _order.TryDequeue(out var oldest))
        {
            _handles.TryRemove(oldest, out _);
        }
    }

    public bool TryGet(string processHandleId, out ExecutionBinding? binding)
    {
        if (string.IsNullOrWhiteSpace(processHandleId))
        {
            binding = null;
            return false;
        }
        return _handles.TryGetValue(processHandleId, out binding);
    }

    public bool Remove(string processHandleId)
        => !string.IsNullOrWhiteSpace(processHandleId) && _handles.TryRemove(processHandleId, out _);

    public int RemoveByTarget(string targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId)) return 0;
        var removed = 0;
        foreach (var pair in _handles)
        {
            if (string.Equals(pair.Value.TargetId, targetId, StringComparison.Ordinal)
                && _handles.TryRemove(pair.Key, out _))
            {
                removed++;
            }
        }
        return removed;
    }

    public int Count => _handles.Count;
}
