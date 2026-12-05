using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Ports;

namespace BotAgent.Engine.Agent;

/// <summary>
/// Validates external Wake triggers (independent secret auth, default-disabled fail-closed,
/// no subagent/archived targets, sliding rate limit, bounded flood coalescing, and cross-restart idempotency).
/// </summary>
public sealed class WakeEventDispatcher : IWakeEventDispatcher, IDisposable
{
    private sealed record BufferedEvent(string Text, string Digest, string BatchId, string? IdempotencyKey);

    private sealed class EndpointRuntimeState
    {
        public Queue<DateTimeOffset> RateWindow { get; } = new();
        public Queue<BufferedEvent> Buffer { get; } = new();
        public int CollapsedDropped { get; set; }
        public DateTimeOffset? LastDispatchAt { get; set; }
        public bool BufferedWhileBusy { get; set; }
    }

    private readonly IWakeEndpointRepository _wakes;
    private readonly IAgentSessionRepository _sessions;
    private readonly IAgentSessionCoordinator _coordinator;
    private readonly Func<DateTimeOffset> _now;
    private readonly Action<string, string, string?, string?>? _onEvent;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly Dictionary<string, EndpointRuntimeState> _states = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private Timer? _flushTimer;
    private int _disposed;

    public WakeEventDispatcher(
        IWakeEndpointRepository wakes,
        IAgentSessionRepository sessions,
        IAgentSessionCoordinator coordinator,
        Func<DateTimeOffset> now,
        Action<string, string, string?, string?>? onEvent = null,
        Action<string>? log = null)
    {
        _wakes = wakes ?? throw new ArgumentNullException(nameof(wakes));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _now = now ?? throw new ArgumentNullException(nameof(now));
        _onEvent = onEvent;
        _log = log;
    }

