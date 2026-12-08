using System.Collections.Immutable;
using System.Text.Json.Serialization;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Management;

namespace BotAgent.Panel;

/// <summary>ZBA v1 的稳定契约版本。客户端用 meta 端点核对，不匹配时不得发起写操作。</summary>
public static class ZbaContract
{
    public const string Version = "zba-1.0";
    public const int MaxBodyBytes = 1024 * 1024;
    public const int MaxPromptChars = 32_000;
    public const int MaxPageSize = 200;
    public const int MaxCapabilityPageSize = 100;
    public const int DefaultPageSize = 50;

    /// <summary>运行日志页的环形缓冲上限，也是 logs 端点 <c>limit</c> 的上界。</summary>
    public const int MaxLogEntries = 600;
}

public sealed record ZbaOptions
{
    public required string? AdminToken { get; init; }
    public required string? ReadToken { get; init; }

    /// <summary>
    /// 默认关闭。仅在明确的本机开发场景打开；打开时回环地址视为管理员，
    /// 与“无凭据一律拒绝”的默认姿态分开记录。
    /// </summary>
    public bool AllowLoopbackWithoutToken { get; init; }

    public int MaxBodyBytes { get; init; } = ZbaContract.MaxBodyBytes;
}

public enum ZbaScope
{
    Read = 0,
    Admin = 1
}

public sealed record ZbaPrincipal(ZbaScope Scope, string Subject, bool Loopback)
{
    public override string ToString() => "ZbaPrincipal";
}

public sealed record ZbaRouteInfo(
    string Method,
    string Template,
    ZbaScope Scope,
    bool Public,
    string OperationId,
    string Summary,
    string? RequestSchema,
    string ResponseSchema)
{
    public override string ToString() => OperationId;
}

public sealed record ZbaRequest(
    string Method,
    string Path,
    string QueryString,
    IReadOnlyDictionary<string, string> Headers,
    byte[] Body,
    string? RemoteAddress)
{
    public override string ToString() => Method + " " + Path;
}

