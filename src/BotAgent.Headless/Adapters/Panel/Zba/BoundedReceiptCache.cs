using System.Diagnostics.CodeAnalysis;

namespace BotAgent.Adapters.Panel.Zba;

/// <summary>
/// Bounded FIFO idempotency receipt cache preventing unbounded memory growth on long-lived ZBA hosts.
/// </summary>
internal sealed class BoundedReceiptCache<TValue>(int maxEntries = 512)
{
    private readonly Lock _gate = new();
    private readonly int _maxEntries = Math.Max(16, maxEntries);
    private readonly Dictionary<string, TValue> _map = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out TValue value)
    {
        lock (_gate)
        {
            return _map.TryGetValue(key, out value);
        }
    }

    public TValue this[string key]
    {
        set
        {
            lock (_gate)
            {
                if (!_map.ContainsKey(key))
                {
                    _order.Enqueue(key);
                }
                _map[key] = value;
                while (_map.Count > _maxEntries && _order.TryDequeue(out var oldest))
                {
                    _map.Remove(oldest);
                }
            }
        }
    }
}
