using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Permissions;
using BotAgent.Domain.Ports;

namespace BotAgent.Engine.Agent;

public sealed record AgentLoopOptions(
    int MaxSteps = 12,
    int MaxTokens = 2048,
    double Temperature = 0.2,
    string? ReasoningEffort = null,
    ToolProtocolMode PreferredProtocol = ToolProtocolMode.NativeTools,
    bool RequireApprovalForHighRisk = true,
    int ApprovalTtlSeconds = ApprovalStore.DefaultTtlSeconds);

public sealed record AgentLoopResult(
    bool Ok,
    bool Cancelled,
    bool Suspended,
    string? SuspensionId,
    string Summary,
    string? ErrorCode = null);

/// <summary>
/// Unified Phase B multi-step Agent execution loop:
/// native Tool Calling + observable JSON fallback, read-only parallel vs Exclusive serial dispatch,
/// deterministic EnvironmentSnapshot, and full-channel tool-level approval suspend/resume (Q4/Q5).
/// </summary>
public sealed class AgentExecutionLoop
{
    private readonly IAgentSessionRepository _sessions;
    private readonly IAgentModelClient _model;
    private readonly IExecutionTargetRegistry _targets;
    private readonly EnvironmentSnapshotBuilder _envBuilder;
    private readonly ToolApprovalCoordinator _approvals;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<bool> _approvalsEnabled;
    private readonly IAgentLiveStreamHub? _liveStream;

    public AgentExecutionLoop(
        IAgentSessionRepository sessions,
        IAgentModelClient model,
        IExecutionTargetRegistry targets,
        EnvironmentSnapshotBuilder envBuilder,
        ToolApprovalCoordinator approvals,
        Func<DateTimeOffset> now,
        Func<bool>? approvalsEnabled = null,
        IAgentLiveStreamHub? liveStream = null)
    {
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _targets = targets ?? throw new ArgumentNullException(nameof(targets));
        _envBuilder = envBuilder ?? throw new ArgumentNullException(nameof(envBuilder));
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        _now = now ?? throw new ArgumentNullException(nameof(now));
        _approvalsEnabled = approvalsEnabled ?? (() => true);
        _liveStream = liveStream;
    }

    public async ValueTask<AgentLoopResult> RunTurnAsync(
        AgentSessionRecord session,
        string runId,
        string systemPrompt,
        IReadOnlyList<IAgentTool> tools,
        AgentLoopOptions options,
        Func<IReadOnlyList<AgentInputQueueItem>>? drainSteers = null,
        CancellationToken ct = default)
    {
        if (!_targets.TryGet(session.TargetId, out var target) || target is null)
        {
            return new(false, false, false, null, "execution_target_not_found", "execution_target_not_found");
        }

        var binding = await target.BindAsync(session.Cwd, ct).ConfigureAwait(false);
        return await RunLoopStepsAsync(session, runId, systemPrompt, target, binding, tools, options, startStep: 1, drainSteers, ct)
            .ConfigureAwait(false);
    }

