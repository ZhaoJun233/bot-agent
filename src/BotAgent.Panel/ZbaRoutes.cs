namespace BotAgent.Panel;

internal sealed record ZbaRouteMatch(ZbaRouteInfo Route, IReadOnlyDictionary<string, string> Values);

internal static class ZbaRoutes
{
    private static readonly ZbaRouteInfo[] RouteTable =
    {
        new("GET", "/zba/v1/health", ZbaScope.Read, true, "health", "Liveness / configured state", null, "ZbaHealth"),
        new("GET", "/zba/v1/meta", ZbaScope.Read, false, "meta", "Contract version and supported features", null, "ZbaMeta"),
        new("GET", "/zba/v1/openapi.json", ZbaScope.Read, false, "openapi", "Actual OpenAPI document for this server", null, "OpenApiDocument"),
        new("POST", "/zba/v1/operations/find", ZbaScope.Admin, false, "operations.find", "Read safe historical operation evidence", "ZbaOperationFindRequest", "ZbaOperationFindResult"),
        new("GET", "/zba/v1/status", ZbaScope.Read, false, "status", "Safe overall and per-component status", null, "ZbaStatus"),
        new("GET", "/zba/v1/sessions", ZbaScope.Read, false, "sessions.list", "List server agent sessions for a workspace source", null, "ZbaSessionPage"),
        new("POST", "/zba/v1/sessions/ensure", ZbaScope.Admin, false, "sessions.ensure", "Ensure the current server agent session", "ZbaSessionEnsureRequest", "ZbaSessionEnsureResult"),
        new("GET", "/zba/v1/capabilities", ZbaScope.Read, false, "capabilities.list", "Registered drivers, plugins, providers with real state", null, "ManagedPage"),
        new("POST", "/zba/v1/capabilities/inspect", ZbaScope.Read, false, "capabilities.inspect", "Inspect one stable capability key", "ZbaCapabilityInspectRequest", "ManagedInspectResult"),
        new("POST", "/zba/v1/capabilities/validate", ZbaScope.Admin, false, "capabilities.validate", "Validate capability configuration without writing", "ZbaConfigurationValidationRequest", "ManagedValidationResult"),
        new("POST", "/zba/v1/capabilities/execute", ZbaScope.Admin, false, "capabilities.execute", "Execute a supported management action", "ManagedExecuteRequest", "ManagedOperationResult"),
        new("POST", "/zba/v1/capabilities/query", ZbaScope.Read, false, "capabilities.query", "Query a management operation by key", "ManagedOperationKey", "ManagedOperationResult"),
        new("POST", "/zba/v1/capabilities/cancel", ZbaScope.Admin, false, "capabilities.cancel", "Cancel a management operation", "ManagedOperationKey", "ManagedCancellationResult"),
        new("POST", "/zba/v1/configuration/read", ZbaScope.Read, false, "configuration.read", "Read a safe configuration snapshot", "ZbaConfigurationReadRequest", "ConfigurationReadResult"),
        new("POST", "/zba/v1/configuration/save", ZbaScope.Admin, false, "configuration.save", "Batch save with expected version and idempotency key", "ZbaConfigurationSaveRequest", "ConfigurationSaveResult"),
        new("POST", "/zba/v1/configuration/find", ZbaScope.Admin, false, "configuration.find", "Find the final state of a submitted save", "ZbaConfigurationFindRequest", "ConfigurationFindResult"),
        new("GET", "/zba/v1/tasks", ZbaScope.Read, false, "tasks.list", "List agent task summaries", null, "ZbaTaskPage"),
        new("POST", "/zba/v1/tasks", ZbaScope.Admin, false, "tasks.submit", "Submit one agent task with an idempotency key", "ZbaTaskSubmission", "ZbaTaskAccepted"),
        new("POST", "/zba/v1/tasks/find", ZbaScope.Admin, false, "tasks.find", "Find a submission receipt by idempotency key", "ZbaTaskFindRequest", "ZbaTaskFindResult"),
        new("GET", "/zba/v1/tasks/{id}", ZbaScope.Read, false, "tasks.get", "Read one task terminal or running state", null, "ZbaTaskSummary"),
        new("GET", "/zba/v1/tasks/{id}/result", ZbaScope.Admin, false, "tasks.result", "Read a bounded result summary for a panel task", null, "ZbaTaskResult"),
        new("POST", "/zba/v1/tasks/{id}/cancel", ZbaScope.Admin, false, "tasks.cancel", "Request cancellation without claiming remote success", null, "ZbaTaskCancelResult"),
        new("GET", "/zba/v1/approvals", ZbaScope.Read, false, "approvals.list", "List pending approvals with redacted summaries", null, "ZbaApprovalSummaryList"),
        new("POST", "/zba/v1/approvals/{id}/decide", ZbaScope.Admin, false, "approvals.decide", "Approve or reject one pending request", "ZbaApprovalDecision", "ZbaApprovalDecisionResult"),
        new("GET", "/zba/v1/events", ZbaScope.Read, false, "events.read", "Read ordered events after a sequence or require resync", null, "ZbaEventPage"),
        new("GET", "/zba/v1/traces", ZbaScope.Read, false, "traces.list", "Read recent turn trace shapes and prompt cache usage", null, "ZbaTracePage"),
        new("GET", "/zba/v1/logs", ZbaScope.Read, false, "logs.list", "Read safe runtime log summaries (redacted, bounded)", null, "ZbaLogPage"),
        new("GET", "/zba/v1/logs/feed", ZbaScope.Read, false, "logs.feed", "Read incremental safe runtime logs (ordered, cursor-bound)", null, "ZbaLogFeedPage"),
        new("GET", "/zba/v1/plugins/catalog", ZbaScope.Read, false, "plugins.catalog", "Browse the configured plugin marketplace catalog", null, "ZbaPluginCatalog"),
        new("GET", "/zba/v1/plugins/installed", ZbaScope.Read, false, "plugins.installed", "List installed plugin packages with real state", null, "ZbaInstalledPlugins"),
        new("POST", "/zba/v1/plugins/sources/resolve", ZbaScope.Admin, false, "plugins.sources.resolve", "Resolve one pinned public GitHub release into a manifest", "ZbaPluginSourceResolveRequest", "ZbaPluginSourceResolution"),
        new("POST", "/zba/v1/plugins/source/discover", ZbaScope.Admin, false, "plugins.source.discover", "Discover an immutable public repository snapshot without downloading packages", "ZbaPluginDiscoveryRequest", "ZbaPluginDiscovery"),
        new("POST", "/zba/v1/plugins/preview", ZbaScope.Admin, false, "plugins.preview", "Preview an install without downloads, settings writes or receipts", "ZbaPluginPreviewRequest", "ZbaPluginPreview"),
        new("POST", "/zba/v1/plugins/install", ZbaScope.Admin, false, "plugins.install", "Install disabled after a valid preview; missing preview returns 409 plugin_preview_required", "ZbaPluginMutationRequest", "ZbaPluginOperationResult"),
        new("POST", "/zba/v1/plugins/lifecycle/preview", ZbaScope.Admin, false, "plugins.lifecycle.preview", "Preview update rollback or uninstall without package effects", "ZbaPluginLifecyclePreviewRequest", "ZbaPluginLifecyclePreview"),
        new("POST", "/zba/v1/plugins/rollback", ZbaScope.Admin, false, "plugins.rollback", "Rollback a preview-bound cached release preserving configuration", "ZbaPluginMutationRequest", "ZbaPluginOperationResult"),
        new("POST", "/zba/v1/plugins/update", ZbaScope.Admin, false, "plugins.update", "Stage a plugin update; takes effect after restart", "ZbaPluginMutationRequest", "ZbaPluginOperationResult"),
        new("POST", "/zba/v1/plugins/{id}/uninstall", ZbaScope.Admin, false, "plugins.uninstall", "Stage a plugin uninstall; takes effect after restart", "ZbaPluginUninstallRequest", "ZbaPluginOperationResult"),
        new("GET", "/zba/v1/plugins/operations/{key}", ZbaScope.Read, false, "plugins.operations.get", "Read one staged plugin operation by idempotency key", null, "ZbaPluginOperationResult"),
        new("GET", "/zba/v1/plugins/{id}/settings", ZbaScope.Read, false, "plugins.settings.read", "Read a plugin's declared settings without secret values", null, "ZbaPluginSettings"),
        new("PUT", "/zba/v1/plugins/{id}/settings", ZbaScope.Admin, false, "plugins.settings.save", "Save plugin settings with expected revision", "ZbaPluginSettingsSaveRequest", "ZbaPluginSettings"),
        new("POST", "/zba/v1/plugins/{id}/ui/sessions", ZbaScope.Read, false, "plugins.ui.session.open", "Open a generation-bound read-only UI session and short-lived asset ticket", null, "ZbaPluginUiSession"),
        new("DELETE", "/zba/v1/plugins/{id}/ui/sessions/{sessionId}", ZbaScope.Read, false, "plugins.ui.session.close", "Close a UI session and release its generation lease", null, "ZbaPluginUiSessionClosed"),
        new("GET", "/zba/v1/plugins/{id}/ui/{sha256}/{ticket}/{*asset}", ZbaScope.Read, true, "plugins.ui.asset", "Serve a hash-verified read-only packaged UI asset with strict CSP", null, "ZbaPluginUiAsset"),
        new("POST", "/zba/v1/plugins/bundle/preview", ZbaScope.Admin, false, "plugins.bundle.preview", "Preview an atomic multi-package dependency combo transition", "ZbaPluginBundlePreviewRequest", "ZbaPluginBundlePreview"),
        new("POST", "/zba/v1/plugins/bundle/apply", ZbaScope.Admin, false, "plugins.bundle.apply", "Stage and apply a preview-bound multi-package dependency combo", "ZbaPluginBundleApplyRequest", "ZbaPluginOperationResult"),
        new("GET", "/zba/v1/providers/{key}/models", ZbaScope.Read, false, "providers.models", "Discover upstream models for a saved provider route", null, "ZbaProviderModels"),
        new("GET", "/zba/v1/agent/sessions", ZbaScope.Read, false, "agent.sessions.list", "List workspace:owner persistent agent sessions", null, "ZbaAgentSessionPage"),
        new("POST", "/zba/v1/agent/sessions", ZbaScope.Admin, false, "agent.sessions.create", "Create a new workspace:owner persistent agent session", "ZbaAgentSessionCreateRequest", "ZbaAgentSessionSummary"),
        new("POST", "/zba/v1/agent/sessions/search", ZbaScope.Read, false, "agent.sessions.search", "Search authorized workspace:owner rollout history", "ZbaAgentSearchRequest", "ZbaAgentSearchResponse"),
        new("PATCH", "/zba/v1/agent/sessions/default-approval-mode", ZbaScope.Admin, false, "agent.sessions.defaultApprovalMode.update", "Update global default approval mode for newly created workspace:owner sessions", "ZbaAgentApprovalModeRequest", "ZbaWorkspaceApprovalDefaultResponse"),
        new("POST", "/zba/v1/agent/sessions/{id}/prompt", ZbaScope.Admin, false, "agent.sessions.prompt", "Start an execution run on an idle workspace agent session", "ZbaAgentPromptRequest", "ZbaAgentActionResult"),
        new("GET", "/zba/v1/agent/sessions/{id}/inputs", ZbaScope.Read, false, "agent.sessions.inputs.list", "List pending driver inputs queued for a session", null, "ZbaAgentInputListResponse"),
        new("POST", "/zba/v1/agent/sessions/{id}/inputs", ZbaScope.Admin, false, "agent.sessions.inputs.enqueue", "Enqueue steer or followup input for a session", "ZbaAgentInputRequest", "ZbaAgentActionResult"),
        new("POST", "/zba/v1/agent/sessions/{id}/inputs/reorder", ZbaScope.Admin, false, "agent.sessions.inputs.reorder", "Reorder pending driver inputs in a session queue", "ZbaAgentInputReorderRequest", "ZbaAgentInputListResponse"),
        new("PATCH", "/zba/v1/agent/sessions/{id}/inputs/{inputId}", ZbaScope.Admin, false, "agent.sessions.inputs.update", "Edit text or promote a pending input to steer", "ZbaAgentInputUpdateRequest", "ZbaAgentInputListResponse"),
        new("DELETE", "/zba/v1/agent/sessions/{id}/inputs/{inputId}", ZbaScope.Admin, false, "agent.sessions.inputs.delete", "Cancel and remove a pending queued input", null, "ZbaAgentInputListResponse"),
        new("POST", "/zba/v1/agent/sessions/{id}/continue", ZbaScope.Admin, false, "agent.sessions.continue", "Continue an idle session consuming queued inputs", "ZbaAgentOptionalActionRequest", "ZbaAgentActionResult"),
        new("POST", "/zba/v1/agent/sessions/{id}/stop", ZbaScope.Admin, false, "agent.sessions.stop", "Stop the active run of an agent session", "ZbaAgentOptionalActionRequest", "ZbaAgentActionResult"),
        new("POST", "/zba/v1/agent/sessions/{id}/compact", ZbaScope.Admin, false, "agent.sessions.compact", "Create a lossless compaction checkpoint on an idle session", "ZbaAgentOptionalActionRequest", "ZbaAgentRolloutEntryView"),
        new("POST", "/zba/v1/agent/sessions/{id}/fork", ZbaScope.Admin, false, "agent.sessions.fork", "Fork an isolated detached copy of a session", "ZbaAgentForkRequest", "ZbaAgentSessionSummary"),
        new("POST", "/zba/v1/agent/sessions/{id}/archive", ZbaScope.Admin, false, "agent.sessions.archive", "Archive an agent session", "ZbaAgentOptionalActionRequest", "ZbaAgentSessionSummary"),
        new("POST", "/zba/v1/agent/sessions/{id}/restore", ZbaScope.Admin, false, "agent.sessions.restore", "Restore an archived agent session", "ZbaAgentOptionalActionRequest", "ZbaAgentSessionSummary"),
        new("PATCH", "/zba/v1/agent/sessions/{id}/approval-mode", ZbaScope.Admin, false, "agent.sessions.approvalMode.update", "Update workspace:owner session approval mode for subsequent tool calls", "ZbaAgentApprovalModeRequest", "ZbaAgentSessionSummary"),
        new("PATCH", "/zba/v1/agent/sessions/{id}/target", ZbaScope.Admin, false, "agent.sessions.target.update", "Hot-switch execution target and cwd on an idle workspace:owner session", "ZbaAgentSessionTargetRequest", "ZbaAgentSessionSummary"),
        new("GET", "/zba/v1/agent/directories", ZbaScope.Admin, false, "agent.directories.list", "List safe subdirectories on an execution target without exposing files", null, "ZbaAgentDirectoryListResponse"),
        new("GET", "/zba/v1/agent/sessions/{id}/stream", ZbaScope.Admin, false, "agent.sessions.stream", "Stream live execution events for an authorized agent session over Bearer SSE", null, "ZbaAgentStreamFrame"),
        new("GET", "/zba/v1/agent/sessions/{id}/rollout", ZbaScope.Read, false, "agent.sessions.rollout", "Paginate rollout history entries for an authorized session", null, "ZbaAgentRolloutPage"),
        new("GET", "/zba/v1/agent/sessions/{id}/attempts", ZbaScope.Read, false, "agent.sessions.attempts", "List bounded model attempts recorded for a session", null, "ZbaAgentAttemptPage"),
        new("GET", "/zba/v1/agent/sessions/{id}/subagents", ZbaScope.Read, false, "agent.sessions.subagents.list", "List direct 1-layer subagents under a root session", null, "ZbaSubagentListResponse"),
        new("POST", "/zba/v1/agent/sessions/{id}/subagents/{childId}/control", ZbaScope.Admin, false, "agent.sessions.subagents.control", "Send input, steer, stop, or archive a child subagent", "ZbaSubagentControlRequest", "ZbaSubagentControlResult"),
        new("GET", "/zba/v1/wakes", ZbaScope.Admin, false, "wakes.list", "List registered wake endpoints without exposing plaintext secrets", null, "ZbaWakeListResponse"),
        new("POST", "/zba/v1/wakes", ZbaScope.Admin, false, "wakes.create", "Register a controlled wake endpoint (disabled by default)", "ZbaWakeCreateRequest", "ZbaWakeCreateResponse"),
        new("PATCH", "/zba/v1/wakes/{id}", ZbaScope.Admin, false, "wakes.update", "Update wake endpoint configuration or enable toggle", "ZbaWakeUpdateRequest", "ZbaWakeEndpointSummary"),
        new("DELETE", "/zba/v1/wakes/{id}", ZbaScope.Admin, false, "wakes.delete", "Delete a wake endpoint and revoke its secret", null, "ZbaWakeDeleteResponse"),
        new("POST", "/zba/v1/wakes/{id}/rotate-secret", ZbaScope.Admin, false, "wakes.rotateSecret", "Rotate endpoint secret and return the new secret once", "ZbaAgentOptionalActionRequest", "ZbaWakeRotateSecretResponse"),
        new("POST", "/zba/v1/wakes/{id}/trigger", ZbaScope.Read, true, "wakes.trigger", "Trigger a controlled wake endpoint using its independent endpoint secret", null, "ZbaWakeTriggerResponse"),
        new("GET", "/zba/v1/execution-nodes", ZbaScope.Read, false, "executionNodes.list", "List registered and connected remote execution nodes", null, "ZbaExecutionNodeListResponse"),
        new("POST", "/zba/v1/execution-nodes/pairings", ZbaScope.Admin, false, "executionNodes.pairing.create", "Issue a single-use expiring pairing secret and Server Pin for a remote execution node", "ZbaExecutionNodePairingRequest", "ZbaExecutionNodePairingResponse"),
        new("PATCH", "/zba/v1/execution-nodes/{nodeId}", ZbaScope.Admin, false, "executionNodes.update", "Toggle per-node API token issuance on a remote execution node", "ZbaExecutionNodePatchRequest", "ZbaExecutionNodeSummary"),
        new("POST", "/zba/v1/execution-nodes/{nodeId}/kill", ZbaScope.Admin, false, "executionNodes.kill", "Disconnect a remote execution node and revoke all its grants immediately", "ZbaAgentOptionalActionRequest", "ZbaExecutionNodeKillResponse"),
        new("POST", "/zba/v1/execution-nodes/kill-all", ZbaScope.Admin, false, "executionNodes.killAll", "Fail-Closed kill switch disconnecting all remote execution nodes and invalidating all grants and pairings", "ZbaAgentOptionalActionRequest", "ZbaExecutionNodeKillResponse")
    };

