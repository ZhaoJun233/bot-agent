using BotAgent.Domain.Agent;
using BotAgent.Domain.Permissions;
using BotAgent.Domain.Ports;

namespace BotAgent.Engine.Agent;

public sealed record ToolApprovalDecisionResult(
    bool Ok,
    string ReasonCode,
    ToolSuspensionState? Suspension,
    ApprovalTicket? Ticket);

/// <summary>
/// Full-channel Q5 tool-level approval coordinator backing WaitingApproval suspensions with SQLite v17,
/// in-memory HMAC-signed <see cref="ApprovalTicket" />, and optional <c>PlatformSourceLease</c> liveness checks.
/// </summary>
public sealed class ToolApprovalCoordinator
{
    private readonly IToolSuspensionRepository _suspensions;
    private readonly IAgentSessionRepository _sessions;
    private readonly ApprovalStore _approvals;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<int> _policyVersion;
    private readonly Func<IReadOnlySet<string>> _defaultApprovers;
    private readonly Func<string, bool>? _isLeaseValid;
    private readonly Action<ToolSuspensionState>? _onWaiting;

    public ToolApprovalCoordinator(
        IToolSuspensionRepository suspensions,
        IAgentSessionRepository sessions,
        ApprovalStore approvals,
        Func<DateTimeOffset> now,
        Func<int>? policyVersion = null,
        Func<IReadOnlySet<string>>? defaultApprovers = null,
        Func<string, bool>? isLeaseValid = null,
        Action<ToolSuspensionState>? onWaiting = null)
    {
        _suspensions = suspensions ?? throw new ArgumentNullException(nameof(suspensions));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        _now = now ?? throw new ArgumentNullException(nameof(now));
        _policyVersion = policyVersion ?? (() => 1);
        _defaultApprovers = defaultApprovers ?? (() => new HashSet<string>(StringComparer.Ordinal));
        _isLeaseValid = isLeaseValid;
        _onWaiting = onWaiting;
    }

    public ToolSuspensionState SuspendForApproval(
        AgentSessionRecord session,
        string runId,
        int stepIndex,
        AgentToolCall call,
        string normalizedArgsJson,
        ExecutionBinding binding,
        int ttlSeconds = ApprovalStore.DefaultTtlSeconds)
    {
        var now = _now();
        var requestId = ApprovalFlow.NewRequestId(Random.Shared.Next);
        var pver = Math.Max(0, _policyVersion());
        var boundedTtl = Math.Clamp(ttlSeconds, 1, ApprovalStore.MaxTtlSeconds);
        var approval = _approvals.Create(
            requestId: requestId,
            toolId: call.ToolName,
            summaryHint: $"{call.ToolName} ({binding.TargetId})",
            conversationKey: session.ScopeKey,
            requesterFingerprint: session.SessionId,
            approvers: _defaultApprovers(),
            now: now,
            ttlSeconds: boundedTtl,
            approverRoles: ApprovalFlow.GroupApproverRoles,
            policyVersion: pver);

        var created = _suspensions.CreateWaiting(new ToolSuspensionState
        {
            SuspensionId = "susp-" + Guid.NewGuid().ToString("N")[..12],
            SessionId = session.SessionId,
            RunId = runId,
            StepIndex = Math.Max(1, stepIndex),
            ApprovalRequestId = approval.RequestId,
            ToolCallId = string.IsNullOrWhiteSpace(call.CallId) ? approval.RequestId : call.CallId,
            ToolId = call.ToolName,
            ArgsDigest = ToolSuspensionState.ComputeArgsDigest(normalizedArgsJson),
            ArgsJson = normalizedArgsJson,
            ExecutionBindingJson = binding.ToJson(),
            PolicyVersion = pver,
            Granularity = session.ApprovalGranularity == ApprovalGranularity.FullAccess
                ? ApprovalGranularity.ToolLevel
                : session.ApprovalGranularity,
            State = ToolSuspensionStatus.Waiting,
            ExpiresUnix = approval.ExpiresAt.ToUnixTimeSeconds(),
            CreatedUnix = now.ToUnixTimeSeconds(),
        }, now);

        _onWaiting?.Invoke(created);
        return created;
    }

