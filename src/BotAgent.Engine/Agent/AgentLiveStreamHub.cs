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
    private readonly string _hubEpoch = Guid.NewGuid().ToString("N")[..12];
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
            var state = GetOrCreateSessionLocked(frame.SessionId, ref evicted);
            stamped = state.Publish(frame, ref evicted);
        }

        CompleteEvicted(evicted);
        return stamped;
    }

    public IAgentLiveStreamSubscription Subscribe(string sessionId, long afterSeq = 0)
        => Subscribe(sessionId, afterSeq, expectedEpoch: null);

    public IAgentLiveStreamSubscription Subscribe(string sessionId, long afterSeq, string? expectedEpoch)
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
            var state = GetOrCreateSessionLocked(sessionId, ref evicted);
            sub = state.Subscribe(afterSeq, _hubEpoch, expectedEpoch, () => RemoveSubscription(sessionId, null), ref evicted);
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

    private SessionStreamState GetOrCreateSessionLocked(string sessionId, ref List<Subscription>? evicted)
    {
        if (_sessions.TryGetValue(sessionId, out var existing))
        {
            return existing;
        }

        if (_sessions.Count >= MaxTrackedSessions)
        {
            PruneOldestSessionLocked(ref evicted);
        }

        var created = new SessionStreamState();
        _sessions[sessionId] = created;
        return created;
    }

    private void PruneOldestSessionLocked(ref List<Subscription>? evicted)
    {
        string? oldestIdleKey = null;
        var oldestIdleTick = long.MaxValue;
        string? oldestAnyKey = null;
        var oldestAnyTick = long.MaxValue;

        foreach (var (key, state) in _sessions)
        {
            if (state.LastActivityTick < oldestAnyTick)
            {
                oldestAnyTick = state.LastActivityTick;
                oldestAnyKey = key;
            }
            if (state.SubscriberCount == 0 && state.LastActivityTick < oldestIdleTick)
            {
                oldestIdleTick = state.LastActivityTick;
                oldestIdleKey = key;
            }
        }

        var victimKey = oldestIdleKey ?? oldestAnyKey;
        if (victimKey is not null && _sessions.Remove(victimKey, out var victimState))
        {
            if (victimState.SubscriberCount > 0)
            {
                evicted ??= [];
                victimState.DrainSubscribers(evicted);
            }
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
        private readonly string _stateEpoch = Guid.NewGuid().ToString("N")[..8];
        private long _nextSeq;
        private string? _activeRunId;

        public long LastActivityTick { get; private set; } = Stopwatch.GetTimestamp();
        public int SubscriberCount => _subscribers.Count;

        public AgentStreamFrame Publish(AgentStreamFrame frame, ref List<Subscription>? evicted)
        {
            var seq = ++_nextSeq;
            var stamped = frame with { Seq = seq };
            LastActivityTick = Stopwatch.GetTimestamp();

            if (frame.Kind is AgentStreamEventKind.RunCompleted
                or AgentStreamEventKind.RunFailed
                or AgentStreamEventKind.RunCancelled)
            {
                if (string.Equals(_activeRunId, frame.RunId, StringComparison.Ordinal))
                {
                    _activeRunId = null;
                }
            }
            else if (!string.IsNullOrWhiteSpace(frame.RunId))
            {
                _activeRunId = frame.RunId;
            }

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

        public Subscription Subscribe(long afterSeq, string hubEpoch, string? expectedEpoch, Action onDisposePlaceholder, ref List<Subscription>? evicted)
        {
            LastActivityTick = Stopwatch.GetTimestamp();
            while (_subscribers.Count >= MaxSubscribersPerSession)
            {
                var oldest = _subscribers[0];
                _subscribers.RemoveAt(0);
                evicted ??= [];
                evicted.Add(oldest);
            }

            var currentEpoch = $"{hubEpoch}:{_stateEpoch}";
            var normalizedAfter = Math.Max(0, afterSeq);
            var epochMismatch = !string.IsNullOrWhiteSpace(expectedEpoch)
                && !string.Equals(expectedEpoch.Trim(), currentEpoch, StringComparison.Ordinal);
            var seqReset = normalizedAfter > 0 && (normalizedAfter > _nextSeq || epochMismatch);
            var effectiveAfter = seqReset ? 0 : normalizedAfter;
            long? oldestBufferedSeq = _ring.Count > 0 ? _ring.Peek().Seq : null;
            var replayGap = !seqReset && effectiveAfter > 0 && oldestBufferedSeq.HasValue && oldestBufferedSeq.Value > effectiveAfter + 1;

            var replay = GetReplayFrames(effectiveAfter);
            var sub = new Subscription(
                replay,
                streamEpoch: currentEpoch,
                latestSeq: _nextSeq,
                oldestBufferedSeq: oldestBufferedSeq,
                replayGap: replayGap,
                seqReset: seqReset,
                activeRunId: _activeRunId,
                onDisposePlaceholder);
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

        public Subscription(
            IReadOnlyList<AgentStreamFrame> replayFrames,
            string streamEpoch,
            long latestSeq,
            long? oldestBufferedSeq,
            bool replayGap,
            bool seqReset,
            string? activeRunId,
            Action onDispose)
        {
            ReplayFrames = replayFrames;
            StreamEpoch = streamEpoch;
            LatestSeq = latestSeq;
            OldestBufferedSeq = oldestBufferedSeq;
            ReplayGap = replayGap;
            SeqReset = seqReset;
            ActiveRunId = activeRunId;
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
        public string StreamEpoch { get; }
        public long LatestSeq { get; }
        public long? OldestBufferedSeq { get; }
        public bool ReplayGap { get; }
        public bool SeqReset { get; }
        public string? ActiveRunId { get; }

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
            var empty = new Subscription(
                Array.Empty<AgentStreamFrame>(),
                streamEpoch: string.Empty,
                latestSeq: 0,
                oldestBufferedSeq: null,
                replayGap: false,
                seqReset: false,
                activeRunId: null,
                static () => { });
            empty.CompleteChannel();
            return empty;
        }
    }
}
