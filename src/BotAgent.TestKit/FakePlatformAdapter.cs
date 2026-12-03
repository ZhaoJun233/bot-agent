using System.Collections.Concurrent;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;

namespace BotAgent.TestKit;

/// <summary>Recorded outbound delivery captured by <see cref="FakePlatformAdapter"/>.</summary>
public sealed record RecordedOutbound(
    PlatformContext Context,
    OutboundMessage Message,
    DeliveryResult Result);

/// <summary>
/// In-memory <see cref="IPlatformAdapter"/> + <see cref="IPlatformMessenger"/> for deterministic
/// inbound event emission, capability injection, quoted-message lookup, and outbound capture.
/// </summary>
public sealed class FakePlatformAdapter : IPlatformAdapter, IPlatformMessenger
{
    private readonly IClock _clock;
    private readonly object _gate = new();
    private readonly List<RecordedOutbound> _sent = [];
    private readonly Dictionary<MessageRef, (string? Text, string? SenderId)> _quotes = new();
    private readonly ConcurrentDictionary<Type, object> _customCapabilities = new();
    private long _nextMessageId;
    private bool _isConnected = true;

    public FakePlatformAdapter(
        PlatformContext? context = null,
        PlatformCapabilities? capabilities = null,
        string displayName = "Fake Platform",
        string tag = "fake",
        IClock? clock = null)
    {
        Context = context ?? new PlatformContext(PlatformId.Local);
        Capabilities = capabilities ?? PlatformCapabilities.Local;
        DisplayName = displayName;
        Tag = tag;
        _clock = clock ?? new FakeClock();
    }

    public PlatformContext Context { get; }
    public string DisplayName { get; }
    public string Tag { get; }
    public PlatformCapabilities Capabilities { get; }
    public string? LastErrorCode { get; set; }

    public bool IsConnected
    {
        get { lock (_gate) return _isConnected; }
    }

    /// <summary>Optional hook overriding delivery results per outbound message.</summary>
    public Func<PlatformContext, OutboundMessage, CancellationToken, DeliveryResult>? SendHandler { get; set; }

    public IReadOnlyList<RecordedOutbound> SentMessages
    {
        get { lock (_gate) return _sent.ToArray(); }
    }

    public event Action<InboundMessage>? InboundReceived;
    public event Action<bool>? ConnectionChanged;
    public event Action<PlatformEvent>? EventReceived;

    public void RegisterCapability<T>(T instance) where T : class
    {
        ArgumentNullException.ThrowIfNull(instance);
        _customCapabilities[typeof(T)] = instance;
    }

    public T? GetCapability<T>() where T : class
    {
        if (_customCapabilities.TryGetValue(typeof(T), out var found) && found is T typed)
            return typed;
        return this as T;
    }

    public void SetConnected(bool connected, string? errorCode = null)
    {
        lock (_gate)
        {
            _isConnected = connected;
            LastErrorCode = errorCode;
        }
        ConnectionChanged?.Invoke(connected);
        EventReceived?.Invoke(new ConnectionStateEvent(Context, _clock.UtcNow, connected, errorCode));
    }

    public void SeedQuotedMessage(MessageRef messageRef, string? text, string? senderId)
    {
        ArgumentNullException.ThrowIfNull(messageRef);
        lock (_gate) _quotes[messageRef] = (text, senderId);
    }

    /// <summary>Emits an inbound message onto both <see cref="InboundReceived"/> and <see cref="EventReceived"/>.</summary>
    public void EmitInbound(InboundMessage message, bool isReliableIdentity = true)
    {
        ArgumentNullException.ThrowIfNull(message);
        InboundReceived?.Invoke(message);
        EventReceived?.Invoke(new MessageReceivedEvent(Context, message.Timestamp, message, isReliableIdentity));
    }

    /// <summary>Emits any strongly typed <see cref="PlatformEvent"/> onto <see cref="EventReceived"/>.</summary>
    public void EmitEvent(PlatformEvent platformEvent)
    {
        ArgumentNullException.ThrowIfNull(platformEvent);
        EventReceived?.Invoke(platformEvent);
    }

    public Task<DeliveryResult> SendAsync(PlatformContext context, OutboundMessage message, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(message);

        DeliveryResult result;
        if (SendHandler is not null)
        {
            result = SendHandler(context, message, ct);
        }
        else
        {
            var seq = Interlocked.Increment(ref _nextMessageId);
            result = DeliveryResult.Ok($"fake-msg-{seq}");
        }

        lock (_gate) _sent.Add(new RecordedOutbound(context, message, result));
        return Task.FromResult(result);
    }

    public Task<(string? Text, string? SenderId)> GetQuotedMessageAsync(MessageRef messageRef, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(messageRef);
        lock (_gate)
        {
            return Task.FromResult(_quotes.TryGetValue(messageRef, out var quoted) ? quoted : ((string?)null, (string?)null));
        }
    }

    public void ClearSent()
    {
        lock (_gate) _sent.Clear();
    }
}