    public IReadOnlyList<ToolSuspensionState> ListWaiting(int limit = 100) => _suspensions.ListWaiting(limit);

    public ToolSuspensionState? Find(string idOrRequestId)
        => _suspensions.GetBySuspensionId(idOrRequestId) ?? _suspensions.GetByApprovalRequestId(idOrRequestId);

    public ToolApprovalDecisionResult DecideAndConsume(
        string suspensionOrRequestId,
        bool approve,
        string approver,
        string? approverRole = null,
        bool isLiveApprover = false)
    {
        var suspension = Find(suspensionOrRequestId);
        if (suspension is null)
        {
            return new(false, "unknown_request", null, null);
        }

        var now = _now();
        if (suspension.State == ToolSuspensionStatus.LostOnRestart)
        {
            return new(false, "approval_lost_on_restart", suspension, null);
        }

        if (suspension.State == ToolSuspensionStatus.Expired)
        {
            return new(false, "approval_expired", suspension, null);
        }

        if (suspension.State != ToolSuspensionStatus.Waiting)
        {
            return new(false, "approval_not_pending", suspension, null);
        }

        if (now.ToUnixTimeSeconds() >= suspension.ExpiresUnix)
        {
            _suspensions.TryTransitionState(suspension.SuspensionId, ToolSuspensionStatus.Waiting, ToolSuspensionStatus.Expired, now);
            return new(false, "approval_expired", suspension with { State = ToolSuspensionStatus.Expired }, null);
        }

        var session = _sessions.GetSessionInternal(suspension.SessionId);
        if (session is null)
        {
            return new(false, "session_not_found", suspension, null);
        }

        if (_isLeaseValid is not null && !_isLeaseValid(session.ScopeKey))
        {
            return new(false, "source_retired", suspension, null);
        }

        var decideOutcome = _approvals.Decide(
            suspension.ApprovalRequestId, approver, session.ScopeKey, approve, now, approverRole, isLiveApprover);
        if (!decideOutcome.Ok)
        {
            var reason = decideOutcome.ReasonCode == "expired" ? "approval_expired" : decideOutcome.ReasonCode;
            return new(false, reason, suspension, null);
        }

        if (!approve)
        {
            _suspensions.TryTransitionState(suspension.SuspensionId, ToolSuspensionStatus.Waiting, ToolSuspensionStatus.Rejected, now);
            return new(true, "rejected", suspension with { State = ToolSuspensionStatus.Rejected, DecidedUnix = now.ToUnixTimeSeconds() }, null);
        }

        var (consumeOutcome, ticket) = _approvals.Consume(
            suspension.ApprovalRequestId, session.ScopeKey, now, _policyVersion());
        if (!consumeOutcome.Ok || ticket is not { } validTicket)
        {
            var reason = consumeOutcome.ReasonCode == "expired" ? "approval_expired" : consumeOutcome.ReasonCode;
            return new(false, reason, suspension, null);
        }

        if (!ToolGate.IsTicketSignatureValid(validTicket)
            || !string.Equals(validTicket.ToolId, suspension.ToolId, StringComparison.Ordinal)
            || !string.Equals(validTicket.ConversationKey, session.ScopeKey, StringComparison.Ordinal)
            || !string.Equals(validTicket.RequestId, suspension.ApprovalRequestId, StringComparison.Ordinal))
        {
            return new(false, "invalid_approval_ticket", suspension, null);
        }

        if (!_suspensions.TryTransitionState(suspension.SuspensionId, ToolSuspensionStatus.Waiting, ToolSuspensionStatus.Approved, now))
        {
            return new(false, "approval_not_pending", suspension, null);
        }

        return new(true, "approved", suspension with { State = ToolSuspensionStatus.Approved, DecidedUnix = now.ToUnixTimeSeconds() }, validTicket);
    }
}