    public async ValueTask<(int HttpStatus, string Code, string? BatchId)> IngestAsync(
        string endpointId,
        string payloadJson,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken ct = default)
    {
        if (!WakePolicy.IsValidEndpointId(endpointId))
            return (404, "wake_not_found", null);

        var ep = _wakes.GetById(endpointId.Trim());
        if (ep is null)
            return (404, "wake_not_found", null);

        var now = _now();
        var nowUnix = now.ToUnixTimeSeconds();
        var body = payloadJson ?? string.Empty;
        var target = _sessions.GetSessionInternal(ep.TargetSessionId);

        if (!ep.Enabled)
        {
            // Do not disclose archival status unless caller presents the valid endpoint secret.
            if (target is not null && target.Status != AgentSessionStatus.Active
                && VerifyEndpointSecret(ep, body, headers, nowUnix, out _))
            {
                return (409, "session_archived", null);
            }
            return (403, "wake_disabled", null);
        }

        if (!VerifyEndpointSecret(ep, body, headers, nowUnix, out var authErr))
            return (401, authErr, null);

        if (target is null)
            return (404, "target_session_not_found", null);
        if (target.ScopeKind == AgentScopeKind.Subagent)
            return (403, "wake_subagent_forbidden", null);
        if (target.Status != AgentSessionStatus.Active)
            return (409, "session_archived", null);

        if (Encoding.UTF8.GetByteCount(body) > WakePolicy.MaxPayloadBytes)
            return (413, "wake_payload_too_large", null);

        if (!TryNormalizePayload(body, out var safeBodySummary, out var digest))
            return (400, "wake_payload_invalid", null);

        string? eventId = null;
        if (TryGetHeader(headers, "X-Wake-Event-Id", out var rawEventId))
        {
            eventId = rawEventId.Trim();
            if (eventId.Length is 0 or > 128 || eventId.Any(char.IsControl))
                return (400, "invalid_wake_event_id", null);
        }

        var deterministicBatchId = eventId is not null
            ? "wb-" + WakePolicy.ComputeSha256Hex(ep.EndpointId + ":" + eventId)[..24]
            : "wb-" + Guid.NewGuid().ToString("N")[..24];
        var inputIdempotencyKey = eventId is not null
            ? $"wake:{ep.EndpointId}:{eventId}"
            : $"wake:{ep.EndpointId}:{deterministicBatchId}";

        if (eventId is not null)
        {
            var existingBatch = _wakes.FindBatch(deterministicBatchId);
            if (existingBatch is { State: WakeBatchState.Accepted or WakeBatchState.Handled })
                return (200, "replayed", existingBatch.BatchId);
        }

        var safeName = MessageMarkers.EscapeExternalControlTags(ep.DisplayName);
        var formattedText = $"[Wake:{safeName}] {safeBodySummary}";

        List<BufferedEvent>? batchToDispatch = null;
        List<BufferedEvent>? evictedEvents = null;
        int droppedInFlood = 0;
        bool rateLimited = false;
        bool bufferedOnly = false;

        lock (_gate)
        {
            if (!_states.TryGetValue(ep.EndpointId, out var st))
            {
                st = new EndpointRuntimeState();
                _states[ep.EndpointId] = st;
            }

            while (st.RateWindow.Count > 0 && (now - st.RateWindow.Peek()).TotalSeconds >= 60)
                st.RateWindow.Dequeue();

            if (st.RateWindow.Count >= ep.Throttle.RateLimitPerMin)
            {
                rateLimited = true;
            }
            else
            {
                st.RateWindow.Enqueue(now);
                var withinCoalesce = ep.Throttle.CoalesceWindowMs > 0
                    && (target.ActiveRunId is not null
                        || (st.LastDispatchAt is { } last && (now - last).TotalMilliseconds < ep.Throttle.CoalesceWindowMs));

                var ev = new BufferedEvent(formattedText, digest, deterministicBatchId, inputIdempotencyKey);
                if (withinCoalesce)
                {
                    if (st.Buffer.Count >= ep.Throttle.MaxBufferEvents)
                    {
                        evictedEvents ??= new List<BufferedEvent>(1);
                        evictedEvents.Add(st.Buffer.Dequeue());
                        st.CollapsedDropped++;
                        droppedInFlood = 1;
                    }
                    st.Buffer.Enqueue(ev);
                    if (target.ActiveRunId is not null)
                    {
                        st.BufferedWhileBusy = true;
                    }
                    bufferedOnly = true;
                    var delayMs = target.ActiveRunId is not null
                        ? Math.Clamp(ep.Throttle.CoalesceWindowMs > 0 ? ep.Throttle.CoalesceWindowMs : 500, 50, 5000)
                        : ComputeRemainingWindowMs(st, ep.Throttle.CoalesceWindowMs, now);
                    ScheduleFlushTimerLocked(delayMs);
                }
                else
                {
                    batchToDispatch = new List<BufferedEvent>(st.Buffer.Count + 1);
                    while (st.Buffer.Count > 0) batchToDispatch.Add(st.Buffer.Dequeue());
                    batchToDispatch.Add(ev);
                    droppedInFlood = st.CollapsedDropped;
                    st.CollapsedDropped = 0;
                    st.BufferedWhileBusy = false;
                    st.LastDispatchAt = now;
                }
            }
        }

        if (rateLimited)
        {
            _wakes.IncrementDroppedEvents(ep.EndpointId, 1, now);
            _wakes.UpsertBatch(new WakeBatchRecord(
                deterministicBatchId, ep.EndpointId, target.SessionId, digest, 1, false,
                WakeBatchState.Dropped, null, nowUnix, nowUnix), now);
            return (429, "wake_rate_limited", null);
        }

        if (evictedEvents is not null)
        {
            foreach (var evicted in evictedEvents)
            {
                _wakes.UpsertBatch(new WakeBatchRecord(
                    evicted.BatchId, ep.EndpointId, target.SessionId, evicted.Digest, 1, true,
                    WakeBatchState.Dropped, null, nowUnix, nowUnix), now);
            }
        }

        if (droppedInFlood > 0)
            _wakes.IncrementDroppedEvents(ep.EndpointId, droppedInFlood, now);

        if (bufferedOnly)
        {
            _wakes.UpsertBatch(new WakeBatchRecord(
                deterministicBatchId, ep.EndpointId, target.SessionId, digest, 1, droppedInFlood > 0,
                WakeBatchState.Buffered, null, nowUnix, nowUnix), now);
            return (202, "buffered", deterministicBatchId);
        }

        return await DispatchMergedBatchAsync(ep, target, batchToDispatch!, droppedInFlood > 0, now, ct).ConfigureAwait(false);
    }

