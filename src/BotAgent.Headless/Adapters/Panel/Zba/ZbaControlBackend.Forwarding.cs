using BotAgent.Domain.Configuration;
using BotAgent.Domain.Management;
using BotAgent.Panel;

namespace BotAgent.Adapters.Panel.Zba;

internal sealed partial class ZbaControlBackend
{
    public ValueTask<ZbaQuotaPage> ListQuotasAsync(ConfigurationCaller caller, CancellationToken ct = default)
        => RequireBusiness(ct).ListQuotasAsync(caller, ct);

    public ValueTask<ZbaQuotaSaveResult> SaveQuotaAsync(ConfigurationCaller caller, ZbaQuotaSaveRequest request, CancellationToken ct = default)
        => RequireBusiness(ct).SaveQuotaAsync(caller, request, ct);

    public ValueTask<ZbaQuotaFindResult> FindQuotaAsync(ConfigurationCaller caller, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).FindQuotaAsync(caller, idempotencyKey, ct);

    public ValueTask<ZbaSessionPage> ListSessionsAsync(ConfigurationCaller caller, string sourceKey, int limit, string? cursor, CancellationToken ct = default)
        => RequireBusiness(ct).ListSessionsAsync(caller, sourceKey, limit, cursor, ct);

    public ValueTask<ZbaSessionEnsureResult> EnsureSessionAsync(ConfigurationCaller caller, string sourceKey, CancellationToken ct = default)
        => RequireBusiness(ct).EnsureSessionAsync(caller, sourceKey, ct);

    public ValueTask<ManagedPage> ListCapabilitiesAsync(ConfigurationCaller caller, ManagedPageRequest request, CancellationToken ct = default)
        => RequireBusiness(ct).ListCapabilitiesAsync(caller, request, ct);

    public ValueTask<ManagedInspectResult> InspectCapabilityAsync(ConfigurationCaller caller, ManagedObjectKey key, CancellationToken ct = default)
        => RequireBusiness(ct).InspectCapabilityAsync(caller, key, ct);


    public ValueTask<ManagedOperationResult> ExecuteCapabilityAsync(ConfigurationCaller caller, ManagedExecuteRequest request, CancellationToken ct = default)
        => RequireBusiness(ct).ExecuteCapabilityAsync(caller, request, ct);

    public ValueTask<ManagedCancellationResult> CancelCapabilityAsync(ConfigurationCaller caller, ManagedOperationKey key, CancellationToken ct = default)
        => RequireBusiness(ct).CancelCapabilityAsync(caller, key, ct);

    public ValueTask<ZbaTaskAccepted> SubmitTaskAsync(ConfigurationCaller caller, ZbaTaskSubmission submission, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).SubmitTaskAsync(caller, submission, idempotencyKey, ct);

    public ValueTask<ZbaTaskPage> ListTasksAsync(ConfigurationCaller caller, int limit, string? cursor, CancellationToken ct = default)
        => RequireBusiness(ct).ListTasksAsync(caller, limit, cursor, ct);

    public ValueTask<ZbaTaskSummary?> GetTaskAsync(ConfigurationCaller caller, string id, CancellationToken ct = default)
        => RequireBusiness(ct).GetTaskAsync(caller, id, ct);

    public ValueTask<ZbaTaskResult?> GetTaskResultAsync(ConfigurationCaller caller, string id, CancellationToken ct = default)
        => RequireBusiness(ct).GetTaskResultAsync(caller, id, ct);

    public ValueTask<ZbaTaskCancelResult> CancelTaskAsync(ConfigurationCaller caller, string id, CancellationToken ct = default)
        => RequireBusiness(ct).CancelTaskAsync(caller, id, ct);

    public ValueTask<IReadOnlyList<ZbaApprovalSummary>> ListApprovalsAsync(ConfigurationCaller caller, CancellationToken ct = default)
        => RequireBusiness(ct).ListApprovalsAsync(caller, ct);

    public ValueTask<ZbaApprovalDecisionResult> DecideApprovalAsync(ConfigurationCaller caller, string requestId, bool approve, CancellationToken ct = default)
        => RequireBusiness(ct).DecideApprovalAsync(caller, requestId, approve, ct);

    public ValueTask<ZbaTracePage> ListTracesAsync(ConfigurationCaller caller, int limit, CancellationToken ct = default)
        => RequireBusiness(ct).ListTracesAsync(caller, limit, ct);

    public ValueTask<ZbaPluginCatalog> ListPluginCatalogAsync(ConfigurationCaller caller, string? query, string? category, CancellationToken ct = default)
        => _pluginManagement.ListPluginCatalogAsync(caller, query, category, ct);

