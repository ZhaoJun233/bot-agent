using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;

namespace BotAgent.Engine.Agent;

/// <summary>
/// Single-layer asynchronous subagent orchestrator (Q7 / ADR-0014):
/// enforces owner-only root admission, hard no-nesting, global/per-root caps,
/// read-only default + IM exclusion, bounded context inheritance, passive progress, and idempotent terminal parent wakeup.
/// </summary>
public sealed class SubagentOrchestrator : ISubagentOrchestrator
{
    private const int InheritedContextMaxBytes = 8192;

    private readonly IAgentSessionRepository _sessions;
    private readonly ISubagentRepository _subagents;
    private readonly IAgentSessionCoordinator _coordinator;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<IReadOnlySet<string>> _parentAllowedTools;
    private readonly Func<string, bool>? _isModelProfileAllowed;
    private readonly Action<SubagentLink>? _onUpdated;
    private readonly int _maxGlobalActive;
    private readonly int _maxPerRootActive;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _terminalLocks = new(StringComparer.Ordinal);

    public SubagentOrchestrator(
        IAgentSessionRepository sessions,
        ISubagentRepository subagents,
        IAgentSessionCoordinator coordinator,
        Func<DateTimeOffset> now,
        Func<IReadOnlySet<string>> parentAllowedTools,
        Func<string, bool>? isModelProfileAllowed = null,
        Action<SubagentLink>? onUpdated = null,
        int maxGlobalActive = SubagentPolicy.HardMaxGlobalActive,
        int maxPerRootActive = SubagentPolicy.HardMaxPerRootActive)
    {
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _subagents = subagents ?? throw new ArgumentNullException(nameof(subagents));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _now = now ?? throw new ArgumentNullException(nameof(now));
        _parentAllowedTools = parentAllowedTools ?? throw new ArgumentNullException(nameof(parentAllowedTools));
        _isModelProfileAllowed = isModelProfileAllowed;
        _onUpdated = onUpdated;
        _maxGlobalActive = Math.Clamp(maxGlobalActive, 1, SubagentPolicy.HardMaxGlobalActive);
        _maxPerRootActive = Math.Clamp(maxPerRootActive, 1, SubagentPolicy.HardMaxPerRootActive);
    }

    public async ValueTask<(bool Ok, SubagentLink? Link, string ReasonCode)> SpawnAsync(
        AgentAccessContext rootAccess,
        string parentSessionId,
        string title,
        string initialPrompt,
        IReadOnlyList<string>? requestedTools,
        string? modelProfileId,
        bool inheritContext,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rootAccess);
        if (!rootAccess.IsOwner)
            return (false, null, "owner_required");
        if (string.IsNullOrWhiteSpace(initialPrompt))
            return (false, null, "prompt_required");

        AgentSessionRecord? parent;
        try
        {
            parent = _sessions.GetSession(rootAccess, parentSessionId);
        }
        catch (UnauthorizedAccessException)
        {
            return (false, null, "scope_not_allowed");
        }

        if (parent is null)
            return (false, null, "parent_session_not_found");
        if (parent.ScopeKind == AgentScopeKind.Subagent || _subagents.GetByChildId(parentSessionId) is not null)
            return (false, null, "subagent_nesting_forbidden");
        if (parent.Status != AgentSessionStatus.Active)
            return (false, null, "parent_session_not_active");
        if (_subagents.CountActiveGlobal() >= _maxGlobalActive)
            return (false, null, "subagent_global_limit_reached");
        if (_subagents.CountActiveByParent(parentSessionId) >= _maxPerRootActive)
            return (false, null, "subagent_parent_limit_reached");

        var requestedProfile = (modelProfileId ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(requestedProfile)
            && _isModelProfileAllowed is not null
            && !_isModelProfileAllowed(requestedProfile))
        {
            return (false, null, "model_profile_not_allowed");
        }

        var now = _now();
        var nowUnix = now.ToUnixTimeSeconds();
        var childId = "sub-" + Guid.NewGuid().ToString("N")[..10];
        var trimmedTitle = string.IsNullOrWhiteSpace(title) ? "子代理任务" : title.Trim();
        if (trimmedTitle.Length > 80) trimmedTitle = trimmedTitle[..80];

        var delegatedTools = SubagentPolicy.ComputeDelegatedTools(_parentAllowedTools(), requestedTools);
        var resolvedModel = string.IsNullOrEmpty(requestedProfile) ? parent.ModelProfileId : requestedProfile;

