using System.Diagnostics;
using System.Text;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;

namespace BotAgent.Engine.Agent;

/// <summary>
/// Per-step Agent stream emitter coalescing high-frequency reasoning/assistant deltas (35ms)
/// and truncating/persisting step reasoning entries without bloating the execution loop.
/// </summary>
public sealed class AgentStepStreamEmitter : IDisposable
{
    public static readonly TimeSpan DefaultDeltaFlushInterval = TimeSpan.FromMilliseconds(35);
    private const int MaxToolOutputPreviewChars = 4096;

    private readonly IAgentLiveStreamHub? _hub;
    private readonly string _sessionId;
    private readonly string _runId;
    private readonly int _stepIndex;
    private readonly Func<DateTimeOffset> _now;
    private readonly TimeSpan _deltaFlushInterval;
    private readonly object _gate = new();
    private readonly StringBuilder _pendingReasoning = new();
    private readonly StringBuilder _pendingAssistant = new();

    private Timer? _flushTimer;
    private long _pendingReasoningSinceTick;
    private long _pendingAssistantSinceTick;
    private long _reasoningStartTick;
    private bool _hasReasoning;
    private bool _reasoningClosed;
    private bool _hasAssistant;
    private bool _assistantClosed;
    private bool _timerArmed;
    private bool _disposed;

    public AgentStepStreamEmitter(
        IAgentLiveStreamHub? hub,
        string sessionId,
        string runId,
        int stepIndex,
        Func<DateTimeOffset> now,
        TimeSpan? deltaFlushInterval = null)
    {
        _hub = hub;
        _sessionId = sessionId;
        _runId = runId;
        _stepIndex = stepIndex;
        _now = now;
        _deltaFlushInterval = deltaFlushInterval ?? DefaultDeltaFlushInterval;
    }

    public void EmitStepStarted()
    {
        if (_hub is null) return;
        Publish(AgentStreamEventKind.StepStarted);
    }

    public ValueTask OnModelChunkAsync(AgentModelStreamChunk chunk)
    {
        if (_hub is null) return ValueTask.CompletedTask;

        lock (_gate)
        {
            if (_disposed) return ValueTask.CompletedTask;

            switch (chunk.Kind)
            {
                case AgentModelStreamChunkKind.ReasoningDelta:
                    if (string.IsNullOrEmpty(chunk.Text)) break;
                    FlushAssistantLocked();
                    if (_reasoningStartTick == 0) _reasoningStartTick = Stopwatch.GetTimestamp();
                    if (_pendingReasoning.Length == 0) _pendingReasoningSinceTick = Stopwatch.GetTimestamp();
                    _pendingReasoning.Append(chunk.Text);
                    _hasReasoning = true;
                    if (_deltaFlushInterval <= TimeSpan.Zero
                        || Stopwatch.GetElapsedTime(_pendingReasoningSinceTick) >= _deltaFlushInterval)
                    {
                        FlushReasoningLocked();
                    }
                    else
                    {
                        ArmFlushTimerLocked();
                    }
                    break;

                case AgentModelStreamChunkKind.AssistantDelta:
                    if (string.IsNullOrEmpty(chunk.Text)) break;
                    FlushReasoningLocked();
                    CloseReasoningIfOpenLocked();
                    if (_pendingAssistant.Length == 0) _pendingAssistantSinceTick = Stopwatch.GetTimestamp();
                    _pendingAssistant.Append(chunk.Text);
                    _hasAssistant = true;
                    if (_deltaFlushInterval <= TimeSpan.Zero
                        || Stopwatch.GetElapsedTime(_pendingAssistantSinceTick) >= _deltaFlushInterval)
                    {
                        FlushAssistantLocked();
                    }
                    else
                    {
                        ArmFlushTimerLocked();
                    }
                    break;

                case AgentModelStreamChunkKind.ToolCallDelta:
                    FlushReasoningLocked();
                    CloseReasoningIfOpenLocked();
                    FlushAssistantLocked();
                    Publish(
                        AgentStreamEventKind.ToolCallDelta,
                        toolCallId: chunk.ToolCallId,
                        toolName: chunk.ToolName,
                        argumentsJson: chunk.ArgumentsDelta);
                    break;
            }
        }

        return ValueTask.CompletedTask;
    }

    public void CompleteModelPhase(AgentModelResponse response, long stepDurationMs)
    {
        if (_hub is null) return;

        lock (_gate)
        {
            if (_disposed) return;
            StopFlushTimerLocked();
            FlushReasoningLocked();
            CloseReasoningIfOpenLocked();
            FlushAssistantLocked();

            if (!_hasAssistant && response.Ok && response.ToolCalls.Count == 0 && !string.IsNullOrEmpty(response.AssistantText))
            {
                Publish(AgentStreamEventKind.AssistantDelta, text: response.AssistantText);
                _hasAssistant = true;
            }

            if (_hasAssistant && !_assistantClosed)
            {
                _assistantClosed = true;
                Publish(AgentStreamEventKind.AssistantDone, durationMs: stepDurationMs);
            }
        }
    }