    public ValueTask<ZbaInstalledPlugins> ListInstalledPluginsAsync(ConfigurationCaller caller, CancellationToken ct = default)
        => _pluginManagement.ListInstalledPluginsAsync(caller, ct);

    public ValueTask<ZbaPluginDiscovery> DiscoverPluginSourceAsync(ConfigurationCaller caller, string sourceUrl, CancellationToken ct = default)
        => _pluginManagement.DiscoverPluginSourceAsync(caller, sourceUrl, ct);

    public ValueTask<ZbaPluginPreview> PreviewPluginAsync(ConfigurationCaller caller, ZbaPluginPreviewRequest request, CancellationToken ct = default)
        => _pluginManagement.PreviewPluginAsync(caller, request, ct);

    public ValueTask<ZbaPluginSourceResolution> ResolvePluginSourceAsync(ConfigurationCaller caller, string sourceUrl, CancellationToken ct = default)
        => _pluginManagement.ResolvePluginSourceAsync(caller, sourceUrl, ct);

    public ValueTask<ZbaPluginOperationResult> InstallPluginAsync(ConfigurationCaller caller, ZbaPluginMutationRequest request, CancellationToken ct = default)
        => _pluginManagement.InstallPluginAsync(caller, request, ct);

    public ValueTask<ZbaPluginLifecyclePreview> PreviewPluginLifecycleAsync(ConfigurationCaller caller, ZbaPluginLifecyclePreviewRequest request, CancellationToken cancellationToken)
        => _pluginManagement.PreviewPluginLifecycleAsync(caller, request, cancellationToken);

    public ValueTask<ZbaPluginOperationResult> RollbackPluginAsync(ConfigurationCaller caller, ZbaPluginMutationRequest request, CancellationToken cancellationToken)
        => _pluginManagement.RollbackPluginAsync(caller, request, cancellationToken);

    public ValueTask<ZbaPluginOperationResult> UpdatePluginAsync(ConfigurationCaller caller, ZbaPluginMutationRequest request, CancellationToken ct = default)
        => _pluginManagement.UpdatePluginAsync(caller, request, ct);

    public ValueTask<ZbaPluginOperationResult> UninstallPluginAsync(ConfigurationCaller caller, string pluginId, ZbaPluginUninstallRequest request,
        CancellationToken ct = default)
        => _pluginManagement.UninstallPluginAsync(caller, pluginId, request, ct);

    public ValueTask<ZbaPluginOperationResult> FindPluginOperationAsync(ConfigurationCaller caller, string idempotencyKey, CancellationToken ct = default)
        => _pluginManagement.FindPluginOperationAsync(caller, idempotencyKey, ct);

    public ValueTask<ZbaPluginSettings> ReadPluginSettingsAsync(ConfigurationCaller caller, string pluginId, CancellationToken ct = default)
        => _pluginManagement.ReadPluginSettingsAsync(caller, pluginId, ct);

    public ValueTask<ZbaPluginSettings> SavePluginSettingsAsync(ConfigurationCaller caller, string pluginId, ZbaPluginSettingsSaveRequest request,
        CancellationToken ct = default)
        => _pluginManagement.SavePluginSettingsAsync(caller, pluginId, request, ct);

    public ValueTask<ZbaPluginUiSession> OpenPluginUiSessionAsync(ConfigurationCaller caller, string pluginId, CancellationToken ct = default)
        => _pluginManagement.OpenPluginUiSessionAsync(caller, pluginId, ct);

    public ValueTask<ZbaPluginUiSessionClosed> ClosePluginUiSessionAsync(ConfigurationCaller caller, string pluginId, string sessionId, CancellationToken ct = default)
        => _pluginManagement.ClosePluginUiSessionAsync(caller, pluginId, sessionId, ct);

    public ValueTask<ZbaPluginUiAssetResult> ReadPluginUiAssetAsync(string pluginId, string releaseSha, string ticket, string assetPath, bool authenticatedCaller, CancellationToken ct = default)
        => _pluginManagement.ReadPluginUiAssetAsync(pluginId, releaseSha, ticket, assetPath, authenticatedCaller, ct);

    public ValueTask<ZbaPluginBundlePreview> PreviewPluginBundleAsync(ConfigurationCaller caller, ZbaPluginBundlePreviewRequest request, CancellationToken ct = default)
        => _pluginManagement.PreviewPluginBundleAsync(caller, request, ct);

    public ValueTask<ZbaPluginOperationResult> ApplyPluginBundleAsync(ConfigurationCaller caller, ZbaPluginBundleApplyRequest request, CancellationToken ct = default)
        => _pluginManagement.ApplyPluginBundleAsync(caller, request, ct);