        var childRecord = new AgentSessionRecord
        {
            SessionId = childId,
            ScopeKind = AgentScopeKind.Subagent,
            ScopeKey = parent.ScopeKey,
            Title = trimmedTitle,
            AutoNamed = string.IsNullOrWhiteSpace(title),
            Status = AgentSessionStatus.Active,
            ParentSessionId = parent.SessionId,
            TargetId = parent.TargetId,
            Cwd = parent.Cwd,
            ModelProfileId = resolvedModel,
            ApprovalGranularity = parent.ScopeKind == AgentScopeKind.WorkspaceOwner
                ? parent.ApprovalGranularity
                : ApprovalGranularity.ToolLevel,
        };
        _sessions.CreateSession(rootAccess, childRecord, now);

        long? inheritedAtSeq = null;
        if (inheritContext)
        {
            inheritedAtSeq = SeedInheritedContext(rootAccess, parent, childId, now);
        }

        var link = new SubagentLink(
            ChildSessionId: childId,
            ParentSessionId: parent.SessionId,
            RootScopeKind: parent.ScopeKind,
            RootScopeKey: parent.ScopeKey,
            Title: trimmedTitle,
            State: SubagentState.Running,
            Delegation: new SubagentDelegation(delegatedTools, resolvedModel, inheritContext, inheritedAtSeq),
            Progress: new SubagentProgress(0, null, null, nowUnix, nowUnix));
        link = _subagents.Create(link, now);
        EmitUpdated(link);

        var childAccess = BuildChildAccess(parent, childId);
        var promptResult = await _coordinator.PromptAsync(
            childAccess, childId, initialPrompt.Trim(), "subagent", $"spawn:{childId}", ct).ConfigureAwait(false);
        if (!promptResult.Accepted)
        {
            var failNow = _now();
            _subagents.UpdateState(childId, SubagentState.Failed, null, null, failNow);
            link = _subagents.GetByChildId(childId) ?? link with { State = SubagentState.Failed };
            EmitUpdated(link);
            return (false, link, promptResult.ReasonCode);
        }