    public async ValueTask<int> FlushPendingBuffersAsync(string? endpointId = null, CancellationToken ct = default)
    {
        var now = _now();
        var dispatched = 0;
        var candidates = new List<(string EndpointId, List<BufferedEvent> Events, int Dropped)>();

        lock (_gate)
        {
            foreach (var (id, st) in _states)
            {
                if (endpointId is not null && !string.Equals(id, endpointId, StringComparison.Ordinal))
                    continue;
                if (st.Buffer.Count == 0) continue;
                var list = new List<BufferedEvent>(st.Buffer.Count);
                while (st.Buffer.Count > 0) list.Add(st.Buffer.Dequeue());
                var collapsed = st.CollapsedDropped;
                st.CollapsedDropped = 0;
                st.BufferedWhileBusy = false;
                st.LastDispatchAt = now;
                candidates.Add((id, list, collapsed));
            }
        }

        foreach (var (epId, events, collapsed) in candidates)
        {
            var ep = _wakes.GetById(epId);
            if (ep is null || !ep.Enabled) continue;
            var target = _sessions.GetSessionInternal(ep.TargetSessionId);
            if (target is null || target.ScopeKind == AgentScopeKind.Subagent || target.Status != AgentSessionStatus.Active)
                continue;
            var (status, _, _) = await DispatchMergedBatchAsync(ep, target, events, collapsed > 0, now, ct).ConfigureAwait(false);
            if (status is 200 or 202) dispatched++;
        }
        return dispatched;
    }

