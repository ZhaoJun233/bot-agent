using BotAgent.Domain.Messaging;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;

namespace BotAgent.TestKit;

/// <summary>
/// In-memory <see cref="IPlatformRegistry"/> and <see cref="IPlatformEventBus"/> bridging
/// one or more <see cref="FakePlatformAdapter"/> instances.
/// </summary>
public sealed class FakePlatformEventBus : IPlatformRegistry, IPlatformEventBus
{
    private readonly List<FakePlatformAdapter> _adapters = [];
    private readonly object _gate = new();

    public FakePlatformEventBus(params FakePlatformAdapter[] adapters)
    {
        foreach (var adapter in adapters) Register(adapter);
    }

    public event Action<PlatformEvent>? EventReceived;

    public IPlatformRegistry Registry => this;

    public IReadOnlyList<IPlatformAdapter> Adapters
    {
        get { lock (_gate) return _adapters.Cast<IPlatformAdapter>().ToArray(); }
    }

    public void Register(FakePlatformAdapter adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        lock (_gate)
        {
            if (_adapters.Contains(adapter)) return;
            _adapters.Add(adapter);
        }
        adapter.EventReceived += OnAdapterEvent;
    }

    public IPlatformAdapter? GetAdapter(string platformId, string accountScope = AccountScope.Default)
    {
        var normalized = PlatformId.Normalize(platformId);
        lock (_gate)
        {
            return _adapters.FirstOrDefault(a =>
                PlatformId.Normalize(a.Context.PlatformId) == normalized
                && string.Equals(a.Context.AccountScope, accountScope, StringComparison.Ordinal));
        }
    }

    public IPlatformMessenger? GetMessenger(string platformId, string accountScope = AccountScope.Default)
        => GetAdapter(platformId, accountScope) as IPlatformMessenger;

    public IPlatformMessenger? ResolveMessenger(ConversationId conversation)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        return GetMessenger(conversation.PlatformId, conversation.AccountScope);
    }

    public IReadOnlyList<PlatformStatusSnapshot> GetSnapshots()
    {
        lock (_gate)
        {
            return _adapters.Select(a => new PlatformStatusSnapshot(
                a.Context.PlatformId,
                a.Context.AccountScope,
                a.DisplayName,
                a.Tag,
                Enabled: true,
                Connected: a.IsConnected,
                Capabilities: a.Capabilities,
                LastErrorCode: a.LastErrorCode)
            {
                InstanceId = a.Context.InstanceId
            }).ToArray();
        }
    }

    private void OnAdapterEvent(PlatformEvent platformEvent)
        => EventReceived?.Invoke(platformEvent);
}
