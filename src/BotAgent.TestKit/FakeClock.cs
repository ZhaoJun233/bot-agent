using BotAgent.Domain.Ports;

namespace BotAgent.TestKit;

/// <summary>
/// Deterministic in-memory <see cref="IClock"/> for plugin and engine tests.
/// Starts at a fixed UTC epoch (2026-01-01T00:00:00Z) and never reads the OS clock.
/// </summary>
public sealed class FakeClock : IClock
{
    public static readonly DateTimeOffset DefaultEpoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly object _gate = new();
    private readonly List<TimeSpan> _delays = [];
    private DateTimeOffset _utcNow;
    private TimeSpan _offset;
    private long _tickCount;

    public FakeClock(DateTimeOffset? initialTime = null, TimeSpan? localOffset = null, long initialTickCount = 1_000)
    {
        var start = initialTime ?? DefaultEpoch;
        _offset = localOffset ?? start.Offset;
        _utcNow = start.ToUniversalTime();
        _tickCount = initialTickCount;
    }

    public DateTimeOffset Now
    {
        get { lock (_gate) return _utcNow.ToOffset(_offset); }
    }

    public DateTimeOffset UtcNow
    {
        get { lock (_gate) return _utcNow; }
    }

    public DateTime LocalDateTime
    {
        get { lock (_gate) return DateTime.SpecifyKind(_utcNow.ToOffset(_offset).DateTime, DateTimeKind.Unspecified); }
    }

    public long TickCount
    {
        get { lock (_gate) return Interlocked.Read(ref _tickCount); }
    }

    public IReadOnlyList<TimeSpan> RecordedDelays
    {
        get { lock (_gate) return _delays.ToArray(); }
    }

    /// <summary>Advances virtual UTC/local time and monotonic <see cref="TickCount"/>.</summary>
    public DateTimeOffset Advance(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delta), "Virtual time cannot move backwards.");
        lock (_gate)
        {
            _utcNow = _utcNow.Add(delta);
            _tickCount += (long)delta.TotalMilliseconds;
            return _utcNow.ToOffset(_offset);
        }
    }

    /// <summary>Sets current time explicitly while keeping monotonic tick count non-decreasing.</summary>
    public void Set(DateTimeOffset time)
    {
        lock (_gate)
        {
            var nextUtc = time.ToUniversalTime();
            var deltaMs = (long)(nextUtc - _utcNow).TotalMilliseconds;
            if (deltaMs > 0) _tickCount += deltaMs;
            _utcNow = nextUtc;
            _offset = time.Offset;
        }
    }

    public Task Delay(TimeSpan delay, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (delay < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delay));
        lock (_gate)
        {
            _delays.Add(delay);
            if (delay > TimeSpan.Zero)
            {
                _utcNow = _utcNow.Add(delay);
                _tickCount += (long)delay.TotalMilliseconds;
            }
        }
        return Task.CompletedTask;
    }

    public Task Delay(int millisecondsDelay, CancellationToken ct = default)
        => Delay(TimeSpan.FromMilliseconds(millisecondsDelay), ct);
}