    internal static IReadOnlyList<ZbaRouteInfo> All => RouteTable;

    internal static string[] QueryNames(string operationId) => operationId switch
    {
        "sessions.list" => new[] { "sourceKey", "limit", "cursor" },
        "capabilities.list" => new[] { "kind", "limit", "cursor" },
        "tasks.list" => new[] { "limit", "cursor" },
        "events.read" => new[] { "after", "limit" },
        "traces.list" => new[] { "limit" },
        "logs.list" => new[] { "limit" },
        "logs.feed" => new[] { "cursor" },
        "plugins.catalog" => new[] { "q", "category" },
        "agent.sessions.list" => new[] { "scopeKind", "scopeKey", "includeArchived", "limit" },
        "agent.sessions.rollout" => new[] { "epoch", "beforeSeq", "limit" },
        "agent.sessions.attempts" => new[] { "limit" },
        "agent.sessions.subagents.list" => new[] { "includeArchived" },
        "agent.directories.list" => new[] { "targetId", "path" },
        "agent.sessions.stream" => new[] { "afterSeq", "epoch" },
        "wakes.list" => new[] { "targetSessionId" },
        _ => Array.Empty<string>()
    };

    internal static ZbaRouteMatch? Match(string method, string path, IReadOnlyList<ZbaRouteInfo>? routes = null)
    {
        foreach (var route in routes ?? RouteTable)
        {
            if (!route.Method.Equals(method, StringComparison.Ordinal)) continue;
            if (TryMatch(route, path, out var values)) return new ZbaRouteMatch(route, values);
        }

        return null;
    }