    public async ValueTask<int> FlushDueBuffersAsync(string? targetSessionId = null, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return 0;
        await _flushGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = _now();
            var dispatched = 0;
            int? nextRequeueDelayMs = null;
            var ready = new List<(WakeEndpointConfig Ep, AgentSessionRecord Target, List<BufferedEvent> Events, int Collapsed)>();

            lock (_gate)
            {
                foreach (var (id, st) in _states)
                {
                    if (st.Buffer.Count == 0) continue;
                    var ep = _wakes.GetById(id);
                    var target = ep is null ? null : _sessions.GetSessionInternal(ep.TargetSessionId);
                    if (ep is null || !ep.Enabled || target is null
                        || target.ScopeKind == AgentScopeKind.Subagent || target.Status != AgentSessionStatus.Active)
                    {
                        st.Buffer.Clear();
                        st.CollapsedDropped = 0;
                        st.BufferedWhileBusy = false;
                        continue;
                    }

                    if (targetSessionId is not null && !string.Equals(target.SessionId, targetSessionId, StringComparison.Ordinal))
                    {
                        var waitMs = ComputeRemainingWindowMs(st, ep.Throttle.CoalesceWindowMs, now);
                        nextRequeueDelayMs = nextRequeueDelayMs is null ? waitMs : Math.Min(nextRequeueDelayMs.Value, waitMs);
                        continue;
                    }

                    if (target.ActiveRunId is not null)
                    {
                        var busyWaitMs = Math.Clamp(ep.Throttle.CoalesceWindowMs > 0 ? ep.Throttle.CoalesceWindowMs : 500, 50, 5000);
                        nextRequeueDelayMs = nextRequeueDelayMs is null ? busyWaitMs : Math.Min(nextRequeueDelayMs.Value, busyWaitMs);
                        continue;
                    }

                    var remainingMs = ComputeRemainingWindowMsRaw(st, ep.Throttle.CoalesceWindowMs, now);
                    var dueFromCompletedRun = targetSessionId is not null && st.BufferedWhileBusy;
                    if (!dueFromCompletedRun && remainingMs > 0)
                    {
                        var clamped = Math.Clamp((int)Math.Ceiling(remainingMs), 50, 5000);
                        nextRequeueDelayMs = nextRequeueDelayMs is null ? clamped : Math.Min(nextRequeueDelayMs.Value, clamped);
                        continue;
                    }

                    var list = new List<BufferedEvent>(st.Buffer.Count);
                    while (st.Buffer.Count > 0) list.Add(st.Buffer.Dequeue());
                    var collapsed = st.CollapsedDropped;
                    st.CollapsedDropped = 0;
                    st.BufferedWhileBusy = false;
                    st.LastDispatchAt = now;
                    ready.Add((ep, target, list, collapsed));
                }

                if (nextRequeueDelayMs is { } nextMs)
                {
                    ScheduleFlushTimerLocked(nextMs);
                }
            }

            foreach (var (ep, target, events, collapsed) in ready)
            {
                var (status, _, _) = await DispatchMergedBatchAsync(ep, target, events, collapsed > 0, now, ct).ConfigureAwait(false);
                if (status is 200 or 202) dispatched++;
            }

            return dispatched;
        }
        finally
        {
            _flushGate.Release();
        }
    }

    private async ValueTask<(int HttpStatus, string Code, string? BatchId)> DispatchMergedBatchAsync(
        WakeEndpointConfig ep,
        AgentSessionRecord target,
        IReadOnlyList<BufferedEvent> events,
        bool floodCollapsed,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var nowUnix = now.ToUnixTimeSeconds();
        var lead = events[^1];
        var combinedText = events.Count == 1
            ? lead.Text
            : $"[WakeBatch count={events.Count}{(floodCollapsed ? " flood_collapsed=true" : "")}]\n" +
              string.Join("\n", events.Select(e => e.Text));
        var digest = WakePolicy.ComputeSha256Hex(combinedText);
        var metadataJson = JsonSerializer.Serialize(new
        {
            endpointId = ep.EndpointId,
            batchId = lead.BatchId,
            eventCount = events.Count,
            floodCollapsed,
        });

        var inject = await _coordinator.InjectContextAsync(
            target.SessionId, "wake", combinedText, metadataJson,
            lead.IdempotencyKey ?? $"wake:{ep.EndpointId}:{lead.BatchId}", ct).ConfigureAwait(false);

        if (inject.Replayed)
        {
            foreach (var ev in events)
            {
                var isLead = ReferenceEquals(ev, lead);
                _wakes.UpsertBatch(new WakeBatchRecord(
                    ev.BatchId, ep.EndpointId, target.SessionId, isLead ? digest : ev.Digest,
                    isLead ? events.Count : 1, isLead && floodCollapsed,
                    WakeBatchState.Accepted, inject.InputId, nowUnix, nowUnix), now);
            }
            return (200, "replayed", lead.BatchId);
        }

        for (var i = 0; i < events.Count - 1; i++)
        {
            var mergedEv = events[i];
            _wakes.UpsertBatch(new WakeBatchRecord(
                mergedEv.BatchId, ep.EndpointId, target.SessionId, mergedEv.Digest,
                1, false, WakeBatchState.Accepted, inject.InputId, nowUnix, nowUnix), now);
        }
        _wakes.UpsertBatch(new WakeBatchRecord(
            lead.BatchId, ep.EndpointId, target.SessionId, digest, events.Count, floodCollapsed,
            WakeBatchState.Accepted, inject.InputId, nowUnix, nowUnix), now);
        _wakes.RecordTriggered(ep.EndpointId, now);
        EmitEvent("agent.wake.accepted", target.SessionId, "accepted", ep.EndpointId);

        var fresh = _sessions.GetSessionInternal(target.SessionId);
        if (fresh is { Status: AgentSessionStatus.Active, ActiveRunId: null })
        {
            var access = new AgentAccessContext(
                fresh.ScopeKind,
                fresh.ScopeKey,
                fresh.ScopeKind == AgentScopeKind.WorkspaceOwner,
                fresh.SessionId);
            await _coordinator.ContinueAsync(access, fresh.SessionId, ct).ConfigureAwait(false);
        }

        return (200, "accepted", lead.BatchId);
    }

    private void EmitEvent(string evtType, string sessionId, string state, string reasonCode)
    {
        try { _onEvent?.Invoke(evtType, sessionId, state, reasonCode); }
        catch (Exception ex) { _log?.Invoke($"[Wake] 事件广播异常: {ex.GetType().Name}"); }
    }

    private bool VerifyEndpointSecret(
        WakeEndpointConfig ep,
        string rawBody,
        IReadOnlyDictionary<string, string> headers,
        long nowUnix,
        out string errorCode)
    {
        errorCode = "wake_unauthorized";
        if (ep.AuthMode == WakeAuthMode.Bearer)
        {
            string? candidate = null;
            if (TryGetHeader(headers, "Authorization", out var auth))
            {
                var parts = auth.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2 && parts[0].Equals("Bearer", StringComparison.OrdinalIgnoreCase))
                    candidate = parts[1];
            }
            if (string.IsNullOrWhiteSpace(candidate) && TryGetHeader(headers, "X-Wake-Secret", out var alt))
                candidate = alt.Trim();
            if (string.IsNullOrWhiteSpace(candidate)) return false;

            var presentedSha = WakePolicy.ComputeSha256Hex(candidate);
            return WakePolicy.FixedTimeHexEquals(presentedSha, ep.SecretSha256);
        }

        if (!TryGetHeader(headers, "X-Wake-Timestamp", out var rawTs)
            || !long.TryParse(rawTs.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ts))
        {
            return false;
        }
        if (Math.Abs(nowUnix - ts) > WakePolicy.HmacReplayWindowSeconds)
        {
            errorCode = "wake_timestamp_expired";
            return false;
        }
        if (!TryGetHeader(headers, "X-Wake-Signature", out var rawSig))
            return false;

        var sig = rawSig.Trim();
        if (sig.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase))
            sig = sig[7..];
        if (string.IsNullOrWhiteSpace(sig)) return false;

        var secret = _wakes.ResolveSecretForHmac(ep.SecretRef);
        if (string.IsNullOrWhiteSpace(secret)) return false;

        var expected = WakePolicy.ComputeHmacSha256Hex(secret, rawTs.Trim(), rawBody);
        return WakePolicy.FixedTimeHexEquals(expected, sig);
    }

    private static bool TryNormalizePayload(string rawBody, out string safeSummary, out string digest)
    {
        safeSummary = string.Empty;
        var textToParse = string.IsNullOrWhiteSpace(rawBody) ? "{}" : rawBody;
        digest = WakePolicy.ComputeSha256Hex(textToParse);
        try
        {
            using var doc = JsonDocument.Parse(textToParse);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            var candidate = textToParse;
            foreach (var key in new[] { "text", "message", "summary", "event" })
            {
                if (doc.RootElement.TryGetProperty(key, out var node) && node.ValueKind == JsonValueKind.String)
                {
                    var val = node.GetString();
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        candidate = val.Trim();
                        break;
                    }
                }
            }
            if (candidate.Length > 4096) candidate = candidate[..4096] + "…";
            safeSummary = MessageMarkers.EscapeExternalControlTags(candidate);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryGetHeader(IReadOnlyDictionary<string, string> headers, string name, out string value)
    {
        if (headers.TryGetValue(name, out var direct) && !string.IsNullOrEmpty(direct))
        {
            value = direct;
            return true;
        }
        foreach (var kv in headers)
        {
            if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(kv.Value))
            {
                value = kv.Value;
                return true;
            }
        }
        value = string.Empty;
        return false;
    }

    private static double ComputeRemainingWindowMsRaw(EndpointRuntimeState st, int coalesceWindowMs, DateTimeOffset now)
    {
        if (coalesceWindowMs <= 0 || st.LastDispatchAt is not { } last) return 0;
        return Math.Max(0, coalesceWindowMs - (now - last).TotalMilliseconds);
    }

    private static int ComputeRemainingWindowMs(EndpointRuntimeState st, int coalesceWindowMs, DateTimeOffset now)
    {
        var raw = ComputeRemainingWindowMsRaw(st, coalesceWindowMs, now);
        return Math.Clamp((int)Math.Ceiling(raw > 0 ? raw : coalesceWindowMs), 50, 5000);
    }

    private void ScheduleFlushTimerLocked(int delayMs)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var bounded = Math.Clamp(delayMs, 50, 5000);
        if (_flushTimer is null)
        {
            _flushTimer = new Timer(_ => _ = FlushDueBuffersSafeAsync(), null, bounded, Timeout.Infinite);
        }
        else
        {
            try { _flushTimer.Change(bounded, Timeout.Infinite); }
            catch (ObjectDisposedException) { }
        }
    }

    private async Task FlushDueBuffersSafeAsync()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            await FlushDueBuffersAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[Wake] 自动刷出缓冲队列异常: {ex.GetType().Name}");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Timer? timer;
        lock (_gate)
        {
            timer = _flushTimer;
            _flushTimer = null;
            _states.Clear();
        }
        timer?.Dispose();
        _flushGate.Dispose();
    }
}