    public void EmitToolCallStarted(AgentToolCall call, bool? autoApproved = null)
    {
        if (_hub is null) return;
        Publish(
            AgentStreamEventKind.ToolCallStarted,
            toolCallId: call.CallId,
            toolName: call.ToolName,
            argumentsJson: call.ArgumentsJson,
            autoApproved: autoApproved);
    }

    public void EmitToolCallOutput(AgentToolCall call, string? output)
    {
        if (_hub is null || string.IsNullOrEmpty(output)) return;
        var preview = output.Length <= MaxToolOutputPreviewChars
            ? output
            : output[..MaxToolOutputPreviewChars];
        Publish(
            AgentStreamEventKind.ToolCallOutputDelta,
            text: preview,
            toolCallId: call.CallId,
            toolName: call.ToolName);
    }

    public void EmitToolCallCompleted(
        AgentToolCall call,
        bool ok,
        long durationMs,
        bool? autoApproved = null,
        string? reasonCode = null)
    {
        if (_hub is null) return;
        Publish(
            AgentStreamEventKind.ToolCallCompleted,
            toolCallId: call.CallId,
            toolName: call.ToolName,
            ok: ok,
            durationMs: durationMs,
            autoApproved: autoApproved,
            reasonCode: reasonCode);
    }

    public void EmitApprovalWaiting(AgentToolCall call, ToolSuspensionState suspension)
    {
        if (_hub is null) return;
        Publish(
            AgentStreamEventKind.ApprovalWaiting,
            text: suspension.SuspensionId,
            toolCallId: call.CallId,
            toolName: call.ToolName,
            argumentsJson: call.ArgumentsJson,
            reasonCode: suspension.ApprovalRequestId);
    }

    public static void PersistReasoningIfAny(
        IAgentSessionRepository sessions,
        string sessionId,
        string runId,
        string? reasoningText,
        DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(reasoningText)) return;
        var (bounded, originalBytes, truncated) = RolloutTruncationPolicy.TruncateForPersistence(reasoningText);
        if (string.IsNullOrWhiteSpace(bounded)) return;
        sessions.AppendRollout(sessionId, new AgentRolloutEntry
        {
            SessionId = sessionId,
            EntryId = Guid.NewGuid().ToString("N"),
            Kind = AgentRolloutKind.Reasoning,
            Role = AgentRolloutRole.Assistant,
            RunId = runId,
            ContentText = bounded,
            PayloadJson = "{}",
            ContentBytes = originalBytes,
            Truncated = truncated,
            SourceSessionId = sessionId,
        }, now);
    }

    public void Dispose()
    {
        Timer? timerToDispose;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _timerArmed = false;
            timerToDispose = _flushTimer;
            _flushTimer = null;
            FlushReasoningLocked();
            FlushAssistantLocked();
        }

        timerToDispose?.Dispose();
    }

    private void OnFlushTimer()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _timerArmed = false;
            FlushReasoningLocked();
            FlushAssistantLocked();
        }
    }

    private void ArmFlushTimerLocked()
    {
        if (_timerArmed) return;
        _timerArmed = true;
        _flushTimer ??= new Timer(
            static state => ((AgentStepStreamEmitter)state!).OnFlushTimer(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
        _flushTimer.Change(_deltaFlushInterval, Timeout.InfiniteTimeSpan);
    }

    private void StopFlushTimerLocked()
    {
        _timerArmed = false;
        _flushTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private void FlushReasoningLocked()
    {
        if (_pendingReasoning.Length == 0) return;
        var delta = _pendingReasoning.ToString();
        _pendingReasoning.Clear();
        _pendingReasoningSinceTick = 0;
        Publish(AgentStreamEventKind.ReasoningDelta, text: delta);
    }

    private void CloseReasoningIfOpenLocked()
    {
        if (!_hasReasoning || _reasoningClosed) return;
        _reasoningClosed = true;
        var durationMs = _reasoningStartTick != 0
            ? (long)Math.Max(0, Math.Round(Stopwatch.GetElapsedTime(_reasoningStartTick).TotalMilliseconds))
            : 0L;
        Publish(AgentStreamEventKind.ReasoningDone, durationMs: durationMs);
    }

    private void FlushAssistantLocked()
    {
        if (_pendingAssistant.Length == 0) return;
        var delta = _pendingAssistant.ToString();
        _pendingAssistant.Clear();
        _pendingAssistantSinceTick = 0;
        Publish(AgentStreamEventKind.AssistantDelta, text: delta);
    }

    private void Publish(
        AgentStreamEventKind kind,
        string? text = null,
        string? toolCallId = null,
        string? toolName = null,
        string? argumentsJson = null,
        bool? ok = null,
        long? durationMs = null,
        bool? autoApproved = null,
        string? reasonCode = null)
    {
        _hub?.Publish(new AgentStreamFrame
        {
            SessionId = _sessionId,
            RunId = _runId,
            StepIndex = _stepIndex,
            Kind = kind,
            Timestamp = _now(),
            Text = text,
            ToolCallId = toolCallId,
            ToolName = toolName,
            ArgumentsJson = argumentsJson,
            Ok = ok,
            DurationMs = durationMs,
            AutoApproved = autoApproved,
            ReasonCode = reasonCode,
        });
    }
}
