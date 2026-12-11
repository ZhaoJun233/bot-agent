using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BotAgent.Adapters.Persistence;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Scheduler;
using BotAgent.Engine.Agent;
using BotAgent.Panel;
using BotAgent.Services;

namespace BotAgent.Adapters.Panel.Zba;

internal sealed partial class ZbaHostBackend
{
    private IAgentSessionRepository? _agentSessions;
    private ISubagentOrchestrator? _subagentOrchestrator;
    private ISubagentRepository? _subagentRepo;
    private Func<IReadOnlyList<PersistedModelProvider>>? _modelProviders;

    private readonly BoundedReceiptCache<ZbaAgentSessionSummary> _sessionCreateReceipts = new();
    private readonly BoundedReceiptCache<ZbaAgentRolloutEntryView> _compactReceipts = new();
    private readonly BoundedReceiptCache<ZbaAgentSessionSummary> _forkReceipts = new();
    private readonly BoundedReceiptCache<FingerprintedReceipt<ZbaAgentSessionSummary>> _approvalModeReceipts = new();
    private readonly BoundedReceiptCache<FingerprintedReceipt<ZbaWorkspaceApprovalDefaultResponse>> _defaultApprovalReceipts = new();
    private readonly BoundedReceiptCache<FingerprintedReceipt<ZbaAgentSessionSummary>> _targetSwitchReceipts = new();
    private readonly BoundedReceiptCache<ZbaSubagentControlResult> _subagentControlReceipts = new();

    private readonly record struct FingerprintedReceipt<T>(string Fingerprint, T Value);

    internal void AttachAgentSessions(
        IAgentSessionRepository? agentSessions,
        AgentSessionCoordinator? coordinator,
        ISubagentOrchestrator? subagentOrchestrator = null,
        ISubagentRepository? subagentRepo = null,
        Func<IReadOnlyList<PersistedModelProvider>>? modelProviders = null)
    {
        _agentSessions = agentSessions;
        _sessionCoordinator ??= coordinator;
        _subagentOrchestrator = subagentOrchestrator;
        _subagentRepo = subagentRepo;
        _modelProviders = modelProviders;
    }

    internal void EmitAgentSessionEvent(string eventType, string sessionId, string? state, string? reasonCode)
        => _events.Append(eventType, sessionId, state, null, reasonCode, _now());

    public ValueTask<ZbaAgentSessionPage> ListAgentSessionsAsync(
        ConfigurationCaller caller, string? scopeKind, string? scopeKey, bool includeArchived, int limit, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var repo = RequireAgentSessionRepo();
        ValidateWorkspaceScopeQuery(scopeKind, scopeKey);
        ValidateLimit(limit);

        var items = repo.ListSessions(
            WorkspaceOwnerAccess(), AgentScopeKind.WorkspaceOwner, SchedulerLimits.WorkspaceOwnerScopeKey, includeArchived, limit);
        var totalBytes = repo.ListSessions(
                WorkspaceOwnerAccess(),
                AgentScopeKind.WorkspaceOwner,
                SchedulerLimits.WorkspaceOwnerScopeKey,
                includeArchived: true,
                limit: AgentRetentionPolicy.MaxRolloutPageLimit)
            .Sum(s => s.RolloutBytes);
        var softWarning = totalBytes >= AgentRetentionPolicy.WorkspaceSoftLimitBytes;
        var views = items.Select(s => ToSummary(s, softWarning)).ToArray();
        var defaultMode = AgentSessionCodecs.ToDbValue(repo.GetWorkspaceDefaultApprovalGranularity());
        return ValueTask.FromResult(new ZbaAgentSessionPage(views, totalBytes, softWarning, defaultMode));
    }

    public ValueTask<ZbaAgentSessionSummary> CreateAgentSessionAsync(
        ConfigurationCaller caller, ZbaAgentSessionCreateRequest request, string idempotencyKey, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var repo = RequireAgentSessionRepo();
        if (_sessionCreateReceipts.TryGetValue(idempotencyKey, out var cached))
            return ValueTask.FromResult(cached);

        var profileId = (request.ModelProfileId ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(profileId) && !IsModelProfileAllowed(profileId))
            throw new ZbaBackendException(400, "model_profile_not_allowed", "指定的模型配置不可用或未启用。");

        var title = string.IsNullOrWhiteSpace(request.Title) ? "工作台会话" : request.Title.Trim();
        if (title.Length > 80) title = title[..80];

        var targetId = string.IsNullOrWhiteSpace(request.TargetId) ? "local.container" : request.TargetId.Trim();
        if (_executionTargets is not null)
        {
            if (!_executionTargets.TryGet(targetId, out _))
                throw new ZbaBackendException(400, "execution_target_not_found", "指定的执行目标不存在或未连接。");
        }
        else if (!string.Equals(targetId, "local.container", StringComparison.Ordinal))
        {
            throw new ZbaBackendException(400, "execution_target_not_found", "指定的执行目标不存在或未连接。");
        }

        var granularity = string.IsNullOrWhiteSpace(request.ApprovalMode)
            ? repo.GetWorkspaceDefaultApprovalGranularity()
            : ParseWorkspaceApprovalMode(request.ApprovalMode);

        var created = repo.CreateSession(WorkspaceOwnerAccess(), new AgentSessionRecord
        {
            SessionId = "ws-" + Guid.NewGuid().ToString("N")[..10],
            ScopeKind = AgentScopeKind.WorkspaceOwner,
            ScopeKey = SchedulerLimits.WorkspaceOwnerScopeKey,
            Title = title,
            AutoNamed = string.IsNullOrWhiteSpace(request.Title),
            Status = AgentSessionStatus.Active,
            TargetId = targetId,
            Cwd = (request.Cwd ?? string.Empty).Trim(),
            ModelProfileId = profileId,
            ApprovalGranularity = granularity,
        }, _now());

        var summary = ToSummary(created, false);
        _sessionCreateReceipts[idempotencyKey] = summary;
        EmitAgentSessionEvent("agent.session.updated", created.SessionId, "active", "created");
        return ValueTask.FromResult(summary);
    }

