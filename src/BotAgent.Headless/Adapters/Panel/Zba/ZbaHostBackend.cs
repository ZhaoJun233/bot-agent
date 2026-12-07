using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using BotAgent.Adapters.Persistence;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Management;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Plugins;
using BotAgent.Domain.Ports;
using BotAgent.Engine.Agent;
using BotAgent.Panel;
using BotAgent.Services;
using BotAgent.Services.Net;
using BotAgent.Services.Permissions;
using BotAgent.Services.Platforms;
using BotAgent.Services.Settings;

namespace BotAgent.Adapters.Panel.Zba;

/// <summary>
/// ZBA 的宿主侧实现：只读投影来自 SettingsBox / 管理能力目录；写路径复用已有的
/// 结构化配置事务与管理动作回执；任务/审批/事件在宿主边界内收口。
/// </summary>
internal sealed partial class ZbaHostBackend : IZbaBackend, IZbaHttpContributions, IAsyncDisposable
{
    public IReadOnlyList<BotAgent.Domain.Plugins.PluginHttpBinding<ConfigurationCaller>> HttpContributions
    {
        get
        {
            var list = new List<BotAgent.Domain.Plugins.PluginHttpBinding<ConfigurationCaller>>
            {
                QuotaHttpContract.Bind<ConfigurationCaller>(ListQuotasAsync, SaveQuotaAsync, FindQuotaAsync),
                ResearchHttpContract.Bind<ConfigurationCaller>(_ => ResearchDiagnostics),
                CreateOpsBinding(),
                CreateDiagnosticsBinding(),
            };
            if (_mcpManaged is not null && _mcpStore is not null)
            {
                list.Add(McpHttpContract.Bind<ConfigurationCaller>(
                    ListMcpServersAsync, SaveMcpServerAsync, DeleteMcpServerAsync, TestMcpServerAsync, ReloadMcpServersAsync));
            }
            if (_roleStore is not null && _roleResolver is not null)
            {
                list.Add(AccessRoleHttpContract.Bind<ConfigurationCaller>(ListAccessRolesAsync, SaveAccessRolesAsync));
            }
            if (_schedulerStore is not null)
            {
                list.Add(SchedulerHttpContract.Bind<ConfigurationCaller>(
                    ListScheduledJobsAsync, SaveScheduledJobAsync, DeleteScheduledJobAsync, ListScheduledRunsAsync));
            }
            if (_todoStore is not null && _todoPorts is not null)
            {
                list.Add(PersonalTodoHttpContract.Bind<ConfigurationCaller>(
                    ListPersonalTodosAsync, SavePersonalTodoAsync, DeletePersonalTodoAsync));
            }
            if (_workspace is not null)
            {
                list.Add(WorkspaceHttpContract.Bind<ConfigurationCaller>(
                    ReadWorkspaceMessagesAsync, SendWorkspaceMessageAsync, ClearWorkspaceMessagesAsync,
                    ReadWorkspaceIdentityAsync, ToggleWorkspaceIdentityAsync));
            }
            return list;
        }
    }

    private readonly SettingsBox _box;
    private readonly SettingsHotReload _hotReload;
    private readonly IManagedCapabilities _capabilities;
    private readonly IPlatformPolicyResolver? _platformPolicies;
    private readonly IAgentSessionStore _sessions;
    private readonly Func<bool> _serverEnabled;
    private readonly ApprovalUseCase? _approvals;
    private readonly IPluginRegistry? _plugins;
    private readonly PanelDto _dto;
    private readonly Func<DateTimeOffset> _now;
    private readonly DateTimeOffset _startedAt;
    private readonly string _version;
    private readonly ZbaEventBuffer _events;
    private readonly ZbaTaskRegistry _tasks;
    private readonly Action<string>? _log;
    private readonly BotAgent.Services.Ops.DatabaseBackupService? _backups;
    private readonly BotAgent.Services.Ops.TurnTraceStore? _traces;
    private readonly Func<(bool MarkdownEnabled, bool MarkdownPermissionDenied)>? _officialRuntimeState;
    private readonly Func<(BotAgent.Domain.Memory.UnifiedMemoryGovernanceSummary Summary, bool AdminConfigured)>? _memoryGovernance;
    private ToolApprovalCoordinator? _toolApprovals;
    private AgentSessionCoordinator? _sessionCoordinator;
    private int _disposed;