public sealed record ZbaResponse(
    int Status,
    string ContentType,
    byte[] Body,
    IReadOnlyDictionary<string, string> Headers)
{
    public override string ToString() => Status.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

public sealed record ZbaHealth(
    string Status,
    bool Ready,
    bool Configured,
    string ContractVersion,
    DateTimeOffset CheckedAt);

public sealed record ZbaComponent(
    string Id,
    string Kind,
    string DisplayName,
    string State,
    bool Available,
    string? ReasonCode,
    DateTimeOffset? UpdatedAt);

public sealed record ZbaErrorSummary(DateTimeOffset At, string Scope, string Code);

public sealed record ZbaStatus(
    string State,
    bool Ready,
    string Version,
    DateTimeOffset StartedAt,
    DateTimeOffset UpdatedAt,
    string? ConfigurationVersion,
    string ConfigurationApplyState,
    IReadOnlyList<ZbaComponent> Components,
    IReadOnlyList<ZbaErrorSummary> RecentErrors);

public sealed record ZbaMeta(
    string ContractVersion,
    string ServerVersion,
    string Authentication,
    IReadOnlyList<string> Scopes,
    bool Sse,
    bool McpManagement,
    bool DockerManagement,
    int MaxBodyBytes,
    string InstanceId,
    IReadOnlyList<string> Features);

/// <summary>
/// 服务器执行会话的安全投影：只给 id、显示名、状态与形状（轮数/历史长度），
/// 不返回历史正文、流水或工具结果。
/// </summary>
public sealed record ZbaSessionSummary(
    string Id,
    string Name,
    string Backend,
    bool Current,
    int Turns,
    int HistoryChars,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool AutoNamed)
{
    public override string ToString() => "ZbaSessionSummary";
}

public sealed record ZbaSessionPage(
    string SourceKey,
    IReadOnlyList<ZbaSessionSummary> Items,
    string? NextCursor);

public sealed record ZbaSessionEnsureRequest([property: JsonRequired] string SourceKey);

public sealed record ZbaSessionEnsureResult(ZbaSessionSummary Session, bool Created);

public sealed record ZbaConfigurationReadRequest([property: JsonRequired] ConfigurationReadKind Kind);

public sealed record ZbaConfigurationFindRequest([property: JsonRequired] ConfigurationOperationKey Key);

public sealed record ZbaCapabilityInspectRequest([property: JsonRequired] ManagedObjectKey Key);

/// <summary>
/// 秘密编辑的目标是“固定槽位”或“已登记凭据键”二者之一：两个字段都可选，但必须恰好给出一个。
/// 形状保持封闭（<see cref="ZbaJson.Wire" /> 拒绝未知字段）；真正的目标校验在
/// <see cref="ZbaRules.ValidateSecrets" />。
/// </summary>
public sealed record ZbaSecretEdit(
    [property: JsonRequired] SecretEditKind Kind,
    WritableSecretSlot? Slot,
    string? CredentialKey,
    string? Value);

/// <summary>
/// 请求侧的秘密编辑用独立闭包形状，不反序列化 Core 的 <see cref="SecretEdit" />
/// （它的转换器只允许宿主侧构造，禁止任何网络输入直接变成 SensitiveInput）。
/// </summary>
public sealed record ZbaConfigurationSaveRequest(
    [property: JsonRequired] string ContractRevision,
    [property: JsonRequired] ConfigurationVersion ExpectedVersion,
    [property: JsonRequired] ConfigurationOperationKey Key,
    [property: JsonRequired] ConfigurationPatch Changes,
    [property: JsonRequired] IReadOnlyList<ZbaSecretEdit> Secrets)
{
    public override string ToString() => "ZbaConfigurationSaveRequest";
}

public sealed record ZbaConfigurationValidationRequest(
    [property: JsonRequired] string ContractRevision,
    [property: JsonRequired] ConfigurationVersion ExpectedVersion,
    [property: JsonRequired] ConfigurationPatch Changes,
    [property: JsonRequired] IReadOnlyList<ZbaSecretEdit> Secrets)
{
    public override string ToString() => "ZbaConfigurationValidationRequest";
}

public enum ZbaTaskState
{
    Queued = 0,
    Running = 1,
    WaitingApproval = 2,
    Succeeded = 3,
    Failed = 4,
    CancelRequested = 5,
    Cancelled = 6,
    Unknown = 7
}

public sealed record ZbaTaskSubmission(
    [property: JsonRequired] string SourceKey,
    [property: JsonRequired] string SessionId,
    [property: JsonRequired] string Prompt,
    [property: JsonRequired] string Target,
    [property: JsonRequired] int TimeoutSeconds,
    string[]? ToolScope = null)
{
    public override string ToString() => "ZbaTaskSubmission";
}

public sealed record ZbaTaskAccepted(string Id, ZbaTaskState State, DateTimeOffset AcceptedAt);

public sealed record ZbaTaskSummary(
    string Id,
    ZbaTaskState State,
    string Target,
    string SessionId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    long? DurationMs,
    int? ToolCalls,
    string? ErrorCode,
    bool CancellationRequested)
{
    public override string ToString() => "ZbaTaskSummary";
}

public sealed record ZbaTaskPage(IReadOnlyList<ZbaTaskSummary> Items, string? NextCursor);

/// <summary>
/// 任务结果的安全投影：只对 <c>panel:</c> 源的成功任务返回有界摘要；
/// 不返回 prompt、工具载荷或模型隐藏推理。
/// </summary>
public sealed record ZbaTaskResult(
    string Id,
    ZbaTaskState State,
    DateTimeOffset UpdatedAt,
    bool Available,
    string? ReasonCode,
    string? Summary,
    bool SummaryTruncated,
    int SummaryChars,
    int? ToolCalls,
    long? DurationMs,
    string? ErrorCode)
{
    public override string ToString() => "ZbaTaskResult";
}

public sealed record ZbaTaskFindRequest([property: JsonRequired] string Key);

/// <summary>
/// 按提交幂等键核对结果。Code 为 found / expired / accepted_unknown / unknown；
/// 后两者只给受理时的任务 id 与时间，不给 prompt 或结果。
/// </summary>
public sealed record ZbaTaskFindResult(
    string Code,
    string InstanceId,
    ZbaTaskSummary? Task,
    string? TaskId,
    DateTimeOffset? AcceptedAt)
{
    public override string ToString() => "ZbaTaskFindResult";
}

public sealed record ZbaTaskCancelResult(ZbaTaskState State, bool CancellationRequested, string Outcome);

public sealed record ZbaApprovalSummary(
    string Id,
    string ToolId,
    string Summary,
    string Session,
    DateTimeOffset ExpiresAt,
    int PolicyVersion,
    string? Granularity = null,
    string? SessionId = null,
    string? SuspensionId = null,
    string? ParentSessionId = null)
{
    public override string ToString() => "ZbaApprovalSummary";
}

public sealed record ZbaApprovalDecision([property: JsonRequired] bool Approve);

public sealed record ZbaApprovalDecisionResult(bool Ok, string Decision, string ReasonCode);

public sealed record ZbaEvent(
    long Sequence,
    string Type,
    DateTimeOffset At,
    string? TaskId,
    string? State,
    string? Version,
    string? ReasonCode);

public sealed record ZbaEventPage(
    IReadOnlyList<ZbaEvent> Items,
    long NextSequence,
    bool ResyncRequired,
    DateTimeOffset GeneratedAt);

/// <summary>
/// 一轮的节点形状：只有种类/状态/耗时/工具号/原因码与计数，**不含任何会话内容**。
/// </summary>
public sealed record ZbaTraceNode(
    string Kind,
    string Status,
    int DurationMs,
    string? ToolId = null,
    string? ReasonCode = null,
    int? Count = null);

/// <summary>
/// 一轮轨迹的只读投影。刻意**不暴露会话 key 与消息正文**：轨迹页只回答"这轮多久、多少 token、命中多少"。
/// 缓存用量是三态：<c>CachedPromptTokens</c> 为 null 或 <c>CacheUsageUnknown</c> 为 true 表示供应商没报，
/// 面板必须把"未知"与"0 命中"分开显示。
/// </summary>
public sealed record ZbaTraceSummary(
    string RunId,
    string Outcome,
    DateTimeOffset StartedAt,
    int TotalMs,
    int PromptTokens,
    int CompletionTokens,
    int FallbackHops,
    int? CachedPromptTokens,
    int? CacheWriteTokens,
    bool CacheUsageUnknown,
    IReadOnlyList<ZbaTraceNode> Nodes);

/// <summary>进程级缓存用量合计：未知轮数是独立一列，不能并进 0 命中。</summary>
public sealed record ZbaTraceCacheUsage(
    int DoneTurns,
    int ActiveTurns,
    int Capacity,
    long CachedPromptTokens,
    long CacheWriteTokens,
    long CacheUnknownTurns);

/// <summary>轨迹页数据：最近若干轮的形状 + 进程级合计。</summary>
public sealed record ZbaTracePage(
    IReadOnlyList<ZbaTraceSummary> Items,
    ZbaTraceCacheUsage Cache);

/// <summary>
/// 一条运行日志的安全摘要。原文（发言、昵称、路径、URL、凭据）永不出现：
/// <c>Source</c> 只取固定组件白名单，<c>Message</c> 只取固定摘要文案；
/// 无法安全分类时 <c>Message</c> 仅为「已隐藏」占位（含原字符数）并置 <c>Redacted</c>。
/// </summary>
public sealed record ZbaLogEntry(
    long Time,
    string Level,
    string Source,
    string Message,
    bool Redacted)
{
    public override string ToString() => "ZbaLogEntry";
}

/// <summary>日志页：<see cref="Capacity"/> 是环形缓冲上限，items 最新在前。</summary>
public sealed record ZbaLogPage(IReadOnlyList<ZbaLogEntry> Items, int Capacity);

public sealed record ZbaError(string Code, string Message, string? Reason = null, int? BackendCode = null);

public sealed record ZbaErrorBody(ZbaError Error);

/// <summary>宿主适配层发现请求不可满足时抛出；ZBA 只返回安全的状态码/原因码，不转发异常原文。</summary>
public sealed class ZbaBackendException : Exception
{
    public ZbaBackendException(int status, string code, string message, string? reason = null)
        : base(message)
    {
        Status = status;
        Code = code;
        Reason = reason;
    }

    public int Status { get; }
    public string Code { get; }
    public string? Reason { get; }
}

/// <summary>
/// 宿主实现的能力面。ZBA 不直接访问数据库、配置仓储或协议端；
/// 所有调用都经过 Core 契约或这里定义的只读投影。
/// </summary>
public interface IZbaBackend
{
    ValueTask<ZbaOperationFindResult> FindOperationAsync(ConfigurationCaller caller, ZbaOperationFindRequest request, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "operation_recovery_unavailable", "Operation recovery is unavailable.");
    ValueTask<ZbaQuotaPage> ListQuotasAsync(ConfigurationCaller caller, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "quota_management_unavailable", "Quota management is unavailable.");
    ValueTask<ZbaQuotaSaveResult> SaveQuotaAsync(ConfigurationCaller caller, ZbaQuotaSaveRequest request, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "quota_management_unavailable", "Quota management is unavailable.");
    ValueTask<ZbaQuotaFindResult> FindQuotaAsync(ConfigurationCaller caller, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "quota_management_unavailable", "Quota management is unavailable.");
    ValueTask<ZbaPluginUiSession> OpenPluginUiSessionAsync(ConfigurationCaller caller, string pluginId, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "plugin_ui_unavailable", "Plugin UI delivery is unavailable.");
    ValueTask<ZbaPluginUiSessionClosed> ClosePluginUiSessionAsync(ConfigurationCaller caller, string pluginId, string sessionId, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "plugin_ui_unavailable", "Plugin UI delivery is unavailable.");
    ValueTask<ZbaPluginUiAssetResult> ReadPluginUiAssetAsync(string pluginId, string releaseSha, string ticket, string assetPath, bool authenticatedCaller, CancellationToken ct = default)
        => ValueTask.FromResult(new ZbaPluginUiAssetResult(404, "application/json; charset=utf-8", Array.Empty<byte>(), "plugin_ui_asset_not_found", null, "no-store"));
    ValueTask<ZbaPluginBundlePreview> PreviewPluginBundleAsync(ConfigurationCaller caller, ZbaPluginBundlePreviewRequest request, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "plugin_marketplace_unavailable", "Plugin bundle lifecycle is unavailable.");
    ValueTask<ZbaPluginOperationResult> ApplyPluginBundleAsync(ConfigurationCaller caller, ZbaPluginBundleApplyRequest request, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "plugin_marketplace_unavailable", "Plugin bundle lifecycle is unavailable.");

    ValueTask<ZbaHealth> GetHealthAsync(CancellationToken ct = default);

    ValueTask<ZbaStatus> GetStatusAsync(ConfigurationCaller caller, CancellationToken ct = default);

    ValueTask<ZbaSessionPage> ListSessionsAsync(
        ConfigurationCaller caller, string sourceKey, int limit, string? cursor, CancellationToken ct = default);

    ValueTask<ZbaSessionEnsureResult> EnsureSessionAsync(
        ConfigurationCaller caller, string sourceKey, CancellationToken ct = default);

    ValueTask<ManagedPage> ListCapabilitiesAsync(
        ConfigurationCaller caller, ManagedPageRequest request, CancellationToken ct = default);

    ValueTask<ManagedInspectResult> InspectCapabilityAsync(
        ConfigurationCaller caller, ManagedObjectKey key, CancellationToken ct = default);

    ValueTask<ManagedValidationResult> ValidateCapabilityAsync(
        ConfigurationCaller caller, ZbaConfigurationValidationRequest request, CancellationToken ct = default);

    ValueTask<ManagedOperationResult> ExecuteCapabilityAsync(
        ConfigurationCaller caller, ManagedExecuteRequest request, CancellationToken ct = default);

    ValueTask<ManagedOperationResult> QueryCapabilityAsync(
        ConfigurationCaller caller, ManagedOperationKey key, CancellationToken ct = default);

    ValueTask<ManagedCancellationResult> CancelCapabilityAsync(
        ConfigurationCaller caller, ManagedOperationKey key, CancellationToken ct = default);

    ValueTask<ConfigurationReadResult> ReadConfigurationAsync(
        ConfigurationCaller caller, ConfigurationReadKind kind, CancellationToken ct = default);

    ValueTask<ConfigurationSaveResult> SaveConfigurationAsync(
        ConfigurationCaller caller, ZbaConfigurationSaveRequest request, CancellationToken ct = default);

    ValueTask<ConfigurationFindResult> FindConfigurationAsync(
        ConfigurationCaller caller, ConfigurationOperationKey key, CancellationToken ct = default);

    ValueTask<ZbaTaskAccepted> SubmitTaskAsync(
        ConfigurationCaller caller, ZbaTaskSubmission submission, string idempotencyKey, CancellationToken ct = default);

    ValueTask<ZbaTaskPage> ListTasksAsync(
        ConfigurationCaller caller, int limit, string? cursor, CancellationToken ct = default);

    ValueTask<ZbaTaskSummary?> GetTaskAsync(
        ConfigurationCaller caller, string id, CancellationToken ct = default);

    ValueTask<ZbaTaskResult?> GetTaskResultAsync(
        ConfigurationCaller caller, string id, CancellationToken ct = default);

    ValueTask<ZbaTaskFindResult> FindTaskAsync(
        ConfigurationCaller caller, string idempotencyKey, CancellationToken ct = default);

    ValueTask<ZbaTaskCancelResult> CancelTaskAsync(
        ConfigurationCaller caller, string id, CancellationToken ct = default);

    ValueTask<IReadOnlyList<ZbaApprovalSummary>> ListApprovalsAsync(
        ConfigurationCaller caller, CancellationToken ct = default);

    ValueTask<ZbaApprovalDecisionResult> DecideApprovalAsync(
        ConfigurationCaller caller, string requestId, bool approve, CancellationToken ct = default);

    ValueTask<ZbaEventPage> ReadEventsAsync(
        ConfigurationCaller caller, long after, int limit, CancellationToken ct = default);

    /// <summary>只读轨迹：最近若干轮的形状与缓存用量合计（不含会话内容）。</summary>
    ValueTask<ZbaTracePage> ListTracesAsync(ConfigurationCaller caller, int limit, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "traces_unavailable", "Turn traces are unavailable.");

    /// <summary>只读运行日志：只返回安全摘要（固定组件名 + 固定摘要文案），不含日志原文。</summary>
    ValueTask<ZbaLogPage> ListLogsAsync(
        ConfigurationCaller caller, int limit, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "logs_unavailable", "Runtime logs are unavailable.");

    /// <summary>Incremental safe runtime rows; separate from the generic state-event ring.</summary>
    ValueTask<ZbaLogFeedPage> ReadLogFeedAsync(
        ConfigurationCaller caller, ZbaLogFeedCursor? cursor, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "logs_unavailable", "Runtime logs are unavailable.");

    ValueTask<ZbaPluginCatalog> ListPluginCatalogAsync(
        ConfigurationCaller caller, string? query, string? category, CancellationToken ct = default);

    ValueTask<ZbaInstalledPlugins> ListInstalledPluginsAsync(
        ConfigurationCaller caller, CancellationToken ct = default);

    ValueTask<ZbaPluginDiscovery> DiscoverPluginSourceAsync(
        ConfigurationCaller caller, string sourceUrl, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "plugin_marketplace_unavailable", "Plugin discovery is unavailable.");

    ValueTask<ZbaPluginPreview> PreviewPluginAsync(
        ConfigurationCaller caller, ZbaPluginPreviewRequest request, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "plugin_marketplace_unavailable", "Plugin preview is unavailable.");

    ValueTask<ZbaPluginSourceResolution> ResolvePluginSourceAsync(
        ConfigurationCaller caller, string sourceUrl, CancellationToken ct = default);

    ValueTask<ZbaPluginOperationResult> InstallPluginAsync(
        ConfigurationCaller caller, ZbaPluginMutationRequest request, CancellationToken ct = default);

    ValueTask<ZbaPluginLifecyclePreview> PreviewPluginLifecycleAsync(
        ConfigurationCaller caller, ZbaPluginLifecyclePreviewRequest request, CancellationToken cancellationToken)
        => ValueTask.FromException<ZbaPluginLifecyclePreview>(new ZbaBackendException(503, "plugin_market_unavailable", "插件生命周期未就绪。"));

    ValueTask<ZbaPluginOperationResult> RollbackPluginAsync(
        ConfigurationCaller caller, ZbaPluginMutationRequest request, CancellationToken cancellationToken)
        => ValueTask.FromException<ZbaPluginOperationResult>(new ZbaBackendException(503, "plugin_market_unavailable", "插件生命周期未就绪。"));

    ValueTask<ZbaPluginOperationResult> UpdatePluginAsync(
        ConfigurationCaller caller, ZbaPluginMutationRequest request, CancellationToken ct = default);

    ValueTask<ZbaPluginOperationResult> UninstallPluginAsync(
        ConfigurationCaller caller, string pluginId, ZbaPluginUninstallRequest request,
        CancellationToken ct = default);

    ValueTask<ZbaPluginOperationResult> FindPluginOperationAsync(
        ConfigurationCaller caller, string idempotencyKey, CancellationToken ct = default);

    ValueTask<ZbaPluginSettings> ReadPluginSettingsAsync(
        ConfigurationCaller caller, string pluginId, CancellationToken ct = default);

    ValueTask<ZbaPluginSettings> SavePluginSettingsAsync(
        ConfigurationCaller caller, string pluginId, ZbaPluginSettingsSaveRequest request,
        CancellationToken ct = default);

    ValueTask<ZbaProviderModels> ListProviderModelsAsync(
        ConfigurationCaller caller, string providerKey, CancellationToken ct = default);

    ValueTask<ZbaAgentSessionPage> ListAgentSessionsAsync(
        ConfigurationCaller caller, string? scopeKind, string? scopeKey, bool includeArchived, int limit, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaAgentSessionSummary> CreateAgentSessionAsync(
        ConfigurationCaller caller, ZbaAgentSessionCreateRequest request, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaAgentActionResult> PromptAgentSessionAsync(
        ConfigurationCaller caller, string sessionId, ZbaAgentPromptRequest request, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaAgentInputListResponse> ListAgentInputsAsync(
        ConfigurationCaller caller, string sessionId, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaAgentActionResult> EnqueueAgentInputAsync(
        ConfigurationCaller caller, string sessionId, ZbaAgentInputRequest request, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaAgentInputListResponse> UpdateAgentInputAsync(
        ConfigurationCaller caller, string sessionId, string inputId, ZbaAgentInputUpdateRequest request, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaAgentInputListResponse> ReorderAgentInputsAsync(
        ConfigurationCaller caller, string sessionId, ZbaAgentInputReorderRequest request, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaAgentInputListResponse> DeleteAgentInputAsync(
        ConfigurationCaller caller, string sessionId, string inputId, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaAgentActionResult> ContinueAgentSessionAsync(
        ConfigurationCaller caller, string sessionId, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaAgentActionResult> StopAgentSessionAsync(
        ConfigurationCaller caller, string sessionId, string? reasonCode, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaAgentRolloutEntryView> CompactAgentSessionAsync(
        ConfigurationCaller caller, string sessionId, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaAgentSessionSummary> ForkAgentSessionAsync(
        ConfigurationCaller caller, string sessionId, ZbaAgentForkRequest request, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaAgentSessionSummary> ArchiveAgentSessionAsync(
        ConfigurationCaller caller, string sessionId, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaAgentSessionSummary> RestoreAgentSessionAsync(
        ConfigurationCaller caller, string sessionId, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaAgentSessionSummary> UpdateAgentSessionApprovalModeAsync(
        ConfigurationCaller caller, string sessionId, ZbaAgentApprovalModeRequest request, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaAgentSessionSummary> UpdateAgentSessionTargetAsync(
        ConfigurationCaller caller, string sessionId, ZbaAgentSessionTargetRequest request, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaAgentDirectoryListResponse> ListAgentDirectoriesAsync(
        ConfigurationCaller caller, string? targetId, string? path, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaWorkspaceApprovalDefaultResponse> UpdateWorkspaceDefaultApprovalModeAsync(
        ConfigurationCaller caller, ZbaAgentApprovalModeRequest request, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaAgentRolloutPage> ReadAgentRolloutAsync(
        ConfigurationCaller caller, string sessionId, int compactionEpoch, long? beforeSeq, int limit, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaAgentAttemptPage> ListAgentAttemptsAsync(
        ConfigurationCaller caller, string sessionId, int limit, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaAgentSearchResponse> SearchAgentSessionsAsync(
        ConfigurationCaller caller, ZbaAgentSearchRequest request, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaSubagentListResponse> ListAgentSubagentsAsync(
        ConfigurationCaller caller, string sessionId, bool includeArchived, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaSubagentControlResult> ControlAgentSubagentAsync(
        ConfigurationCaller caller, string sessionId, string childId, ZbaSubagentControlRequest request, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "agent_sessions_unavailable", "Agent sessions are unavailable.");

    ValueTask<ZbaWakeListResponse> ListWakesAsync(
        ConfigurationCaller caller, string? targetSessionId, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "wakes_unavailable", "Wake endpoints are unavailable.");

    ValueTask<ZbaWakeCreateResponse> CreateWakeAsync(
        ConfigurationCaller caller, ZbaWakeCreateRequest request, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "wakes_unavailable", "Wake endpoints are unavailable.");

    ValueTask<ZbaWakeEndpointSummary> UpdateWakeAsync(
        ConfigurationCaller caller, string endpointId, ZbaWakeUpdateRequest request, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "wakes_unavailable", "Wake endpoints are unavailable.");

    ValueTask<ZbaWakeDeleteResponse> DeleteWakeAsync(
        ConfigurationCaller caller, string endpointId, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "wakes_unavailable", "Wake endpoints are unavailable.");

    ValueTask<ZbaWakeRotateSecretResponse> RotateWakeSecretAsync(
        ConfigurationCaller caller, string endpointId, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "wakes_unavailable", "Wake endpoints are unavailable.");

    ValueTask<(int HttpStatus, string Code, string? BatchId)> TriggerWakeAsync(
        string endpointId, string rawBody, IReadOnlyDictionary<string, string> headers, CancellationToken ct = default)
        => ValueTask.FromResult((503, "wakes_unavailable", (string?)null));

    ValueTask<ZbaExecutionNodeListResponse> ListExecutionNodesAsync(
        ConfigurationCaller caller, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "execution_nodes_unavailable", "Remote execution nodes are unavailable.");

    ValueTask<ZbaExecutionNodePairingResponse> CreateExecutionNodePairingAsync(
        ConfigurationCaller caller, ZbaExecutionNodePairingRequest request, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "execution_nodes_unavailable", "Remote execution nodes are unavailable.");

    ValueTask<ZbaExecutionNodeSummary> UpdateExecutionNodeAsync(
        ConfigurationCaller caller, string nodeId, ZbaExecutionNodePatchRequest request, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "execution_nodes_unavailable", "Remote execution nodes are unavailable.");

    ValueTask<ZbaExecutionNodeKillResponse> KillExecutionNodeAsync(
        ConfigurationCaller caller, string nodeId, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "execution_nodes_unavailable", "Remote execution nodes are unavailable.");

    ValueTask<ZbaExecutionNodeKillResponse> KillAllExecutionNodesAsync(
        ConfigurationCaller caller, string idempotencyKey, CancellationToken ct = default)
        => throw new ZbaBackendException(503, "execution_nodes_unavailable", "Remote execution nodes are unavailable.");

}

internal static class ZbaCallers
{
    internal static ConfigurationCaller Read(string subject) => new(
        "zba", subject, "bot",
        ConfigurationAccess.ReadOverview | ConfigurationAccess.ReadEditable | ConfigurationAccess.ValidateConfiguration);

    internal static ConfigurationCaller Admin(string subject) => new(
        "zba", subject, "bot",
        ConfigurationAccess.ReadOverview | ConfigurationAccess.ReadEditable |
        ConfigurationAccess.SaveConfiguration | ConfigurationAccess.EditAllowedSecrets |
        ConfigurationAccess.ValidateConfiguration);
}