    public async ValueTask<AgentLoopResult> ResumeAfterApprovalAsync(
        AgentSessionRecord session,
        string resumeRunId,
        ToolSuspensionState suspension,
        ApprovalTicket ticket,
        string systemPrompt,
        IReadOnlyList<IAgentTool> tools,
        AgentLoopOptions options,
        Func<IReadOnlyList<AgentInputQueueItem>>? drainSteers = null,
        CancellationToken ct = default)
    {
        if (suspension.State != ToolSuspensionStatus.Approved)
        {
            return new(false, false, false, null, "suspension_not_approved", "approval_not_pending");
        }

        if (!ToolGate.IsTicketSignatureValid(ticket)
            || !string.Equals(ticket.ToolId, suspension.ToolId, StringComparison.Ordinal)
            || !string.Equals(ticket.ConversationKey, session.ScopeKey, StringComparison.Ordinal)
            || !string.Equals(ticket.RequestId, suspension.ApprovalRequestId, StringComparison.Ordinal))
        {
            return new(false, false, false, null, "invalid_approval_ticket", "invalid_approval_ticket");
        }

        var frozenBinding = ExecutionBinding.FromJson(suspension.ExecutionBindingJson);
        if (frozenBinding is null || !_targets.TryGet(frozenBinding.TargetId, out var target) || target is null)
        {
            return new(false, false, false, null, "frozen_execution_target_unavailable", "execution_target_not_found");
        }

        var liveBinding = await target.BindAsync(frozenBinding.Cwd, ct).ConfigureAwait(false);
        if (!frozenBinding.Matches(liveBinding))
        {
            return new(false, false, false, null, "execution_binding_drifted", "execution_binding_drifted");
        }

        var toolMap = tools.ToDictionary(t => t.Schema.Name, StringComparer.Ordinal);
        if (!toolMap.TryGetValue(suspension.ToolId, out var tool))
        {
            return new(false, false, false, null, "approved_tool_not_available", "tool_not_found");
        }

        var call = new AgentToolCall(suspension.ToolCallId, suspension.ToolId, suspension.ArgsJson);
        if (!tool.TryPrepare(call, frozenBinding, out var normalized, out var prepError)
            || !string.Equals(ToolSuspensionState.ComputeArgsDigest(normalized), suspension.ArgsDigest, StringComparison.Ordinal))
        {
            return new(false, false, false, null, prepError ?? "args_digest_mismatch", "args_digest_mismatch");
        }

        var preparedCall = call with { ArgumentsJson = normalized };
        using var resumeEmitter = new AgentStepStreamEmitter(_liveStream, session.SessionId, resumeRunId, suspension.StepIndex, _now);
        resumeEmitter.EmitToolCallStarted(preparedCall, autoApproved: false);
        var execStartTick = Stopwatch.GetTimestamp();
        var (ok, output, truncated, err) = await tool.ExecuteAsync(preparedCall, frozenBinding, ct).ConfigureAwait(false);
        var execMs = (long)Math.Max(0, Math.Round(Stopwatch.GetElapsedTime(execStartTick).TotalMilliseconds));
        if (ok) resumeEmitter.EmitToolCallOutput(preparedCall, output);
        resumeEmitter.EmitToolCallCompleted(preparedCall, ok, execMs, autoApproved: false, reasonCode: ok ? null : err);
        AppendToolResult(session.SessionId, resumeRunId, preparedCall.CallId, preparedCall.ToolName, ok ? output : $"tool_failed:{err}", truncated, ok);

        return await RunLoopStepsAsync(
            session, resumeRunId, systemPrompt, target, frozenBinding, tools, options,
            startStep: suspension.StepIndex + 1, drainSteers, ct).ConfigureAwait(false);
    }

