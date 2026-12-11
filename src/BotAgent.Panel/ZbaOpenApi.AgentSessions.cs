using System.Text.Json.Nodes;

namespace BotAgent.Panel;

internal static partial class ZbaOpenApi
{
    private static void AddAgentSessionSchemas(JsonObject schemas)
    {
        schemas["ZbaAgentSessionSummary"] = Object(
            ("sessionId", String()), ("scopeKind", String()), ("scopeKey", String()),
            ("title", String()), ("status", String()), ("isCurrent", Boolean()),
            ("activeRunId", NullableString()), ("headSeq", Integer()), ("compactionEpoch", Integer()),
            ("rolloutBytes", Integer()), ("softLimitWarning", Boolean()), ("targetId", String()),
            ("updatedAt", DateTimeString()), ("approvalMode", String()), ("cwd", String()));
        schemas["ZbaAgentSessionPage"] = Object(
            ("items", Array(Ref("ZbaAgentSessionSummary"))),
            ("workspaceTotalBytes", Integer()),
            ("softLimitWarning", Boolean()),
            ("defaultApprovalMode", String()));
        schemas["ZbaAgentSessionCreateRequest"] = Object(
            ("title", NullableString()), ("modelProfileId", NullableString()),
            ("targetId", NullableString()), ("cwd", NullableString()),
            ("idempotencyKey", NullableString()), ("approvalMode", NullableString()));
        schemas["ZbaAgentApprovalModeRequest"] = RequiredObject(["approvalMode"],
            ("approvalMode", String()), ("idempotencyKey", NullableString()));
        schemas["ZbaWorkspaceApprovalDefaultResponse"] = Object(
            ("defaultApprovalMode", String()));
        schemas["ZbaAgentPromptRequest"] = RequiredObject(["text"],
            ("text", String()), ("idempotencyKey", NullableString()));
        schemas["ZbaAgentInputRequest"] = RequiredObject(["kind", "text"],
            ("kind", String()), ("text", String()), ("idempotencyKey", NullableString()));
        schemas["ZbaAgentInputUpdateRequest"] = Object(
            ("text", NullableString()), ("promoteToSteer", Boolean()), ("idempotencyKey", NullableString()));
        schemas["ZbaAgentInputReorderRequest"] = RequiredObject(["orderedInputIds"],
            ("orderedInputIds", Array(String())), ("idempotencyKey", NullableString()));
        schemas["ZbaAgentOptionalActionRequest"] = Object(
            ("reasonCode", NullableString()), ("idempotencyKey", NullableString()));
        schemas["ZbaAgentInputView"] = Object(
            ("inputId", String()), ("sessionId", String()), ("kind", String()), ("state", String()),
            ("sortOrder", Integer()), ("text", String()), ("sourceKind", String()),
            ("consumedRunId", NullableString()), ("createdAt", DateTimeString()), ("updatedAt", DateTimeString()));
        schemas["ZbaAgentInputListResponse"] = Object(
            ("sessionId", String()), ("items", Array(Ref("ZbaAgentInputView"))));
        schemas["ZbaAgentActionResult"] = Object(
            ("accepted", Boolean()), ("replayed", Boolean()), ("reasonCode", String()),
            ("sessionId", NullableString()), ("inputId", NullableString()), ("runId", NullableString()));
        schemas["ZbaAgentForkRequest"] = Object(
            ("throughSeq", NullableInteger()), ("title", NullableString()), ("idempotencyKey", NullableString()));
        schemas["ZbaAgentRolloutEntryView"] = Object(
            ("entryId", String()), ("seq", Integer()), ("kind", String()), ("role", String()),
            ("runId", String()), ("toolCallId", NullableString()), ("toolName", NullableString()),
            ("contentText", String()), ("payloadJson", String()), ("contentBytes", Integer()),
            ("truncated", Boolean()), ("compactionEpoch", Integer()), ("sourceSessionId", String()),
            ("createdAt", DateTimeString()));
        schemas["ZbaAgentRolloutPage"] = Object(
            ("sessionId", String()), ("headSeq", Integer()), ("compactionEpoch", Integer()),
            ("nextBeforeSeq", NullableInteger()), ("items", Array(Ref("ZbaAgentRolloutEntryView"))));
        schemas["ZbaAgentAttemptView"] = Object(
            ("attemptId", String()), ("runId", String()), ("stepIndex", Integer()), ("attemptIndex", Integer()),
            ("protocolMode", String()), ("fallbackReason", String()), ("providerId", String()),
            ("modelId", String()), ("status", String()), ("promptTokens", Integer()),
            ("completionTokens", Integer()), ("cachedPromptTokens", NullableInteger()),
            ("durationMs", Integer()), ("errorCode", String()), ("safeErrorSummary", String()),
            ("createdAt", DateTimeString()));
        schemas["ZbaAgentAttemptPage"] = Object(
            ("sessionId", String()), ("items", Array(Ref("ZbaAgentAttemptView"))));
        schemas["ZbaAgentSearchRequest"] = RequiredObject(["query"],
            ("query", String()), ("scopeKind", NullableString()),
            ("sessionIds", Array(String())), ("limit", Integer()));
        schemas["ZbaAgentSearchHitView"] = Object(
            ("sessionId", String()), ("sourceSessionId", String()), ("entryId", String()),
            ("seq", Integer()), ("kind", String()), ("snippet", String()),
            ("startOffset", Integer()), ("totalChars", Integer()), ("createdAt", DateTimeString()));
        schemas["ZbaAgentSearchResponse"] = Object(
            ("query", String()), ("hits", Array(Ref("ZbaAgentSearchHitView"))));
        schemas["ZbaSubagentSummary"] = Object(
            ("childSessionId", String()), ("parentSessionId", String()), ("title", String()),
            ("state", String()), ("delegatedTools", Array(String())), ("modelProfileId", String()),
            ("inheritContext", Boolean()), ("lastReportSeq", Integer()),
            ("createdAt", DateTimeString()), ("updatedAt", DateTimeString()),
            ("approvalMode", String()));
        schemas["ZbaSubagentListResponse"] = Object(
            ("parentSessionId", String()), ("items", Array(Ref("ZbaSubagentSummary"))));
        schemas["ZbaSubagentControlRequest"] = RequiredObject(["action"],
            ("action", String()), ("text", NullableString()), ("idempotencyKey", NullableString()));
        schemas["ZbaSubagentControlResult"] = Object(
            ("ok", Boolean()), ("childSessionId", String()), ("action", String()),
            ("state", String()), ("reasonCode", String()));
        schemas["ZbaAgentDirectoryEntry"] = Object(
            ("name", String()), ("fullPath", String()), ("hasWorkspaceMarker", Boolean()));
        schemas["ZbaAgentDirectoryListResponse"] = Object(
            ("ok", Boolean()), ("targetId", String()), ("currentPath", String()),
            ("parentPath", NullableString()), ("suggestedRoots", Array(String())),
            ("directories", Array(Ref("ZbaAgentDirectoryEntry"))), ("errorCode", NullableString()));
        schemas["ZbaAgentSessionTargetRequest"] = RequiredObject(["targetId"],
            ("targetId", String()), ("cwd", NullableString()), ("idempotencyKey", NullableString()));
        schemas["ZbaAgentStreamFrame"] = Object(
            ("seq", Integer()), ("sessionId", String()), ("runId", String()),
            ("stepIndex", Integer()), ("kind", String()), ("timestamp", DateTimeString()),
            ("text", NullableString()), ("toolCallId", NullableString()),
            ("toolName", NullableString()), ("argumentsJson", NullableString()),
            ("ok", NullableBoolean()), ("durationMs", NullableInteger()),
            ("autoApproved", NullableBoolean()), ("reasonCode", NullableString()));
    }
}
