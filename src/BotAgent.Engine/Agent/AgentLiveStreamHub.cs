using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;

namespace BotAgent.Engine.Agent;

/// <summary>
/// Thread-safe bounded per-session live stream hub with 512-frame replay ring and slow-subscriber eviction.
/// </summary>
public sealed class AgentLiveStreamHub : IAgentLiveStreamHub, IDisposable
{
    public const int RingCapacity = 512;
    public const int MaxTrackedSessions = 256;
    public const int MaxSubscribersPerSession = 32;
    public const int SubscriberQueueCapacity = 128;

    private readonly object _sessionsGate = new();
    private readonly Dictionary<string, SessionStreamState> _sessions = new(StringComparer.Ordinal);
    private int _disposed;

    public AgentStreamFrame Publish(AgentStreamFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentException.ThrowIfNullOrWhiteSpace(frame.SessionId);
        if (Volatile.Read(ref _disposed) != 0) return frame;

        List<Subscription>? evicted = null;
        AgentStreamFrame stamped;
        lock (_sessionsGate)
        {
            if (_disposed != 0) return frame;
            var state = GetOrCreateSessionLocked(frame.SessionId);
            stamped = state.Publish(frame, ref evicted);
        }

        CompleteEvicted(evicted);
        return stamped;
    }

    public IAgentLiveStreamSubscription Subscribe(string sessionId, long afterSeq = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Subscription.Empty;
        }

        List<Subscription>? evicted = null;
        Subscription sub;
        lock (_sessionsGate)
        {
            if (_disposed != 0) return Subscription.Empty;
            var state = GetOrCreateSessionLocked(sessionId);
            sub = state.Subscribe(afterSeq, () => RemoveSubscription(sessionId, null), ref evicted);
            sub.AttachDetach(() => RemoveSubscription(sessionId, sub));
        }