    private async ValueTask<AgentLoopResult> RunLoopStepsAsync(
        AgentSessionRecord session,
        string runId,
        string systemPrompt,
        IExecutionTarget target,
        ExecutionBinding binding,
        IReadOnlyList<IAgentTool> tools,
        AgentLoopOptions options,
        int startStep,
        Func<IReadOnlyList<AgentInputQueueItem>>? drainSteers,
        CancellationToken ct)
    {
        var toolNames = tools.Select(t => t.Schema.Name).ToArray();
        var toolSchemas = tools.Select(t => t.Schema).ToArray();
        var toolMap = tools.ToDictionary(t => t.Schema.Name, StringComparer.Ordinal);
        var maxSteps = Math.Clamp(options.MaxSteps, 1, 30);

        for (var step = startStep; step <= maxSteps; step++)
        {
            ct.ThrowIfCancellationRequested();
            drainSteers?.Invoke();

            await _envBuilder.EnsureFreshSnapshotAsync(session, runId, target, binding, toolNames, ct).ConfigureAwait(false);
            var rollout = ReadCurrentEpochMessages(session);
            var effectiveSystem = BuildEffectiveSystemPrompt(systemPrompt, rollout);

            using var emitter = new AgentStepStreamEmitter(_liveStream, session.SessionId, runId, step, _now);
            emitter.EmitStepStarted();

            var sw = Stopwatch.StartNew();
            var modelResponse = await _model.StreamAgentTurnAsync(new AgentModelRequest(
                session.ModelProfileId, effectiveSystem, rollout, toolSchemas,
                options.PreferredProtocol, options.MaxTokens, options.Temperature,
                options.ReasoningEffort, $"{session.ScopeKind}:{session.SessionId}"),
                emitter.OnModelChunkAsync,
                ct).ConfigureAwait(false);
            sw.Stop();

            emitter.CompleteModelPhase(modelResponse, sw.ElapsedMilliseconds);
            RecordModelAttempt(session.SessionId, runId, step, modelResponse, sw.ElapsedMilliseconds);

            if (!modelResponse.Ok)
            {
                return new(false, false, false, null, modelResponse.SafeErrorSummary ?? "model_failed", modelResponse.ErrorCode);
            }

            AgentStepStreamEmitter.PersistReasoningIfAny(_sessions, session.SessionId, runId, modelResponse.ReasoningText, _now());

            if (modelResponse.ToolCalls.Count == 0)
            {
                var finalText = (modelResponse.AssistantText ?? string.Empty).Trim();
                return new(true, false, false, null, finalText);
            }

            var stepOutcome = await DispatchToolBatchAsync(
                session, runId, step, binding, toolMap, modelResponse.ToolCalls, options, emitter, ct).ConfigureAwait(false);
            if (stepOutcome is not null)
            {
                return stepOutcome;
            }

            var refreshed = _sessions.GetSessionInternal(session.SessionId);
            if (refreshed is not null
                && (!string.Equals(refreshed.TargetId, binding.TargetId, StringComparison.Ordinal)
                    || !string.Equals(refreshed.Cwd, binding.Cwd, StringComparison.Ordinal)))
            {
                if (!_targets.TryGet(refreshed.TargetId, out var nextTarget) || nextTarget is null)
                    return new(false, false, false, null, "execution_target_not_found", "execution_target_not_found");
                try
                {
                    binding = await nextTarget.BindAsync(refreshed.Cwd, ct).ConfigureAwait(false);
                    target = nextTarget;
                    session = refreshed;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    return new(false, false, false, null, "execution_target_unavailable", "execution_target_unavailable");
                }
            }
        }

        return new(false, false, false, null, "max_steps_exceeded", "max_steps_exceeded");
    }