    public ValueTask<ZbaProviderModels> ListProviderModelsAsync(ConfigurationCaller caller, string providerKey, CancellationToken ct = default)
        => RequireBusiness(ct).ListProviderModelsAsync(caller, providerKey, ct);

    public ValueTask<ZbaAgentSessionPage> ListAgentSessionsAsync(ConfigurationCaller caller, string? scopeKind, string? scopeKey, bool includeArchived, int limit, CancellationToken ct = default)
        => RequireBusiness(ct).ListAgentSessionsAsync(caller, scopeKind, scopeKey, includeArchived, limit, ct);

    public ValueTask<ZbaAgentSessionSummary> CreateAgentSessionAsync(ConfigurationCaller caller, ZbaAgentSessionCreateRequest request, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).CreateAgentSessionAsync(caller, request, idempotencyKey, ct);

    public ValueTask<ZbaAgentActionResult> PromptAgentSessionAsync(ConfigurationCaller caller, string sessionId, ZbaAgentPromptRequest request, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).PromptAgentSessionAsync(caller, sessionId, request, idempotencyKey, ct);

    public ValueTask<ZbaAgentInputListResponse> ListAgentInputsAsync(ConfigurationCaller caller, string sessionId, CancellationToken ct = default)
        => RequireBusiness(ct).ListAgentInputsAsync(caller, sessionId, ct);

    public ValueTask<ZbaAgentActionResult> EnqueueAgentInputAsync(ConfigurationCaller caller, string sessionId, ZbaAgentInputRequest request, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).EnqueueAgentInputAsync(caller, sessionId, request, idempotencyKey, ct);

    public ValueTask<ZbaAgentInputListResponse> UpdateAgentInputAsync(ConfigurationCaller caller, string sessionId, string inputId, ZbaAgentInputUpdateRequest request, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).UpdateAgentInputAsync(caller, sessionId, inputId, request, idempotencyKey, ct);

    public ValueTask<ZbaAgentInputListResponse> ReorderAgentInputsAsync(ConfigurationCaller caller, string sessionId, ZbaAgentInputReorderRequest request, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).ReorderAgentInputsAsync(caller, sessionId, request, idempotencyKey, ct);

    public ValueTask<ZbaAgentInputListResponse> DeleteAgentInputAsync(ConfigurationCaller caller, string sessionId, string inputId, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).DeleteAgentInputAsync(caller, sessionId, inputId, idempotencyKey, ct);

    public ValueTask<ZbaAgentActionResult> ContinueAgentSessionAsync(ConfigurationCaller caller, string sessionId, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).ContinueAgentSessionAsync(caller, sessionId, idempotencyKey, ct);

    public ValueTask<ZbaAgentActionResult> StopAgentSessionAsync(ConfigurationCaller caller, string sessionId, string? reasonCode, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).StopAgentSessionAsync(caller, sessionId, reasonCode, idempotencyKey, ct);

    public ValueTask<ZbaAgentRolloutEntryView> CompactAgentSessionAsync(ConfigurationCaller caller, string sessionId, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).CompactAgentSessionAsync(caller, sessionId, idempotencyKey, ct);

    public ValueTask<ZbaAgentSessionSummary> ForkAgentSessionAsync(ConfigurationCaller caller, string sessionId, ZbaAgentForkRequest request, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).ForkAgentSessionAsync(caller, sessionId, request, idempotencyKey, ct);

    public ValueTask<ZbaAgentSessionSummary> ArchiveAgentSessionAsync(ConfigurationCaller caller, string sessionId, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).ArchiveAgentSessionAsync(caller, sessionId, idempotencyKey, ct);

    public ValueTask<ZbaAgentSessionSummary> RestoreAgentSessionAsync(ConfigurationCaller caller, string sessionId, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).RestoreAgentSessionAsync(caller, sessionId, idempotencyKey, ct);

    public ValueTask<ZbaAgentSessionSummary> UpdateAgentSessionApprovalModeAsync(ConfigurationCaller caller, string sessionId, ZbaAgentApprovalModeRequest request, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).UpdateAgentSessionApprovalModeAsync(caller, sessionId, request, idempotencyKey, ct);

    public ValueTask<ZbaAgentSessionSummary> UpdateAgentSessionTargetAsync(ConfigurationCaller caller, string sessionId, ZbaAgentSessionTargetRequest request, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).UpdateAgentSessionTargetAsync(caller, sessionId, request, idempotencyKey, ct);

    public ValueTask<ZbaAgentDirectoryListResponse> ListAgentDirectoriesAsync(ConfigurationCaller caller, string? targetId, string? path, CancellationToken ct = default)
        => RequireBusiness(ct).ListAgentDirectoriesAsync(caller, targetId, path, ct);