        return (true, _subagents.GetByChildId(childId) ?? link, "spawned");
    }

    public async ValueTask<bool> ControlAsync(
        AgentAccessContext rootAccess,
        string parentSessionId,
        string childSessionId,
        string action,
        string? text,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rootAccess);
        if (!rootAccess.IsOwner) return false;

        var parent = _sessions.GetSession(rootAccess, parentSessionId);
        if (parent is null || parent.ScopeKind == AgentScopeKind.Subagent) return false;

        var link = _subagents.GetByChildId(childSessionId);
        if (link is null || !string.Equals(link.ParentSessionId, parentSessionId, StringComparison.Ordinal))
            return false;
        if (link.State == SubagentState.Archived)
            return false;

        var normalizedAction = (action ?? string.Empty).Trim().ToLowerInvariant();
        var childAccess = BuildChildAccess(parent, childSessionId);
        var now = _now();

        switch (normalizedAction)
        {
            case "stop":
            {
                await _coordinator.StopRunAsync(childAccess, childSessionId, "stopped_by_parent", ct).ConfigureAwait(false);
                _subagents.UpdateState(childSessionId, SubagentState.Stopped, null, null, now);
                break;
            }
            case "archive":
            {
                await _coordinator.StopRunAsync(childAccess, childSessionId, "archived_by_parent", ct).ConfigureAwait(false);
                _sessions.UpdateStatus(rootAccess, childSessionId, AgentSessionStatus.Archived, now);
                _subagents.UpdateState(childSessionId, SubagentState.Archived, null, null, now);
                break;
            }
            case "send" or "followup":
            {
                if (string.IsNullOrWhiteSpace(text)) return false;
                var trimmed = text.Trim();
                var res = await _coordinator.PromptAsync(childAccess, childSessionId, trimmed, "subagent", null, ct).ConfigureAwait(false);
                if (!res.Accepted && string.Equals(res.ReasonCode, "session_busy", StringComparison.Ordinal))
                {
                    res = await _coordinator.FollowUpAsync(childAccess, childSessionId, trimmed, "subagent", null, ct).ConfigureAwait(false);
                }
                if (!res.Accepted) return false;
                _subagents.UpdateState(childSessionId, SubagentState.Running, null, null, now);
                break;
            }
            case "steer":
            {
                if (string.IsNullOrWhiteSpace(text)) return false;
                var res = await _coordinator.SteerAsync(childAccess, childSessionId, text.Trim(), "subagent", null, ct).ConfigureAwait(false);
                if (!res.Accepted) return false;
                var childSession = _sessions.GetSessionInternal(childSessionId);
                if (childSession is { ActiveRunId: null })
                {
                    await _coordinator.ContinueAsync(childAccess, childSessionId, ct).ConfigureAwait(false);
                    _subagents.UpdateState(childSessionId, SubagentState.Running, null, null, now);
                }
                break;
            }
            default:
                return false;
        }

        if (_subagents.GetByChildId(childSessionId) is { } latest)
            EmitUpdated(latest);
        return true;
    }

    public async ValueTask<bool> AppendChildProgressAsync(string childSessionId, string runId, string summary, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(childSessionId) || string.IsNullOrWhiteSpace(summary))
            return false;

        var link = _subagents.GetByChildId(childSessionId);
        if (link is null || SubagentStateCodec.IsTerminal(link.State))
            return false;

        var nextSeq = link.Progress.LastReportSeq + 1;
        var metadata = JsonSerializer.Serialize(new { childSessionId, runId = runId ?? string.Empty, seq = nextSeq });
        var formatted = $"[子代理进度 {link.Title} ({childSessionId})] {summary.Trim()}";
        var key = $"subprog:{childSessionId}:{runId}:{nextSeq}";
        await _coordinator.InjectContextAsync(link.ParentSessionId, "subagent", formatted, metadata, key, ct).ConfigureAwait(false);

        _subagents.UpdateLastReportSeq(childSessionId, nextSeq, _now());
        if (_subagents.GetByChildId(childSessionId) is { } updated)
            EmitUpdated(updated);
        return true;
    }

    public async ValueTask<bool> NotifyChildTerminalAsync(
        string childSessionId,
        string runId,
        SubagentState terminalState,
        string? errorSummary,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(childSessionId) || string.IsNullOrWhiteSpace(runId))
            return false;

        var gate = _terminalLocks.GetOrAdd(childSessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var link = _subagents.GetByChildId(childSessionId);
            if (link is null) return false;
            if (string.Equals(link.Progress.LastTerminalRunId, runId, StringComparison.Ordinal)
                && !string.IsNullOrEmpty(link.Progress.LastWakeupInputId))
            {
                return false;
            }

            var parent = _sessions.GetSessionInternal(link.ParentSessionId);
            if (parent is null || parent.Status != AgentSessionStatus.Active)
            {
                _subagents.UpdateState(childSessionId, terminalState, runId, null, _now());
                if (_subagents.GetByChildId(childSessionId) is { } orphanUpdated) EmitUpdated(orphanUpdated);
                return false;
            }

            var now = _now();
            var childRollout = _sessions.ReadRolloutPage(
                BuildChildAccess(parent, childSessionId), childSessionId, -1, null, 4);
            var lastAssistant = childRollout.Items.LastOrDefault(i => i.Kind == AgentRolloutKind.AssistantMessage)?.ContentText ?? string.Empty;
            if (lastAssistant.Length > 800) lastAssistant = lastAssistant[..800] + "…";

            var statusLabel = SubagentStateCodec.ToDb(terminalState);
            var reportText = string.IsNullOrWhiteSpace(errorSummary)
                ? $"[子代理完成 {link.Title} ({childSessionId}) 状态={statusLabel}] {lastAssistant}".Trim()
                : $"[子代理结束 {link.Title} ({childSessionId}) 状态={statusLabel} 原因={errorSummary}] {lastAssistant}".Trim();

            _sessions.AppendRollout(parent.SessionId, new AgentRolloutEntry
            {
                SessionId = parent.SessionId,
                EntryId = Guid.NewGuid().ToString("N"),
                Kind = AgentRolloutKind.SubagentReport,
                Role = AgentRolloutRole.User,
                RunId = runId,
                ContentText = reportText,
                PayloadJson = JsonSerializer.Serialize(new { childSessionId, runId, state = statusLabel, error = errorSummary }),
                SourceSessionId = childSessionId,
            }, now);

            var parentAccess = BuildRootAccess(parent);
            var idempKey = $"subterm:{childSessionId}:{runId}";
            var wake = await _coordinator.FollowUpAsync(parentAccess, parent.SessionId, reportText, "subagent", idempKey, ct).ConfigureAwait(false);
            if (wake.Replayed) return false;

            _subagents.UpdateState(childSessionId, terminalState, runId, wake.InputId, now);
            if (_subagents.GetByChildId(childSessionId) is { } latest)
                EmitUpdated(latest);

            var freshParent = _sessions.GetSessionInternal(parent.SessionId);
            if (freshParent is { Status: AgentSessionStatus.Active, ActiveRunId: null })
            {
                await _coordinator.ContinueAsync(parentAccess, parent.SessionId, ct).ConfigureAwait(false);
            }

            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    public IReadOnlyList<SubagentLink> ListByParent(AgentAccessContext rootAccess, string parentSessionId, bool includeArchived = false)
    {
        ArgumentNullException.ThrowIfNull(rootAccess);
        var parent = _sessions.GetSession(rootAccess, parentSessionId);
        if (parent is null) return Array.Empty<SubagentLink>();
        return _subagents.ListByParent(parentSessionId, includeArchived);
    }

    public async ValueTask HandleChildRunOutcomeAsync(
        string childSessionId,
        string runId,
        bool ok,
        bool suspended,
        string? errorCode,
        CancellationToken ct = default)
    {
        var link = _subagents.GetByChildId(childSessionId);
        if (link is null || link.State == SubagentState.Archived) return;

        if (suspended)
        {
            _subagents.UpdateState(childSessionId, SubagentState.WaitingApproval, null, null, _now());
            if (_subagents.GetByChildId(childSessionId) is { } updated) EmitUpdated(updated);
            return;
        }

        var terminal = ok
            ? SubagentState.Completed
            : (string.Equals(errorCode, "stopped", StringComparison.OrdinalIgnoreCase)
               || string.Equals(errorCode, "cancelled", StringComparison.OrdinalIgnoreCase)
               || string.Equals(errorCode, "approval_rejected", StringComparison.OrdinalIgnoreCase))
                ? SubagentState.Stopped
                : SubagentState.Failed;

        await NotifyChildTerminalAsync(childSessionId, runId, terminal, ok ? null : errorCode, ct).ConfigureAwait(false);
    }

    private long? SeedInheritedContext(AgentAccessContext rootAccess, AgentSessionRecord parent, string childId, DateTimeOffset now)
    {
        var page = _sessions.ReadRolloutPage(rootAccess, parent.SessionId, -1, null, 24);
        var relevant = page.Items
            .Where(e => e.Kind is AgentRolloutKind.UserInput or AgentRolloutKind.AssistantMessage or AgentRolloutKind.CompactionSummary)
            .TakeLast(10)
            .ToArray();
        if (relevant.Length == 0) return parent.CurrentHeadSeq;

        var sb = new StringBuilder();
        sb.AppendLine("[继承父会话最近上下文摘要]");
        foreach (var item in relevant)
        {
            var clip = item.ContentText.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (clip.Length > 400) clip = clip[..400] + "…";
            sb.Append("- ").Append(AgentRolloutCodecs.ToDbValue(item.Role)).Append(": ").AppendLine(clip);
        }

        var text = RolloutTruncationPolicy.TruncateForPersistence(sb.ToString(), InheritedContextMaxBytes).Text;
        _sessions.AppendRollout(childId, new AgentRolloutEntry
        {
            SessionId = childId,
            EntryId = Guid.NewGuid().ToString("N"),
            Kind = AgentRolloutKind.PassiveContext,
            Role = AgentRolloutRole.User,
            RunId = string.Empty,
            ContentText = text,
            SourceSessionId = parent.SessionId,
        }, now);
        return parent.CurrentHeadSeq;
    }

    private static AgentAccessContext BuildChildAccess(AgentSessionRecord parent, string childSessionId)
        => new(AgentScopeKind.Subagent, parent.ScopeKey, IsOwner: false, CallerSessionId: childSessionId);

    private static AgentAccessContext BuildRootAccess(AgentSessionRecord parent)
        => new(parent.ScopeKind, parent.ScopeKey, IsOwner: true, CallerSessionId: parent.SessionId);

    private void EmitUpdated(SubagentLink link)
    {
        try { _onUpdated?.Invoke(link); }
        catch { /* 通知失败不阻塞子代理生命周期 */ }
    }
}