    private async ValueTask<AgentLoopResult?> DispatchToolBatchAsync(
        AgentSessionRecord session,
        string runId,
        int step,
        ExecutionBinding binding,
        IReadOnlyDictionary<string, IAgentTool> toolMap,
        IReadOnlyList<AgentToolCall> rawCalls,
        AgentLoopOptions options,
        AgentStepStreamEmitter emitter,
        CancellationToken ct)
    {
        var readOnlyBatch = new List<(IAgentTool Tool, AgentToolCall Call)>();
        var serialBatch = new List<(IAgentTool Tool, AgentToolCall Call, string Normalized)>();
        foreach (var rawCall in rawCalls)
        {
            if (!toolMap.TryGetValue(rawCall.ToolName, out var tool))
            {
                emitter.EmitToolCallStarted(rawCall);
                emitter.EmitToolCallCompleted(rawCall, ok: false, durationMs: 0, reasonCode: "unknown_tool");
                AppendToolCall(session.SessionId, runId, rawCall);
                AppendToolResult(session.SessionId, runId, rawCall.CallId, rawCall.ToolName, "unknown_tool", false, false);
                continue;
            }

            if (!tool.TryPrepare(rawCall, binding, out var normalized, out var prepErr))
            {
                emitter.EmitToolCallStarted(rawCall);
                emitter.EmitToolCallCompleted(rawCall, ok: false, durationMs: 0, reasonCode: $"invalid_arguments:{prepErr}");
                AppendToolCall(session.SessionId, runId, rawCall);
                AppendToolResult(session.SessionId, runId, rawCall.CallId, rawCall.ToolName, $"invalid_arguments:{prepErr}", false, false);
                continue;
            }

            var call = rawCall with { ArgumentsJson = normalized };
            if (!tool.Schema.Exclusive && !tool.IsHighRisk)
            {
                readOnlyBatch.Add((tool, call));
            }
            else
            {
                // Defer AppendToolCall until right before execution/suspension so suspending on an earlier
                // high-risk tool never leaves trailing tool_call entries without matching tool_results.
                serialBatch.Add((tool, call, normalized));
            }
        }

        if (readOnlyBatch.Count > 0)
        {
            foreach (var (_, call) in readOnlyBatch)
            {
                AppendToolCall(session.SessionId, runId, call);
            }

            var results = await Task.WhenAll(readOnlyBatch.Select(item =>
                ExecuteToolWithStreamAsync(item.Tool, item.Call, binding, emitter, autoApproved: false, ct)))
                .ConfigureAwait(false);

            foreach (var (call, res) in results)
            {
                AppendToolResult(session.SessionId, runId, call.CallId, call.ToolName, res.Ok ? res.Output : $"tool_failed:{res.ErrorCode}", res.Truncated, res.Ok);
            }
        }

        foreach (var (tool, call, normalized) in serialBatch)
        {
            AppendToolCall(session.SessionId, runId, call);
            var liveSession = _sessions.GetSessionInternal(session.SessionId) ?? session;
            var effectiveGranularity = ResolveEffectiveGranularity(liveSession);
            var requiresGate = tool.IsHighRisk
                               && options.RequireApprovalForHighRisk
                               && _approvalsEnabled();
            var mustSuspend = requiresGate && effectiveGranularity == ApprovalGranularity.ToolLevel;
            if (mustSuspend)
            {
                var suspension = _approvals.SuspendForApproval(
                    liveSession, runId, step, call, normalized, binding, options.ApprovalTtlSeconds);
                emitter.EmitApprovalWaiting(call, suspension);
                return new(false, false, true, suspension.SuspensionId, $"waiting_approval:{suspension.ApprovalRequestId}", "waiting_approval");
            }

            var autoApproved = requiresGate && effectiveGranularity == ApprovalGranularity.FullAccess;
            var (_, res) = await ExecuteToolWithStreamAsync(tool, call, binding, emitter, autoApproved, ct).ConfigureAwait(false);
            AppendToolResult(
                session.SessionId,
                runId,
                call.CallId,
                call.ToolName,
                res.Ok ? res.Output : $"tool_failed:{res.ErrorCode}",
                res.Truncated,
                res.Ok,
                autoApproved);
        }

        return null;
    }

    private static async Task<(AgentToolCall Call, (bool Ok, string Output, bool Truncated, string? ErrorCode) Result)> ExecuteToolWithStreamAsync(
        IAgentTool tool,
        AgentToolCall call,
        ExecutionBinding binding,
        AgentStepStreamEmitter emitter,
        bool autoApproved,
        CancellationToken ct)
    {
        emitter.EmitToolCallStarted(call, autoApproved);
        var startTick = Stopwatch.GetTimestamp();
        var res = await tool.ExecuteAsync(call, binding, ct).ConfigureAwait(false);
        var elapsedMs = (long)Math.Max(0, Math.Round(Stopwatch.GetElapsedTime(startTick).TotalMilliseconds));
        if (res.Ok) emitter.EmitToolCallOutput(call, res.Output);
        emitter.EmitToolCallCompleted(call, res.Ok, elapsedMs, autoApproved, res.Ok ? null : res.ErrorCode);
        return (call, res);
    }

    private ApprovalGranularity ResolveEffectiveGranularity(AgentSessionRecord liveSession)
    {
        if (liveSession.ScopeKind == AgentScopeKind.WorkspaceOwner)
            return liveSession.ApprovalGranularity;

        if (liveSession.ScopeKind == AgentScopeKind.Subagent)
        {
            if (string.IsNullOrWhiteSpace(liveSession.ParentSessionId))
                return ApprovalGranularity.ToolLevel;
            var parent = _sessions.GetSessionInternal(liveSession.ParentSessionId);
            return parent is
            {
                ScopeKind: AgentScopeKind.WorkspaceOwner,
                Status: AgentSessionStatus.Active,
                ApprovalGranularity: ApprovalGranularity.FullAccess,
            }
                ? ApprovalGranularity.FullAccess
                : ApprovalGranularity.ToolLevel;
        }

        return liveSession.ApprovalGranularity == ApprovalGranularity.FullAccess
            ? ApprovalGranularity.ToolLevel
            : liveSession.ApprovalGranularity;
    }