    public ValueTask<ZbaWorkspaceApprovalDefaultResponse> UpdateWorkspaceDefaultApprovalModeAsync(ConfigurationCaller caller, ZbaAgentApprovalModeRequest request, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).UpdateWorkspaceDefaultApprovalModeAsync(caller, request, idempotencyKey, ct);

    public ValueTask<ZbaAgentRolloutPage> ReadAgentRolloutAsync(ConfigurationCaller caller, string sessionId, int compactionEpoch, long? beforeSeq, int limit, CancellationToken ct = default)
        => RequireBusiness(ct).ReadAgentRolloutAsync(caller, sessionId, compactionEpoch, beforeSeq, limit, ct);

    public ValueTask<ZbaAgentAttemptPage> ListAgentAttemptsAsync(ConfigurationCaller caller, string sessionId, int limit, CancellationToken ct = default)
        => RequireBusiness(ct).ListAgentAttemptsAsync(caller, sessionId, limit, ct);

    public ValueTask<ZbaAgentSearchResponse> SearchAgentSessionsAsync(ConfigurationCaller caller, ZbaAgentSearchRequest request, CancellationToken ct = default)
        => RequireBusiness(ct).SearchAgentSessionsAsync(caller, request, ct);

    public ValueTask<ZbaSubagentListResponse> ListAgentSubagentsAsync(ConfigurationCaller caller, string sessionId, bool includeArchived, CancellationToken ct = default)
        => RequireBusiness(ct).ListAgentSubagentsAsync(caller, sessionId, includeArchived, ct);

    public ValueTask<ZbaSubagentControlResult> ControlAgentSubagentAsync(ConfigurationCaller caller, string sessionId, string childId, ZbaSubagentControlRequest request, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).ControlAgentSubagentAsync(caller, sessionId, childId, request, idempotencyKey, ct);

    public ValueTask<ZbaWakeListResponse> ListWakesAsync(ConfigurationCaller caller, string? targetSessionId, CancellationToken ct = default)
        => RequireBusiness(ct).ListWakesAsync(caller, targetSessionId, ct);

    public ValueTask<ZbaWakeCreateResponse> CreateWakeAsync(ConfigurationCaller caller, ZbaWakeCreateRequest request, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).CreateWakeAsync(caller, request, idempotencyKey, ct);

    public ValueTask<ZbaWakeEndpointSummary> UpdateWakeAsync(ConfigurationCaller caller, string endpointId, ZbaWakeUpdateRequest request, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).UpdateWakeAsync(caller, endpointId, request, idempotencyKey, ct);

    public ValueTask<ZbaWakeDeleteResponse> DeleteWakeAsync(ConfigurationCaller caller, string endpointId, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).DeleteWakeAsync(caller, endpointId, idempotencyKey, ct);

    public ValueTask<ZbaWakeRotateSecretResponse> RotateWakeSecretAsync(ConfigurationCaller caller, string endpointId, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).RotateWakeSecretAsync(caller, endpointId, idempotencyKey, ct);

    public ValueTask<(int HttpStatus, string Code, string? BatchId)> TriggerWakeAsync(string endpointId, string rawBody, IReadOnlyDictionary<string, string> headers, CancellationToken ct = default)
        => RequireBusiness(ct).TriggerWakeAsync(endpointId, rawBody, headers, ct);

    public ValueTask<ZbaExecutionNodeListResponse> ListExecutionNodesAsync(ConfigurationCaller caller, CancellationToken ct = default)
        => RequireBusiness(ct).ListExecutionNodesAsync(caller, ct);

    public ValueTask<ZbaExecutionNodePairingResponse> CreateExecutionNodePairingAsync(ConfigurationCaller caller, ZbaExecutionNodePairingRequest request, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).CreateExecutionNodePairingAsync(caller, request, idempotencyKey, ct);

    public ValueTask<ZbaExecutionNodeSummary> UpdateExecutionNodeAsync(ConfigurationCaller caller, string nodeId, ZbaExecutionNodePatchRequest request, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).UpdateExecutionNodeAsync(caller, nodeId, request, idempotencyKey, ct);

    public ValueTask<ZbaExecutionNodeKillResponse> KillExecutionNodeAsync(ConfigurationCaller caller, string nodeId, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).KillExecutionNodeAsync(caller, nodeId, idempotencyKey, ct);

    public ValueTask<ZbaExecutionNodeKillResponse> KillAllExecutionNodesAsync(ConfigurationCaller caller, string idempotencyKey, CancellationToken ct = default)
        => RequireBusiness(ct).KillAllExecutionNodesAsync(caller, idempotencyKey, ct);
}