    internal ZbaHostBackend(
        SettingsBox box,
        SettingsHotReload hotReload,
        IManagedCapabilities capabilities,
        IAgentSessionStore sessions,
        ZbaTaskRegistry tasks,
        ApprovalUseCase? approvals,
        IPluginRegistry? plugins,
        PanelDto dto,
        Func<bool> serverEnabled,
        Func<DateTimeOffset> now,
        DateTimeOffset startedAt,
        string version,
        ZbaEventBuffer events,
        Action<string>? log = null,
        BotAgent.Adapters.Plugins.PluginMarketService? market = null,
        Func<string, BotAgent.Domain.Model.ModelProviderRoute?>? providerRoute = null,
        BotAgent.Model.ProviderModelDiscovery? discovery = null,
        BotAgent.Services.Conversations.ConversationRegistry? quotaRegistry = null,
        IQuotaOperations? quotaStore = null,
        BotAgent.Services.Ops.DatabaseBackupService? backups = null,
        BotAgent.Services.Ops.TurnTraceStore? traces = null,
        IPlatformPolicyResolver? platformPolicies = null,
        Func<(bool MarkdownEnabled, bool MarkdownPermissionDenied)>? officialRuntimeState = null,
        Func<(BotAgent.Domain.Memory.UnifiedMemoryGovernanceSummary Summary, bool AdminConfigured)>? memoryGovernance = null)
    {
        _box = box;
        _hotReload = hotReload;
        _capabilities = capabilities;
        _platformPolicies = platformPolicies;
        _officialRuntimeState = officialRuntimeState;
        _memoryGovernance = memoryGovernance;
        _sessions = sessions;
        _serverEnabled = serverEnabled;
        _approvals = approvals;
        _plugins = plugins;
        _dto = dto;
        _now = now;
        _startedAt = startedAt;
        _version = version;
        _events = events;
        _log = log;
        _pluginManagement = new ZbaPluginManagement(market, Authorize, ReadConfigurationAsync, SaveConfigurationAsync);
        _providerRoute = providerRoute;
        _discovery = discovery;
        _quotaRegistry = quotaRegistry;
        _quotaStore = quotaStore;
        _backups = backups;
        _traces = traces;
        // 后端承接 registry 的释放责任，保持现有关闭链。
        _tasks = tasks;
    }

    internal ZbaTaskRegistry Tasks => _tasks;

    internal void AttachToolApprovals(ToolApprovalCoordinator? toolApprovals, AgentSessionCoordinator? coordinator)
    {
        _toolApprovals = toolApprovals;
        _sessionCoordinator = coordinator;
    }

    internal void EmitToolApprovalWaiting(ToolSuspensionState suspension)
        => _events.Append("agent.tool.approval.waiting", suspension.SessionId, "waiting", null, suspension.ToolId, _now());

    /// <summary>
    /// 只读轨迹投影：只出形状（轮次/耗时/token/命中/未知轮数），**不带会话 key 与正文**。
    /// 单轮缓存用量为 null 时保持 null，由面板显示"未知"，不要折成 0。
    /// </summary>
    public ValueTask<ZbaTracePage> ListTracesAsync(
        ConfigurationCaller caller, int limit, CancellationToken ct = default)
    {
        var traces = _traces;
        if (traces is null)
            throw new ZbaBackendException(503, "traces_unavailable", "轨迹存储不可用。");

        var bounded = Math.Clamp(limit, 1, 200);
        var items = traces.Recent(bounded)
            .Select(trace => new ZbaTraceSummary(
                trace.RunId,
                trace.Outcome,
                trace.StartedAt,
                trace.TotalMs,
                trace.PromptTokens,
                trace.CompletionTokens,
                trace.FallbackHops,
                trace.CachedPromptTokens,
                trace.CacheWriteTokens,
                trace.CacheUsageUnknown,
                trace.Nodes.Select(node => new ZbaTraceNode(
                    node.Kind.ToString(),
                    node.Status,
                    node.DurationMs,
                    node.ToolId,
                    node.ReasonCode,
                    node.Count)).ToArray()))
            .ToArray();
        var cache = new ZbaTraceCacheUsage(
            traces.DoneCount,
            traces.ActiveCount,
            BotAgent.Services.Ops.TurnTraceStore.Capacity,
            traces.CachedPromptTokensTotal,
            traces.CacheWriteTokensTotal,
            traces.CacheUnknownTurnsTotal);
        return ValueTask.FromResult(new ZbaTracePage(items, cache));
    }