    private IReadOnlyList<AgentRolloutEntry> ReadCurrentEpochMessages(AgentSessionRecord session)
    {
        var access = new AgentAccessContext(session.ScopeKind, session.ScopeKey, session.ScopeKind == AgentScopeKind.WorkspaceOwner, session.SessionId);
        var page = _sessions.ReadRolloutPage(access, session.SessionId, session.CompactionEpoch, null, AgentRetentionPolicy.MaxRolloutPageLimit);
        return page.Items;
    }

    private static string BuildEffectiveSystemPrompt(string baseSystem, IReadOnlyList<AgentRolloutEntry> rollout)
    {
        var latestEnv = rollout.LastOrDefault(e => e.Kind == AgentRolloutKind.EnvSnapshot);
        return latestEnv is null || string.IsNullOrWhiteSpace(latestEnv.ContentText)
            ? baseSystem
            : baseSystem + "\n\n" + latestEnv.ContentText;
    }

    private void RecordModelAttempt(string sessionId, string runId, int step, AgentModelResponse res, long durationMs)
    {
        _sessions.RecordAttempt(new AgentModelAttempt
        {
            AttemptId = "att-" + Guid.NewGuid().ToString("N")[..12],
            SessionId = sessionId,
            RunId = runId,
            StepIndex = step,
            AttemptIndex = 1,
            ProtocolMode = res.EffectiveProtocol,
            FallbackReason = res.FallbackReason,
            Status = res.Ok ? AgentModelAttemptStatus.Succeeded : AgentModelAttemptStatus.Failed,
            PromptTokens = res.PromptTokens,
            CompletionTokens = res.CompletionTokens,
            CachedPromptTokens = res.CachedPromptTokens,
            CacheWriteTokens = res.CacheWriteTokens,
            DurationMs = durationMs,
            ErrorCode = res.ErrorCode ?? string.Empty,
            SafeErrorSummary = res.SafeErrorSummary ?? string.Empty,
            CreatedUnix = _now().ToUnixTimeSeconds(),
        }, _now());
    }

    private void AppendToolCall(string sessionId, string runId, AgentToolCall call)
    {
        _sessions.AppendRollout(sessionId, new AgentRolloutEntry
        {
            SessionId = sessionId,
            EntryId = Guid.NewGuid().ToString("N"),
            Kind = AgentRolloutKind.ToolCall,
            Role = AgentRolloutRole.Assistant,
            RunId = runId,
            ToolCallId = call.CallId,
            ToolName = call.ToolName,
            ContentText = call.ToolName,
            PayloadJson = call.ArgumentsJson,
            SourceSessionId = sessionId,
        }, _now());
    }

    private void AppendToolResult(
        string sessionId,
        string runId,
        string callId,
        string toolName,
        string output,
        bool truncated,
        bool ok,
        bool autoApproved = false)
    {
        var payloadJson = autoApproved
            ? JsonSerializer.Serialize(new { ok, truncated, auto_approved = true, autoApprovedAtUnix = _now().ToUnixTimeSeconds() })
            : JsonSerializer.Serialize(new { ok, truncated });
        _sessions.AppendRollout(sessionId, new AgentRolloutEntry
        {
            SessionId = sessionId,
            EntryId = Guid.NewGuid().ToString("N"),
            Kind = AgentRolloutKind.ToolResult,
            Role = AgentRolloutRole.Tool,
            RunId = runId,
            ToolCallId = callId,
            ToolName = toolName,
            ContentText = output,
            PayloadJson = payloadJson,
            Truncated = truncated,
            SourceSessionId = sessionId,
        }, _now());
    }
}