    internal static bool HasPath(string path, IReadOnlyList<ZbaRouteInfo>? routes = null)
        => (routes ?? RouteTable).Any(route => TryMatch(route, path, out _));

    /// <summary>
    /// 只有插件的幂等键需要更宽的字符集：前端生成的键形如
    /// <c>plugin:install:id@version:issued:nonce</c>，含冒号与 <c>@</c>。
    /// 其余 <c>{id}</c> 段继续走严格字符集，避免放宽所有路径段。
    /// </summary>
    private static bool AllowsExtendedSegment(ZbaRouteInfo route) => route.OperationId is "plugins.operations.get";

    private static bool TryMatch(ZbaRouteInfo route, string path, out IReadOnlyDictionary<string, string> values)
    {
        var template = route.Template;
        var allowExtended = AllowsExtendedSegment(route);
        values = Empty;
        var templateParts = template.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var pathParts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var hasWildcard = templateParts.Length > 0 && templateParts[^1].StartsWith("{*", StringComparison.Ordinal) && templateParts[^1].EndsWith('}');
        if (!hasWildcard && templateParts.Length != pathParts.Length) return false;
        if (hasWildcard && pathParts.Length < templateParts.Length) return false;

        var captured = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < templateParts.Length; index++)
        {
            var expected = templateParts[index];
            if (hasWildcard && index == templateParts.Length - 1)
            {
                var name = expected[2..^1];
                var tailSegments = new List<string>(pathParts.Length - index);
                for (var t = index; t < pathParts.Length; t++)
                {
                    if (!TryDecodeSegment(pathParts[t], false, out var seg)) return false;
                    tailSegments.Add(seg);
                }
                captured[name] = string.Join('/', tailSegments);
                break;
            }
            var actual = pathParts[index];
            if (expected.StartsWith('{') && expected.EndsWith('}'))
            {
                var name = expected[1..^1];
                if (!TryDecodeSegment(actual, allowExtended || name == "ticket", out var decoded)) return false;
                captured[name] = decoded;
            }
            else if (!expected.Equals(actual, StringComparison.Ordinal))
            {
                return false;
            }
        }

        values = captured;
        return true;
    }

    internal static bool TryDecodeSegment(string value, out string decoded)
        => TryDecodeSegment(value, false, out decoded);

    private static bool TryDecodeSegment(string value, bool allowExtended, out string decoded)
    {
        decoded = string.Empty;
        if (value.Length is 0 or > 512) return false;
        try
        {
            var result = Uri.UnescapeDataString(value);
            var maxLength = allowExtended ? 256 : 128;
            if (result.Length is 0 || result.Length > maxLength
                || result.Contains('/') || result.Contains('\\')) return false;
            if (!result.All(character => char.IsAsciiLetterOrDigit(character)
                || character is '-' or '_' or '.' or '~'
                || (allowExtended && character is ':' or '@')))
            {
                return false;
            }
            decoded = result;
            return true;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    private static readonly IReadOnlyDictionary<string, string> Empty =
        new Dictionary<string, string>(StringComparer.Ordinal);
}