    public ValueTask<ZbaHealth> GetHealthAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var disposed = Volatile.Read(ref _disposed) != 0;
        return ValueTask.FromResult(new ZbaHealth(
            disposed ? "unhealthy" : "ok",
            Ready: !disposed,
            Configured: false,
            ZbaContract.Version,
            _now()));
    }

    public async ValueTask<ZbaStatus> GetStatusAsync(ConfigurationCaller caller, CancellationToken ct = default)
    {
        var now = _now();
        var components = new List<ZbaComponent>();
        ManagedPage page;
        try
        {
            page = await _capabilities.ListAsync(caller,
                new ManagedPageRequest(null, ZbaContract.MaxCapabilityPageSize, null), ct)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            page = new ManagedPage(ManagedResultCode.Unknown, ImmutableArray<ManagedDescriptor>.Empty, null, string.Empty);
            _events.AppendError("capabilities", exception.GetType().Name, now);
        }

        if (page.Code != ManagedResultCode.Ok)
        {
            components.Add(new ZbaComponent("capabilities", "subsystem", "capability-catalog",
                "faulted", false, page.Code.ToString(), now));
        }
        else
        {
            foreach (var descriptor in page.Items) components.Add(Map(descriptor, now));
        }

        if (_plugins is not null)
        {
            var seen = components.Select(component => component.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var plugin in _plugins.GetAll())
            {
                var id = "plugin:" + plugin.Id;
                if (!seen.Add(id)) continue;
                components.Add(new ZbaComponent(id, "plugin", "plugin",
                    plugin.IsEnabled ? "running" : "disabled", plugin.IsEnabled, null, now));
            }
        }

        var counts = _tasks.Counts();
        components.Add(new ZbaComponent("agent-tasks", "task", "agent-tasks",
            counts.Active > 0 ? "running" : "idle", true, $"{counts.Active}/{counts.Total}", now));

        // 每日热备状态（#121）：过期/失败时面板顶部会亮红条 —— 这里给出结论，前端不自己算日期。
        if (PanelStatusFacts.BuildBackupComponent(_backups, now) is { } backupComponent) components.Add(backupComponent);

        if (_memoryGovernance is not null)
        {
            try
            {
                if (_memoryGovernance.Invoke() is { } memoryGov)
                {
                    var s = memoryGov.Summary;
                    var state = s.Faulted ? "faulted" : s.Enabled ? "enabled" : "disabled";
                    var detail = $"confirmed={s.ConfirmedCount};pending={s.PendingCount};suppressed={s.SuppressionCount};admin={(memoryGov.AdminConfigured ? 1 : 0)};rev={s.Revision}";
                    components.Add(new ZbaComponent("unified-memory", "governance", "统一记忆治理", state, !s.Faulted, detail, now));
                }
            }
            catch (Exception exception)
            {
                _events.AppendError("unified-memory", exception.GetType().Name, now);
                components.Add(new ZbaComponent("unified-memory", "governance", "统一记忆治理",
                    "faulted", false, "governance_query_failed", now));
            }
        }

        var configuration = await ReadConfigurationQuietAsync(caller, ct).ConfigureAwait(false);
        var faulted = components.Any(component => component.State is "faulted" or "error");
        var ready = page.Code == ManagedResultCode.Ok && !faulted;
        return new ZbaStatus(
            ready ? "ready" : "degraded",
            ready,
            _version,
            _startedAt,
            now,
            configuration?.Version.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            configuration?.LatestApplyState.ToString().ToLowerInvariant() ?? "unknown",
            components,
            _events.RecentErrors());
    }

    public ValueTask<ZbaSessionPage> ListSessionsAsync(
        ConfigurationCaller caller, string sourceKey, int limit, string? cursor, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var offset = 0;
        if (cursor is not null
            && (!int.TryParse(cursor, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out offset) || offset < 0))
        {
            throw new ZbaBackendException(400, "invalid_cursor", "游标无效。");
        }

        var sessions = _sessions.List(sourceKey);
        var items = sessions.Skip(offset).Take(limit)
            .Select(session => Project(sourceKey, session))
            .ToArray();
        var next = offset + items.Length < sessions.Count
            ? (offset + items.Length).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : null;
        return ValueTask.FromResult(new ZbaSessionPage(sourceKey, items, next));
    }

    public ValueTask<ZbaSessionEnsureResult> EnsureSessionAsync(
        ConfigurationCaller caller, string sourceKey, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!_serverEnabled())
            throw new ZbaBackendException(409, "server_agent_disabled", "服务器内置 agent 未启用。");

        var before = _sessions.FindCurrent(sourceKey, "server");
        var session = _sessions.EnsureCurrent(sourceKey, "server");

        // created 只表示“本次观察到的当前会话变了”，不是强一致事实（并发 ensure 时可被另一个调用者抢先）。
        var created = before is null || before.Id != session.Id;
        return ValueTask.FromResult(new ZbaSessionEnsureResult(Project(sourceKey, session), created));
    }

    private ZbaSessionSummary Project(string sourceKey, AgentSession session) => new(
        session.Id,
        session.Name,
        session.Backend,
        _sessions.IsCurrent(sourceKey, session),
        session.Turns,
        session.History.Sum(entry => entry.Text.Length),
        session.CreatedAt,
        session.UpdatedAt,
        session.AutoNamed);

    public ValueTask<ManagedPage> ListCapabilitiesAsync(
        ConfigurationCaller caller, ManagedPageRequest request, CancellationToken ct = default)
        => _capabilities.ListAsync(caller, request, ct);

    public async ValueTask<ManagedInspectResult> InspectCapabilityAsync(
        ConfigurationCaller caller, ManagedObjectKey key, CancellationToken ct = default)
    {
        var result = await _capabilities.InspectAsync(caller, key, ct).ConfigureAwait(false);
        if (result.Code != ManagedResultCode.Ok || result.Descriptor?.Key != key
            || key is not ManagedObjectKey.Driver driver
            || driver.Key.PlatformId != Domain.Platforms.PlatformId.QqOfficial) return result;
        ct.ThrowIfCancellationRequested();
        var policy = _platformPolicies?.Resolve(new(driver.Key.PlatformId, driver.Key.AccountScope, driver.Key.InstanceId));
        var snapshot = _officialRuntimeState is { } readRuntime
            ? ProjectOfficialWithRuntime(policy, _now(), readRuntime())
            : OfficialMessagingCapabilities.Project(policy, _now());
        return result with { Messaging = snapshot };
    }

    private static MessagingCapabilitySnapshot ProjectOfficialWithRuntime(
        EffectivePlatformPolicy? policy, DateTimeOffset observedAt, (bool MarkdownEnabled, bool MarkdownPermissionDenied) state)
        => OfficialMessagingCapabilities.ProjectWithRuntime(policy, observedAt, state.MarkdownEnabled, state.MarkdownPermissionDenied);

    public async ValueTask<ManagedValidationResult> ValidateCapabilityAsync(
        ConfigurationCaller caller, ZbaConfigurationValidationRequest request, CancellationToken ct = default)
    {
        var (converted, owned) = ZbaSecretEdits.ConvertSecrets(request.Secrets);
        try
        {
            using var scope = Authorize(caller, ConfigurationAccess.ValidateConfiguration);
            var validation = new ConfigurationValidationRequest(
                request.ContractRevision, request.ExpectedVersion, request.Changes, converted);
            return await _capabilities.ValidateAsync(caller, validation, ct).ConfigureAwait(false);
        }
        finally
        {
            foreach (var input in owned) input.Dispose();
        }
    }

    public async ValueTask<ManagedOperationResult> ExecuteCapabilityAsync(
        ConfigurationCaller caller, ManagedExecuteRequest request, CancellationToken ct = default)
    {
        var result = await _capabilities.ExecuteAsync(caller, request, ct).ConfigureAwait(false);
        if (result.Code == ManagedResultCode.Ok)
        {
            _events.Append("capability.executed", null, result.Receipt?.State.ToString().ToLowerInvariant(),
                request.ExpectedDescriptorRevision, result.Receipt?.ErrorCode, _now());
        }
        else
        {
            _events.AppendError("capability", result.Code.ToString(), _now());
        }

        return result;
    }

    public ValueTask<ManagedOperationResult> QueryCapabilityAsync(
        ConfigurationCaller caller, ManagedOperationKey key, CancellationToken ct = default)
        => _capabilities.QueryAsync(caller, key, ct);

    public ValueTask<ManagedCancellationResult> CancelCapabilityAsync(
        ConfigurationCaller caller, ManagedOperationKey key, CancellationToken ct = default)
        => _capabilities.CancelAsync(caller, key, ct);

    public async ValueTask<ConfigurationReadResult> ReadConfigurationAsync(
        ConfigurationCaller caller, ConfigurationReadKind kind, CancellationToken ct = default)
    {
        using var scope = Authorize(caller, ConfigurationAccess.ReadOverview);
        return await _hotReload.ReadConfigurationAsync(kind, ct).ConfigureAwait(false);
    }

    public async ValueTask<ConfigurationSaveResult> SaveConfigurationAsync(
        ConfigurationCaller caller, ZbaConfigurationSaveRequest request, CancellationToken ct = default)
    {
        var (converted, owned) = ZbaSecretEdits.ConvertSecrets(request.Secrets);
        try
        {
            using var scope = Authorize(caller, ConfigurationAccess.SaveConfiguration);
            var save = new ConfigurationSaveRequest(
                request.ContractRevision, request.ExpectedVersion, request.Key, request.Changes, converted);
            var result = await _hotReload.SaveConfigurationAsync(save, ct).ConfigureAwait(false);
            ZbaConfigurationEvents.Append(_events, result, _now());

            return result;
        }
        finally
        {
            foreach (var input in owned) input.Dispose();
        }
    }

    public async ValueTask<ConfigurationFindResult> FindConfigurationAsync(
        ConfigurationCaller caller, ConfigurationOperationKey key, CancellationToken ct = default)
    {
        using var scope = Authorize(caller, ConfigurationAccess.SaveConfiguration);
        var outcome = await _hotReload.FindConfigurationAsync(key, ct).ConfigureAwait(false);
        return outcome.ConfigurationResult;
    }

    public ValueTask<ZbaTaskAccepted> SubmitTaskAsync(
        ConfigurationCaller caller, ZbaTaskSubmission submission, string idempotencyKey, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_tasks.Submit(submission, idempotencyKey, out _));
    }

    public ValueTask<ZbaTaskPage> ListTasksAsync(
        ConfigurationCaller caller, int limit, string? cursor, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_tasks.List(limit, cursor));
    }

    public ValueTask<ZbaTaskSummary?> GetTaskAsync(
        ConfigurationCaller caller, string id, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_tasks.Get(id));
    }

    public ValueTask<ZbaTaskResult?> GetTaskResultAsync(
        ConfigurationCaller caller, string id, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_tasks.GetResult(id));
    }

    public ValueTask<ZbaTaskFindResult> FindTaskAsync(
        ConfigurationCaller caller, string idempotencyKey, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_tasks.Find(idempotencyKey));
    }

    public ValueTask<ZbaTaskCancelResult> CancelTaskAsync(
        ConfigurationCaller caller, string id, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_tasks.Cancel(id));
    }

    public ValueTask<IReadOnlyList<ZbaApprovalSummary>> ListApprovalsAsync(
        ConfigurationCaller caller, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        List<ZbaApprovalSummary> items = [];
        var policyVersion = _approvals?.Capabilities.Policy.PolicyVersion ?? 0;
        var toolWaiting = _toolApprovals?.ListWaiting() ?? [];
        var toolRequestIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var suspension in toolWaiting)
        {
            toolRequestIds.Add(suspension.ApprovalRequestId);
        }

        if (_approvals is not null)
        {
            foreach (var request in _approvals.PendingApprovals())
            {
                // Tool-level suspensions allocate their RequestId in the shared ApprovalStore;
                // emit only the tool_level projection below so callers never see duplicate entries.
                if (toolRequestIds.Contains(request.RequestId) || _toolApprovals?.Find(request.RequestId) is not null)
                    continue;
                items.Add(new ZbaApprovalSummary(
                    request.RequestId,
                    request.ToolId,
                    request.Summary,
                    _dto.Mask(request.ConversationKey),
                    request.ExpiresAt,
                    request.PolicyVersion));
            }
        }

        // #137：任务级待批单也在同一个列表里 —— 调用方不需要知道“这次是 QQ 会话审批还是任务审批”。
        // 会话一栏用 task:<id> 标明它不属于任何聊天会话（不脱敏：里面只有任务号）。
        foreach (var (taskId, approval) in _tasks.PendingApprovals())
        {
            items.Add(new ZbaApprovalSummary(
                approval.RequestId,
                approval.ToolId,
                approval.Summary,
                $"task:{taskId}",
                approval.ExpiresAt,
                policyVersion,
                Granularity: "task_pre_gate"));
        }

        foreach (var suspension in toolWaiting)
        {
            var parentSessionId = _agentSessions?.GetSessionInternal(suspension.SessionId)?.ParentSessionId;
            items.Add(new ZbaApprovalSummary(
                suspension.ApprovalRequestId,
                suspension.ToolId,
                $"{suspension.ToolId} (session:{suspension.SessionId})",
                $"session:{suspension.SessionId}",
                DateTimeOffset.FromUnixTimeSeconds(suspension.ExpiresUnix),
                suspension.PolicyVersion,
                Granularity: "tool_level",
                SessionId: suspension.SessionId,
                SuspensionId: suspension.SuspensionId,
                ParentSessionId: parentSessionId));
        }

        return ValueTask.FromResult<IReadOnlyList<ZbaApprovalSummary>>(items);
    }

    public async ValueTask<ZbaApprovalDecisionResult> DecideApprovalAsync(
        ConfigurationCaller caller, string requestId, bool approve, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_approvals is null) throw new ZbaBackendException(503, "approvals_unavailable", "审批组件不可用。");
        var isTaskApproval = _tasks.HasApproval(requestId);
        var toolSuspension = _toolApprovals?.Find(requestId);
        if (!_box.Current.EnableApprovals && (!isTaskApproval || toolSuspension is not null))
            throw new ZbaBackendException(403, "approvals_disabled", "人工审批总开关是关的。");

        bool ok;
        string reason;
        if (toolSuspension is not null && _toolApprovals is not null)
        {
            // Route tool-level suspensions directly before ApprovalUseCase.PanelDecide, which requires a
            // platform source lease and would otherwise return source_unavailable before reaching this branch.
            var toolDecision = _sessionCoordinator is not null
                ? await _sessionCoordinator.DecideAndResumeToolSuspensionAsync(
                    toolSuspension.SuspensionId, approve, caller.SubjectId ?? "zba", "owner", isLiveApprover: true, null, ct).ConfigureAwait(false)
                : _toolApprovals.DecideAndConsume(
                    toolSuspension.SuspensionId, approve, caller.SubjectId ?? "zba", "owner", isLiveApprover: true);
            ok = toolDecision.Ok;
            reason = toolDecision.ReasonCode;
        }
        else
        {
            (ok, reason) = _box.Current.EnableApprovals
                ? _approvals.PanelDecide(requestId, approve)
                : (false, "unknown_request");
            if (!ok && reason == "unknown_request")
            {
                // #137：任务级待批单不在 ApprovalUseCase 的租约表里（任务没有 QQ 平台来源，
                // PanelDecide 只会报 source_unavailable/unknown_request），落到任务运行时自己的入口。
                switch (_tasks.DecideApproval(requestId, approve))
                {
                    case AgentTaskApprovalDecision.Approved:
                        (ok, reason) = (true, "approved");
                        break;
                    case AgentTaskApprovalDecision.Rejected:
                        (ok, reason) = (true, "rejected");
                        break;
                    case AgentTaskApprovalDecision.Expired:
                        (ok, reason) = (false, "approval_expired");
                        break;
                    case AgentTaskApprovalDecision.NotPending:
                        (ok, reason) = (false, "approval_not_pending");
                        break;
                    case AgentTaskApprovalDecision.Disposed:
                        (ok, reason) = (false, "disposed");
                        break;
                }
            }
        }
        // #117：事件里的 state 如实反映失败原因（以前无论 expired / 越权 / 租约失效 / 未知编号
        // 一律写成 "rejected"，事后翻事件流分不出“被人拒绝”和“根本没等到人”）。
        var state = ok
            ? (approve ? "approved" : "rejected")
            : reason switch
            {
                "expired" => "expired",
                "stale_policy" => "stale_policy",
                "not_an_approver" => "not_an_approver",
                "unknown_request" => "unknown_request",
                "approval_not_pending" => "approval_not_pending",
                "approval_expired" => "approval_expired",
                "approval_lost_on_restart" => "approval_lost_on_restart",
                "disposed" => "disposed",
                "source_retired" => "source_retired",
                "source_unavailable" => "source_unavailable",
                _ => "rejected"
            };
        _events.Append("approval.decided", null, state, null, reason, _now());
        if (!ok) _events.AppendError("approval", reason, _now());
        return new ZbaApprovalDecisionResult(ok, approve ? "approve" : "reject", reason);
    }

    public ValueTask<ZbaEventPage> ReadEventsAsync(
        ConfigurationCaller caller, long after, int limit, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_events.Read(after, limit, _now()));
    }

    private async ValueTask<ConfigurationReadResult?> ReadConfigurationQuietAsync(
        ConfigurationCaller caller, CancellationToken ct)
    {
        try
        {
            using var scope = Authorize(caller, ConfigurationAccess.ReadOverview);
            var result = await _hotReload.ReadConfigurationAsync(ConfigurationReadKind.Overview, ct).ConfigureAwait(false);
            return result.Code == ConfigurationResultCode.Ok ? result : null;
        }
        catch
        {
            return null;
        }
    }

    private IDisposable Authorize(ConfigurationCaller caller, ConfigurationAccess required)
    {
        if (caller.AuthorityId != "zba" || caller.ResourceId != "bot" || (caller.Access & required) != required)
            throw new ZbaBackendException(403, "forbidden", "管理权限不足。");
        return _hotReload.ConfigurationAuthorization.Enter(caller,
            () => caller.AuthorityId == "zba" && caller.ResourceId == "bot"
                  && (caller.Access & required) == required);
    }

    private static string CallerScope(ConfigurationCaller caller) => ZbaCallerAuthorization.Scope(caller);

    private static ZbaComponent Map(ManagedDescriptor descriptor, DateTimeOffset now)
    {
        var (id, kind) = descriptor.Key switch
        {
            ManagedObjectKey.Driver driver => (
                $"driver:{driver.Key.PlatformId}/{driver.Key.AccountScope}/{driver.Key.InstanceId}", "driver"),
            ManagedObjectKey.Plugin plugin => ($"plugin:{plugin.Key.Value}", "plugin"),
            ManagedObjectKey.Provider provider => ($"provider:{provider.Key.Value}", "provider"),
            ManagedObjectKey.Device device => ($"device:{device.Key.Value}", "device"),
            ManagedObjectKey.Mcp mcp => ($"mcp:{mcp.RegisteredId}", "mcp"),
            _ => ("unknown", "unknown")
        };
        var available = descriptor.RuntimeState == ManagedRuntimeState.Running
            || descriptor.Key is ManagedObjectKey.Provider && descriptor.CredentialConfigured && descriptor.DesiredEnabled != false;
        var reason = descriptor.ErrorCode;
        var credentialRequired = descriptor.Key switch
        {
            ManagedObjectKey.Driver driver => PlatformId.Normalize(driver.Key.PlatformId) is PlatformId.QqOfficial or PlatformId.Feishu,
            ManagedObjectKey.Plugin or ManagedObjectKey.Mcp => false,
            _ => true
        };
        if (reason is null && descriptor.CredentialConfigured == false && credentialRequired)
            reason = "credential_missing";
        return new ZbaComponent(id, kind, kind, descriptor.RuntimeState.ToString().ToLowerInvariant(),
            available, reason, now);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _workspace?.Dispose();
        await _tasks.DisposeAsync().ConfigureAwait(false);
    }
}