        CompleteEvicted(evicted);
        return sub;
    }

    public IReadOnlyList<AgentStreamFrame> GetReplayFrames(string sessionId, long afterSeq = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (Volatile.Read(ref _disposed) != 0) return Array.Empty<AgentStreamFrame>();

        lock (_sessionsGate)
        {
            return _sessions.TryGetValue(sessionId, out var state)
                ? state.GetReplayFrames(afterSeq)
                : Array.Empty<AgentStreamFrame>();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        List<Subscription> all = [];
        lock (_sessionsGate)
        {
            foreach (var state in _sessions.Values)
            {
                state.DrainSubscribers(all);
            }
            _sessions.Clear();
        }

        CompleteEvicted(all);
    }

    private SessionStreamState GetOrCreateSessionLocked(string sessionId)
    {
        if (_sessions.TryGetValue(sessionId, out var existing))
        {
            return existing;
        }

        if (_sessions.Count >= MaxTrackedSessions)
        {
            PruneOldestIdleSessionLocked();
        }

        var created = new SessionStreamState();
        _sessions[sessionId] = created;
        return created;
    }

    private void PruneOldestIdleSessionLocked()
    {
        string? oldestKey = null;
        var oldestTick = long.MaxValue;
        foreach (var (key, state) in _sessions)
        {
            if (state.SubscriberCount == 0 && state.LastActivityTick < oldestTick)
            {
                oldestTick = state.LastActivityTick;
                oldestKey = key;
            }
        }

        if (oldestKey is not null)
        {
            _sessions.Remove(oldestKey);
        }
    }

    private void RemoveSubscription(string sessionId, Subscription? sub)
    {
        if (sub is null) return;
        lock (_sessionsGate)
        {
            if (_sessions.TryGetValue(sessionId, out var state))
            {
                state.RemoveSubscriber(sub);
            }
        }
    }

    private static void CompleteEvicted(List<Subscription>? evicted)
    {
        if (evicted is null) return;
        foreach (var sub in evicted)
        {
            sub.CompleteChannel();
        }
    }

    private sealed class SessionStreamState
    {
        private readonly Queue<AgentStreamFrame> _ring = new(RingCapacity);
        private readonly List<Subscription> _subscribers = new();
        private long _nextSeq;

        public long LastActivityTick { get; private set; } = Stopwatch.GetTimestamp();
        public int SubscriberCount => _subscribers.Count;

        public AgentStreamFrame Publish(AgentStreamFrame frame, ref List<Subscription>? evicted)
        {
            var seq = ++_nextSeq;
            var stamped = frame with { Seq = seq };
            LastActivityTick = Stopwatch.GetTimestamp();

            _ring.Enqueue(stamped);
            while (_ring.Count > RingCapacity)
            {
                _ring.Dequeue();
            }

            for (var i = _subscribers.Count - 1; i >= 0; i--)
            {
                var sub = _subscribers[i];
                if (!sub.TryWrite(stamped))
                {
                    _subscribers.RemoveAt(i);
                    evicted ??= [];
                    evicted.Add(sub);
                }
            }

            return stamped;
        }

        public Subscription Subscribe(long afterSeq, Action onDisposePlaceholder, ref List<Subscription>? evicted)
        {
            LastActivityTick = Stopwatch.GetTimestamp();
            while (_subscribers.Count >= MaxSubscribersPerSession)
            {
                var oldest = _subscribers[0];
                _subscribers.RemoveAt(0);
                evicted ??= [];
                evicted.Add(oldest);
            }

            var replay = GetReplayFrames(afterSeq);
            var sub = new Subscription(replay, onDisposePlaceholder);
            _subscribers.Add(sub);
            return sub;
        }

        public IReadOnlyList<AgentStreamFrame> GetReplayFrames(long afterSeq)
        {
            if (_ring.Count == 0) return Array.Empty<AgentStreamFrame>();
            var list = new List<AgentStreamFrame>();
            foreach (var frame in _ring)
            {
                if (frame.Seq > afterSeq) list.Add(frame);
            }
            return list;
        }

        public void RemoveSubscriber(Subscription sub) => _subscribers.Remove(sub);

        public void DrainSubscribers(List<Subscription> target)
        {
            target.AddRange(_subscribers);
            _subscribers.Clear();
        }
    }

    private sealed class Subscription : IAgentLiveStreamSubscription
    {
        internal static readonly Subscription Empty = CreateCompletedEmpty();

        private readonly Channel<AgentStreamFrame> _channel;
        private Action _onDispose;
        private int _overflowed;
        private int _disposed;

        public Subscription(IReadOnlyList<AgentStreamFrame> replayFrames, Action onDispose)
        {
            ReplayFrames = replayFrames;
            _onDispose = onDispose;
            _channel = Channel.CreateBounded<AgentStreamFrame>(
                new BoundedChannelOptions(SubscriberQueueCapacity)
                {
                    FullMode = BoundedChannelFullMode.DropWrite,
                    SingleReader = true,
                    SingleWriter = false,
                    AllowSynchronousContinuations = false,
                },
                itemDropped: _ => Interlocked.Exchange(ref _overflowed, 1));
        }

        public IReadOnlyList<AgentStreamFrame> ReplayFrames { get; }

        public void AttachDetach(Action detach) => _onDispose = detach;

        public bool TryWrite(AgentStreamFrame frame)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _overflowed) != 0)
                return false;
            var accepted = _channel.Writer.TryWrite(frame);
            return accepted && Volatile.Read(ref _overflowed) == 0 && Volatile.Read(ref _disposed) == 0;
        }

        public void CompleteChannel()
        {
            Volatile.Write(ref _disposed, 1);
            _channel.Writer.TryComplete();
        }

        public async IAsyncEnumerable<AgentStreamFrame> ReadLiveAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            while (await _channel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (_channel.Reader.TryRead(out var frame))
                {
                    yield return frame;
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _channel.Writer.TryComplete();
            _onDispose();
        }

        private static Subscription CreateCompletedEmpty()
        {
            var empty = new Subscription(Array.Empty<AgentStreamFrame>(), static () => { });
            empty.CompleteChannel();
            return empty;
        }
    }
}