    public async ValueTask<ZbaAgentActionResult> PromptAgentSessionAsync(
        ConfigurationCaller caller, string sessionId, ZbaAgentPromptRequest request, string idempotencyKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Text))
            throw new ZbaBackendException(400, "text_required", "文本不能为空。");

        var coordinator = RequireCoordinator();
        RequireAccessibleSession(sessionId, requireActive: true);

        try
        {
            var res = await coordinator.PromptAsync(WorkspaceOwnerAccess(), sessionId, request.Text, "web", idempotencyKey, ct).ConfigureAwait(false);
            if (!res.Accepted)
                throw MapCoordinatorFailure(res.ReasonCode);
            return new ZbaAgentActionResult(true, res.Replayed, res.ReasonCode, sessionId, res.InputId, res.RunId);
        }
        catch (InvalidOperationException ex)
        {
            throw MapSessionOperationException(ex);
        }
    }

    public ValueTask<ZbaAgentInputListResponse> ListAgentInputsAsync(
        ConfigurationCaller caller, string sessionId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var repo = RequireAgentSessionRepo();
        RequireAccessibleSession(sessionId, requireActive: false);
        return ValueTask.FromResult(BuildInputList(repo, sessionId));
    }

    public async ValueTask<ZbaAgentActionResult> EnqueueAgentInputAsync(
        ConfigurationCaller caller, string sessionId, ZbaAgentInputRequest request, string idempotencyKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Text))
            throw new ZbaBackendException(400, "text_required", "文本不能为空。");

        var coordinator = RequireCoordinator();
        RequireAccessibleSession(sessionId, requireActive: true);
        var kind = (request.Kind ?? string.Empty).Trim().ToLowerInvariant();

        try
        {
            CoordinatorAcceptResult res = kind switch
            {
                "prompt" => await coordinator.PromptAsync(WorkspaceOwnerAccess(), sessionId, request.Text, "web", idempotencyKey, ct).ConfigureAwait(false),
                "steer" => await coordinator.SteerAsync(WorkspaceOwnerAccess(), sessionId, request.Text, "web", idempotencyKey, ct).ConfigureAwait(false),
                "followup" => await coordinator.FollowUpAsync(WorkspaceOwnerAccess(), sessionId, request.Text, "web", idempotencyKey, ct).ConfigureAwait(false),
                _ => throw new ZbaBackendException(400, "invalid_input_kind", "不支持的输入类型。"),
            };
            if (!res.Accepted)
                throw MapCoordinatorFailure(res.ReasonCode);
            return new ZbaAgentActionResult(true, res.Replayed, res.ReasonCode, sessionId, res.InputId, res.RunId);
        }
        catch (InvalidOperationException ex)
        {
            throw MapSessionOperationException(ex);
        }
    }

    public ValueTask<ZbaAgentInputListResponse> UpdateAgentInputAsync(
        ConfigurationCaller caller, string sessionId, string inputId, ZbaAgentInputUpdateRequest request, string idempotencyKey, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var repo = RequireAgentSessionRepo();
        RequireAccessibleSession(sessionId, requireActive: true);
        var now = _now();

        var touched = false;
        if (request.Text is not null)
        {
            if (string.IsNullOrWhiteSpace(request.Text))
                throw new ZbaBackendException(400, "text_required", "文本不能为空。");
            var payload = JsonSerializer.Serialize(new { text = request.Text });
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Text))).ToLowerInvariant();
            if (!repo.TryUpdatePendingInput(WorkspaceOwnerAccess(), sessionId, inputId, payload, digest, now))
                throw new ZbaBackendException(404, "input_not_found", "队列输入不存在或已消费。");
            touched = true;
        }

        if (request.PromoteToSteer)
        {
            if (!repo.TryPromoteToSteer(WorkspaceOwnerAccess(), sessionId, inputId, now))
                throw new ZbaBackendException(404, "input_not_found", "队列输入无法升级为引导。");
            touched = true;
        }

        if (!touched)
            throw new ZbaBackendException(400, "empty_input_update", "未提供需要更新的内容。");

        EmitAgentSessionEvent("agent.queue.changed", sessionId, "updated", null);
        return ValueTask.FromResult(BuildInputList(repo, sessionId));
    }

    public ValueTask<ZbaAgentInputListResponse> ReorderAgentInputsAsync(
        ConfigurationCaller caller, string sessionId, ZbaAgentInputReorderRequest request, string idempotencyKey, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var repo = RequireAgentSessionRepo();
        RequireAccessibleSession(sessionId, requireActive: true);
        if (request.OrderedInputIds is null || request.OrderedInputIds.Count == 0)
            throw new ZbaBackendException(400, "ordered_ids_required", "排序列表不能为空。");

        repo.TryReorderPendingInputs(WorkspaceOwnerAccess(), sessionId, request.OrderedInputIds, _now());
        EmitAgentSessionEvent("agent.queue.changed", sessionId, "reordered", null);
        return ValueTask.FromResult(BuildInputList(repo, sessionId));
    }

    public ValueTask<ZbaAgentInputListResponse> DeleteAgentInputAsync(
        ConfigurationCaller caller, string sessionId, string inputId, string idempotencyKey, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var repo = RequireAgentSessionRepo();
        RequireAccessibleSession(sessionId, requireActive: true);

        if (!repo.TryCancelPendingInput(WorkspaceOwnerAccess(), sessionId, inputId, _now()))
            throw new ZbaBackendException(404, "input_not_found", "队列输入不存在或已消费。");

        EmitAgentSessionEvent("agent.queue.changed", sessionId, "deleted", null);
        return ValueTask.FromResult(BuildInputList(repo, sessionId));
    }

    public async ValueTask<ZbaAgentActionResult> ContinueAgentSessionAsync(
        ConfigurationCaller caller, string sessionId, string idempotencyKey, CancellationToken ct = default)
    {
        var coordinator = RequireCoordinator();
        RequireAccessibleSession(sessionId, requireActive: true);
        try
        {
            var res = await coordinator.ContinueAsync(WorkspaceOwnerAccess(), sessionId, ct).ConfigureAwait(false);
            if (!res.Accepted)
                throw MapCoordinatorFailure(res.ReasonCode);
            return new ZbaAgentActionResult(true, res.Replayed, res.ReasonCode, sessionId, res.InputId, res.RunId);
        }
        catch (InvalidOperationException ex)
        {
            throw MapSessionOperationException(ex);
        }
    }

    public async ValueTask<ZbaAgentActionResult> StopAgentSessionAsync(
        ConfigurationCaller caller, string sessionId, string? reasonCode, string idempotencyKey, CancellationToken ct = default)
    {
        var coordinator = RequireCoordinator();
        RequireAccessibleSession(sessionId, requireActive: false);
        var stopped = await coordinator.StopRunAsync(WorkspaceOwnerAccess(), sessionId, reasonCode ?? "stopped_by_user", ct).ConfigureAwait(false);
        return new ZbaAgentActionResult(stopped, false, stopped ? "stopped" : "no_active_run", sessionId, null, null);
    }

    public async ValueTask<ZbaAgentRolloutEntryView> CompactAgentSessionAsync(
        ConfigurationCaller caller, string sessionId, string idempotencyKey, CancellationToken ct = default)
    {
        RequireCoordinator();
        RequireAccessibleSession(sessionId, requireActive: true);
        if (_compactReceipts.TryGetValue(idempotencyKey, out var cached))
            return cached;

        try
        {
            var entry = await RequireCoordinator().CompactAsync(WorkspaceOwnerAccess(), sessionId, ct).ConfigureAwait(false);
            var view = ToRolloutView(entry);
            _compactReceipts[idempotencyKey] = view;
            return view;
        }
        catch (InvalidOperationException ex)
        {
            throw MapSessionOperationException(ex);
        }
    }

    public async ValueTask<ZbaAgentSessionSummary> ForkAgentSessionAsync(
        ConfigurationCaller caller, string sessionId, ZbaAgentForkRequest request, string idempotencyKey, CancellationToken ct = default)
    {
        var coordinator = RequireCoordinator();
        var source = RequireAccessibleSession(sessionId, requireActive: true);
        if (_forkReceipts.TryGetValue(idempotencyKey, out var cached))
            return cached;

        var throughSeq = request.ThroughSeq ?? source.CurrentHeadSeq;
        if (throughSeq < 0 || throughSeq > source.CurrentHeadSeq)
            throw new ZbaBackendException(400, "invalid_fork_seq", "分叉序号超出有效范围。");

        try
        {
            var forked = await coordinator.ForkAsync(WorkspaceOwnerAccess(), sessionId, throughSeq, request.Title, ct).ConfigureAwait(false);
            var summary = ToSummary(forked, false);
            _forkReceipts[idempotencyKey] = summary;
            return summary;
        }
        catch (InvalidOperationException ex)
        {
            throw MapSessionOperationException(ex);
        }
    }

    public async ValueTask<ZbaAgentSessionSummary> ArchiveAgentSessionAsync(
        ConfigurationCaller caller, string sessionId, string idempotencyKey, CancellationToken ct = default)
    {
        var repo = RequireAgentSessionRepo();
        var session = RequireAccessibleSession(sessionId, requireActive: false);
        if (session.Status == AgentSessionStatus.Archived)
            return ToSummary(session, false);

        if (_sessionCoordinator is not null && session.ActiveRunId is not null)
            await _sessionCoordinator.StopRunAsync(WorkspaceOwnerAccess(), sessionId, "session_archived", ct).ConfigureAwait(false);

        try
        {
            var now = _now();
            repo.UpdateStatus(WorkspaceOwnerAccess(), sessionId, AgentSessionStatus.Archived, now);
            _wakeRepo?.DisableByTargetSession(sessionId, now);
            if (_schedulerStore is not null)
            {
                _schedulerStore.DisableByExecutionSession(sessionId, now.ToUnixTimeSeconds());
                _schedulerRunner?.NotifyScheduleChanged();
            }
            var updated = repo.GetSession(WorkspaceOwnerAccess(), sessionId) ?? session with { Status = AgentSessionStatus.Archived };
            EmitAgentSessionEvent("agent.session.updated", sessionId, "archived", null);
            return ToSummary(updated, false);
        }
        catch (InvalidOperationException ex)
        {
            throw MapSessionOperationException(ex);
        }
    }

    public ValueTask<ZbaAgentSessionSummary> RestoreAgentSessionAsync(
        ConfigurationCaller caller, string sessionId, string idempotencyKey, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var repo = RequireAgentSessionRepo();
        var session = RequireAccessibleSession(sessionId, requireActive: false);
        if (session.Status == AgentSessionStatus.Active)
            return ValueTask.FromResult(ToSummary(session, false));

        try
        {
            repo.UpdateStatus(WorkspaceOwnerAccess(), sessionId, AgentSessionStatus.Active, _now());
            var updated = repo.GetSession(WorkspaceOwnerAccess(), sessionId) ?? session with { Status = AgentSessionStatus.Active };
            EmitAgentSessionEvent("agent.session.updated", sessionId, "active", "restored");
            return ValueTask.FromResult(ToSummary(updated, false));
        }
        catch (InvalidOperationException ex)
        {
            throw MapSessionOperationException(ex);
        }
    }

    public ValueTask<ZbaAgentSessionSummary> UpdateAgentSessionApprovalModeAsync(
        ConfigurationCaller caller,
        string sessionId,
        ZbaAgentApprovalModeRequest request,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var repo = RequireAgentSessionRepo();
        var nextMode = ParseWorkspaceApprovalMode(request.ApprovalMode);
        var session = RequireAccessibleSession(sessionId, requireActive: true);
        if (session.ScopeKind != AgentScopeKind.WorkspaceOwner)
            throw new ZbaBackendException(403, "scope_not_allowed", "仅允许修改 workspace:owner 根会话的权限模式。");

        var fingerprint = $"{sessionId}:{AgentSessionCodecs.ToDbValue(nextMode)}";
        if (_approvalModeReceipts.TryGetValue(idempotencyKey, out var cached))
        {
            if (!string.Equals(cached.Fingerprint, fingerprint, StringComparison.Ordinal))
                throw new ZbaBackendException(409, "idempotency_conflict", "同一幂等键已用于不同的会话或权限模式请求。");
            return ValueTask.FromResult(cached.Value);
        }

        try
        {
            if (session.ApprovalGranularity != nextMode
                && !repo.UpdateApprovalGranularity(WorkspaceOwnerAccess(), sessionId, nextMode, _now()))
            {
                throw new ZbaBackendException(404, "session_not_found", "Agent 会话不存在。");
            }
        }
        catch (UnauthorizedAccessException)
        {
            throw new ZbaBackendException(403, "scope_not_allowed", "仅允许修改 workspace:owner 根会话的权限模式。");
        }

        var updated = repo.GetSession(WorkspaceOwnerAccess(), sessionId) ?? session with { ApprovalGranularity = nextMode };
        var summary = ToSummary(updated, false);
        _approvalModeReceipts[idempotencyKey] = new FingerprintedReceipt<ZbaAgentSessionSummary>(fingerprint, summary);
        EmitAgentSessionEvent(
            "agent.session.updated",
            sessionId,
            AgentSessionCodecs.ToDbValue(updated.Status),
            "approval_mode:" + AgentSessionCodecs.ToDbValue(updated.ApprovalGranularity));
        return ValueTask.FromResult(summary);
    }

    public ValueTask<ZbaWorkspaceApprovalDefaultResponse> UpdateWorkspaceDefaultApprovalModeAsync(
        ConfigurationCaller caller,
        ZbaAgentApprovalModeRequest request,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var repo = RequireAgentSessionRepo();
        var nextDefault = ParseWorkspaceApprovalMode(request.ApprovalMode);
        var fingerprint = AgentSessionCodecs.ToDbValue(nextDefault);
        if (_defaultApprovalReceipts.TryGetValue(idempotencyKey, out var cached))
        {
            if (!string.Equals(cached.Fingerprint, fingerprint, StringComparison.Ordinal))
                throw new ZbaBackendException(409, "idempotency_conflict", "同一幂等键已用于不同的默认权限模式请求。");
            return ValueTask.FromResult(cached.Value);
        }

        var saved = repo.SetWorkspaceDefaultApprovalGranularity(nextDefault, _now());
        var result = new ZbaWorkspaceApprovalDefaultResponse(AgentSessionCodecs.ToDbValue(saved));
        _defaultApprovalReceipts[idempotencyKey] = new FingerprintedReceipt<ZbaWorkspaceApprovalDefaultResponse>(fingerprint, result);
        EmitAgentSessionEvent("agent.workspace.default_approval", SchedulerLimits.WorkspaceOwnerScopeKey, result.DefaultApprovalMode, null);
        return ValueTask.FromResult(result);
    }

    public async ValueTask<ZbaAgentDirectoryListResponse> ListAgentDirectoriesAsync(
        ConfigurationCaller caller, string? targetId, string? path, CancellationToken ct = default)
    {
        using var scope = Authorize(caller, ConfigurationAccess.SaveConfiguration);
        ct.ThrowIfCancellationRequested();
        var resolvedTargetId = string.IsNullOrWhiteSpace(targetId) ? "local.container" : targetId.Trim();
        if (_executionTargets is null || !_executionTargets.TryGet(resolvedTargetId, out var target) || target is null)
            throw new ZbaBackendException(404, "execution_target_not_found", "指定的执行目标不存在或未连接。");

        var res = await target.ListDirectoriesAsync(path, ct).ConfigureAwait(false);
        if (!res.Ok)
        {
            if (string.Equals(res.ErrorCode, "invalid_path", StringComparison.Ordinal))
                throw new ZbaBackendException(400, "invalid_path", "路径包含非法字符或格式无效。");
            if (string.Equals(res.ErrorCode, "path_forbidden", StringComparison.Ordinal))
                throw new ZbaBackendException(403, "path_forbidden", "禁止访问受保护的敏感目录。");
        }

        var entries = res.Directories
            .Select(d => new ZbaAgentDirectoryEntry(d.Name, d.FullPath, d.HasWorkspaceMarker))
            .ToArray();
        return new ZbaAgentDirectoryListResponse(
            res.Ok, res.TargetId, res.CurrentPath, res.ParentPath, res.SuggestedRoots, entries, res.ErrorCode);
    }

    public async ValueTask<ZbaAgentSessionSummary> UpdateAgentSessionTargetAsync(
        ConfigurationCaller caller,
        string sessionId,
        ZbaAgentSessionTargetRequest request,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        using var scope = Authorize(caller, ConfigurationAccess.SaveConfiguration);
        ct.ThrowIfCancellationRequested();
        var repo = RequireAgentSessionRepo();
        var targetId = (request.TargetId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(targetId))
            throw new ZbaBackendException(400, "missing_target_id", "执行目标 ID 不能为空。");
        var cwd = (request.Cwd ?? string.Empty).Trim();
        if (SensitiveDirectoryFilter.HasInvalidPathChars(cwd))
            throw new ZbaBackendException(400, "invalid_path", "工作目录路径包含非法字符。");

        var session = RequireAccessibleSession(sessionId, requireActive: true);
        if (session.ScopeKind != AgentScopeKind.WorkspaceOwner)
            throw new ZbaBackendException(403, "scope_not_allowed", "仅允许切换 workspace:owner 根会话的执行目标。");

        var fingerprint = $"{sessionId}:{targetId}:{cwd}";
        if (_targetSwitchReceipts.TryGetValue(idempotencyKey, out var cached))
        {
            if (!string.Equals(cached.Fingerprint, fingerprint, StringComparison.Ordinal))
                throw new ZbaBackendException(409, "idempotency_conflict", "同一幂等键已用于不同的目标切换请求。");
            return cached.Value;
        }

        if (session.ActiveRunId is not null)
            throw new ZbaBackendException(409, "session_busy", "会话运行中禁止切换执行节点或工作目录。");

        IExecutionTarget? nextTarget = null;
        if (_executionTargets is not null)
        {
            if (!_executionTargets.TryGet(targetId, out nextTarget) || nextTarget is null)
                throw new ZbaBackendException(400, "execution_target_not_found", "指定的执行目标不存在或未连接。");
        }
        else if (!string.Equals(targetId, "local.container", StringComparison.Ordinal))
        {
            throw new ZbaBackendException(400, "execution_target_not_found", "指定的执行目标不存在或未连接。");
        }

        var (boundTargetId, boundCwd) = await BindTargetForSwitchAsync(nextTarget, targetId, cwd, ct).ConfigureAwait(false);
        var latestBeforeWrite = repo.GetSession(WorkspaceOwnerAccess(), sessionId)
            ?? throw new ZbaBackendException(404, "session_not_found", "Agent 会话不存在。");
        if (latestBeforeWrite.ActiveRunId is not null)
            throw new ZbaBackendException(409, "session_busy", "会话运行中禁止切换执行节点或工作目录。");

        if (!repo.UpdateTarget(WorkspaceOwnerAccess(), sessionId, boundTargetId, boundCwd, _now()))
            throw new ZbaBackendException(404, "session_not_found", "Agent 会话不存在。");

        var updated = repo.GetSession(WorkspaceOwnerAccess(), sessionId)
            ?? latestBeforeWrite with { TargetId = boundTargetId, Cwd = boundCwd };
        var summary = ToSummary(updated, false);
        _targetSwitchReceipts[idempotencyKey] = new FingerprintedReceipt<ZbaAgentSessionSummary>(fingerprint, summary);
        EmitAgentSessionEvent("agent.session.updated", sessionId, "active", "target_updated");
        return summary;
    }

    public ValueTask<ZbaAgentRolloutPage> ReadAgentRolloutAsync(
        ConfigurationCaller caller, string sessionId, int compactionEpoch, long? beforeSeq, int limit, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var repo = RequireAgentSessionRepo();
        ValidateLimit(limit);
        var session = RequireAccessibleSession(sessionId, requireActive: false);

        var page = repo.ReadRolloutPage(WorkspaceOwnerAccess(), sessionId, compactionEpoch, beforeSeq, limit);
        return ValueTask.FromResult(new ZbaAgentRolloutPage(
            SessionId: sessionId,
            HeadSeq: page.HeadSeq,
            CompactionEpoch: session.CompactionEpoch,
            NextBeforeSeq: page.NextBeforeSeq,
            Items: page.Items.Select(ToRolloutView).ToArray()));
    }

    public ValueTask<ZbaAgentAttemptPage> ListAgentAttemptsAsync(
        ConfigurationCaller caller, string sessionId, int limit, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var repo = RequireAgentSessionRepo();
        ValidateLimit(limit);
        RequireAccessibleSession(sessionId, requireActive: false);

        var attempts = repo.ListAttempts(WorkspaceOwnerAccess(), sessionId, limit);
        var views = attempts.Select(a => new ZbaAgentAttemptView(
            a.AttemptId, a.RunId, a.StepIndex, a.AttemptIndex,
            AgentModelAttemptCodecs.ToDbValue(a.ProtocolMode), a.FallbackReason,
            a.ProviderId, a.ModelId, AgentModelAttemptCodecs.ToDbValue(a.Status),
            a.PromptTokens, a.CompletionTokens, a.CachedPromptTokens,
            a.DurationMs, a.ErrorCode, a.SafeErrorSummary,
            DateTimeOffset.FromUnixTimeSeconds(Math.Max(a.CreatedUnix, 0)))).ToArray();
        return ValueTask.FromResult(new ZbaAgentAttemptPage(sessionId, views));
    }

    public ValueTask<ZbaAgentSearchResponse> SearchAgentSessionsAsync(
        ConfigurationCaller caller, ZbaAgentSearchRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var repo = RequireAgentSessionRepo();
        ValidateWorkspaceScopeQuery(request.ScopeKind, null);
        ValidateLimit(request.Limit);
        if (string.IsNullOrWhiteSpace(request.Query))
            throw new ZbaBackendException(400, "query_required", "搜索关键词不能为空。");

        try
        {
            var hits = repo.SearchRollout(WorkspaceOwnerAccess(), request.Query, request.SessionIds, request.Limit);
            var views = hits.Select(h => new ZbaAgentSearchHitView(
                h.SessionId, h.SourceSessionId, h.EntryId, h.Seq,
                AgentRolloutCodecs.ToDbValue(h.Kind), h.Snippet, h.StartOffset, h.TotalChars,
                DateTimeOffset.FromUnixTimeSeconds(Math.Max(h.CreatedUnix, 0)))).ToArray();
            return ValueTask.FromResult(new ZbaAgentSearchResponse(request.Query, views));
        }
        catch (UnauthorizedAccessException)
        {
            throw new ZbaBackendException(403, "scope_not_allowed", "检索仅限于授权工作台会话。");
        }
    }

    public ValueTask<ZbaSubagentListResponse> ListAgentSubagentsAsync(
        ConfigurationCaller caller, string sessionId, bool includeArchived, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_subagentOrchestrator is null)
            throw new ZbaBackendException(503, "subagents_unavailable", "子代理编排器不可用。");
        var repo = RequireAgentSessionRepo();
        var parent = RequireAccessibleSession(sessionId, requireActive: false);

        var items = _subagentOrchestrator.ListByParent(WorkspaceOwnerAccess(), sessionId, includeArchived);
        var views = items
            .Select(link => ToSubagentSummary(link, ResolveSubagentApprovalMode(repo, parent, link.ChildSessionId)))
            .ToArray();
        return ValueTask.FromResult(new ZbaSubagentListResponse(sessionId, views));
    }

    public async ValueTask<ZbaSubagentControlResult> ControlAgentSubagentAsync(
        ConfigurationCaller caller, string sessionId, string childId, ZbaSubagentControlRequest request, string idempotencyKey, CancellationToken ct = default)
    {
        if (_subagentOrchestrator is null || _subagentRepo is null)
            throw new ZbaBackendException(503, "subagents_unavailable", "子代理编排器不可用。");
        if (_subagentControlReceipts.TryGetValue(idempotencyKey, out var cached))
            return cached;

        var action = (request.Action ?? string.Empty).Trim().ToLowerInvariant();
        if (action is not ("send" or "followup" or "steer" or "stop" or "archive"))
            throw new ZbaBackendException(400, "invalid_subagent_action", "不支持的子代理动作。");

        RequireAccessibleSession(sessionId, requireActive: false);
        var link = _subagentRepo.GetByChildId(childId);
        if (link is null || !string.Equals(link.ParentSessionId, sessionId, StringComparison.Ordinal))
            throw new ZbaBackendException(404, "subagent_not_found", "子代理不存在或不属于该父会话。");
        if (link.State == SubagentState.Archived)
            throw new ZbaBackendException(409, "subagent_archived", "子代理已归档，无法继续操作。");

        var ok = await _subagentOrchestrator.ControlAsync(WorkspaceOwnerAccess(), sessionId, childId, action, request.Text, ct).ConfigureAwait(false);
        if (!ok)
            throw new ZbaBackendException(400, "subagent_control_rejected", "子代理控制请求未通过校验。");

        var latest = _subagentRepo.GetByChildId(childId) ?? link;
        var result = new ZbaSubagentControlResult(true, childId, action, SubagentStateCodec.ToDb(latest.State), "ok");
        _subagentControlReceipts[idempotencyKey] = result;
        return result;
    }

    private IAgentSessionRepository RequireAgentSessionRepo()
        => _agentSessions ?? throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent 会话存储不可用。");

    private AgentSessionCoordinator RequireCoordinator()
        => _sessionCoordinator ?? throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent 会话协调器不可用。");

    private AgentSessionRecord RequireAccessibleSession(string sessionId, bool requireActive)
    {
        var repo = RequireAgentSessionRepo();
        AgentSessionRecord? session;
        try
        {
            session = repo.GetSession(WorkspaceOwnerAccess(), sessionId);
        }
        catch (UnauthorizedAccessException)
        {
            throw new ZbaBackendException(403, "scope_not_allowed", "禁止访问非工作台作用域会话。");
        }

        if (session is null)
            throw new ZbaBackendException(404, "session_not_found", "Agent 会话不存在。");
        if (requireActive && session.Status != AgentSessionStatus.Active)
            throw new ZbaBackendException(409, "session_archived", "会话已归档或删除，无法执行该操作。");
        return session;
    }

    private bool IsModelProfileAllowed(string profileId)
    {
        if (_modelProviders is null) return false;
        return _modelProviders().Any(p => p.IsEnabled && string.Equals(p.Id, profileId, StringComparison.Ordinal));
    }

    private static AgentAccessContext WorkspaceOwnerAccess()
        => new(AgentScopeKind.WorkspaceOwner, SchedulerLimits.WorkspaceOwnerScopeKey, IsOwner: true);

    private static void ValidateWorkspaceScopeQuery(string? scopeKind, string? scopeKey)
    {
        if (!string.IsNullOrWhiteSpace(scopeKind)
            && !string.Equals(scopeKind.Trim(), "workspace_owner", StringComparison.Ordinal))
        {
            throw new ZbaBackendException(403, "scope_not_allowed", "ZBA Agent 会话仅限 workspace_owner 作用域。");
        }
        if (!string.IsNullOrWhiteSpace(scopeKey)
            && !string.Equals(scopeKey.Trim(), SchedulerLimits.WorkspaceOwnerScopeKey, StringComparison.Ordinal))
        {
            throw new ZbaBackendException(403, "scope_not_allowed", "scopeKey 必须为 workspace:owner。");
        }
    }

    private static void ValidateLimit(int limit)
    {
        if (limit is < 1 or > AgentRetentionPolicy.MaxRolloutPageLimit)
            throw new ZbaBackendException(400, "invalid_limit", "分页或检索上限应在 1 到 200 之间。");
    }

    private static ZbaBackendException MapCoordinatorFailure(string reasonCode) => reasonCode switch
    {
        "session_busy" => new ZbaBackendException(409, "session_busy", "当前会话正在运行，请改用 steer 或 followup。"),
        "max_active_runs_reached" => new ZbaBackendException(429, "max_active_runs_reached", "活跃 Agent 运行数已达并发上限。"),
        _ => new ZbaBackendException(409, reasonCode, "会话当前无法接受该指令。")
    };

    private static ZbaBackendException MapSessionOperationException(InvalidOperationException ex) => ex.Message switch
    {
        "session_not_found" => new ZbaBackendException(404, "session_not_found", "Agent 会话不存在。"),
        "session_busy_cannot_compact" => new ZbaBackendException(409, "session_busy", "会话运行中，无法执行 Compaction。"),
        "session_not_active" or "invalid_session_transition" => new ZbaBackendException(409, "session_archived", "会话状态不允许当前操作。"),
        _ => new ZbaBackendException(409, "session_conflict", "会话状态冲突。")
    };

    private static ZbaAgentInputListResponse BuildInputList(IAgentSessionRepository repo, string sessionId)
    {
        var items = repo.ListPendingInputs(sessionId)
            .Select(i => new ZbaAgentInputView(
                i.InputId, i.SessionId, AgentInputCodecs.ToDbValue(i.Kind), AgentInputCodecs.ToDbValue(i.State),
                i.SortOrder, ExtractInputText(i.PayloadJson), i.SourceKind, i.ConsumedRunId,
                DateTimeOffset.FromUnixTimeSeconds(Math.Max(i.CreatedUnix, 0)),
                DateTimeOffset.FromUnixTimeSeconds(Math.Max(i.UpdatedUnix, 0))))
            .ToArray();
        return new ZbaAgentInputListResponse(sessionId, items);
    }

    private static string ExtractInputText(string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            return doc.RootElement.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString() ?? string.Empty
                : payloadJson;
        }
        catch { return payloadJson; }
    }

    private static ApprovalGranularity ParseWorkspaceApprovalMode(string? raw)
    {
        if (!AgentSessionCodecs.TryParseGranularity(raw, out var parsed)
            || parsed is not (ApprovalGranularity.ToolLevel or ApprovalGranularity.FullAccess))
        {
            throw new ZbaBackendException(400, "invalid_approval_mode", "不支持的权限模式，仅允许 tool_level 或 full_access。");
        }
        return parsed;
    }

    private static async ValueTask<(string TargetId, string Cwd)> BindTargetForSwitchAsync(
        IExecutionTarget? nextTarget, string targetId, string cwd, CancellationToken ct)
    {
        if (nextTarget is null) return (targetId, cwd);
        try
        {
            var bound = await nextTarget.BindAsync(cwd, ct).ConfigureAwait(false);
            return (bound.TargetId, bound.Cwd);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            throw new ZbaBackendException(503, "execution_target_unavailable", "指定的执行目标当前不可用。");
        }
    }

    private static ZbaAgentSessionSummary ToSummary(AgentSessionRecord s, bool softLimitWarning)
        => new(
            s.SessionId, AgentScopeCodec.ToDbValue(s.ScopeKind), s.ScopeKey, s.Title,
            AgentSessionCodecs.ToDbValue(s.Status), s.IsCurrent, s.ActiveRunId, s.CurrentHeadSeq,
            s.CompactionEpoch, s.RolloutBytes, softLimitWarning, s.TargetId,
            DateTimeOffset.FromUnixTimeSeconds(Math.Max(s.UpdatedUnix, 0)),
            AgentSessionCodecs.ToDbValue(s.ApprovalGranularity),
            s.Cwd);

    private static ZbaAgentRolloutEntryView ToRolloutView(AgentRolloutEntry e)
        => new(
            e.EntryId, e.Seq, AgentRolloutCodecs.ToDbValue(e.Kind), AgentRolloutCodecs.ToDbValue(e.Role),
            e.RunId, e.ToolCallId, e.ToolName, e.ContentText, e.PayloadJson,
            e.ContentBytes, e.Truncated, e.CompactionEpoch, e.SourceSessionId,
            DateTimeOffset.FromUnixTimeSeconds(Math.Max(e.CreatedUnix, 0)));

    private static string ResolveSubagentApprovalMode(
        IAgentSessionRepository repo, AgentSessionRecord parent, string childSessionId)
    {
        if (parent is not
            {
                ScopeKind: AgentScopeKind.WorkspaceOwner,
                Status: AgentSessionStatus.Active,
                ApprovalGranularity: ApprovalGranularity.FullAccess,
            })
        {
            return "tool_level";
        }

        var child = repo.GetSessionInternal(childSessionId);
        return child is
        {
            ScopeKind: AgentScopeKind.Subagent,
            ApprovalGranularity: ApprovalGranularity.FullAccess,
        }
            ? "full_access"
            : "tool_level";
    }

    private static ZbaSubagentSummary ToSubagentSummary(SubagentLink link, string approvalMode)
        => new(
            link.ChildSessionId, link.ParentSessionId, link.Title, SubagentStateCodec.ToDb(link.State),
            link.Delegation.DelegatedTools, link.Delegation.ModelProfileId, link.Delegation.InheritContext,
            link.Progress.LastReportSeq,
            DateTimeOffset.FromUnixTimeSeconds(Math.Max(link.Progress.CreatedUnix, 0)),
            DateTimeOffset.FromUnixTimeSeconds(Math.Max(link.Progress.UpdatedUnix, 0)),
            approvalMode);
}
