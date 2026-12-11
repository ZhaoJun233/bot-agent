using System.Text.Json.Serialization;

namespace BotAgent.Panel;

public sealed record ZbaAgentSessionSummary(
    string SessionId,
    string ScopeKind,
    string ScopeKey,
    string Title,
    string Status,
    bool IsCurrent,
    string? ActiveRunId,
    long HeadSeq,
    int CompactionEpoch,
    long RolloutBytes,
    bool SoftLimitWarning,
    string TargetId,
    DateTimeOffset UpdatedAt,
    string ApprovalMode = "tool_level",
    string Cwd = "")
{
    public override string ToString() => "ZbaAgentSessionSummary";
}

public sealed record ZbaAgentSessionPage(
    IReadOnlyList<ZbaAgentSessionSummary> Items,
    long WorkspaceTotalBytes,
    bool SoftLimitWarning,
    string DefaultApprovalMode = "tool_level")
{
    public override string ToString() => "ZbaAgentSessionPage";
}

public sealed record ZbaAgentSessionCreateRequest(
    string? Title = null,
    string? ModelProfileId = null,
    string? TargetId = null,
    string? Cwd = null,
    string? IdempotencyKey = null,
    string? ApprovalMode = null)
{
    public override string ToString() => "ZbaAgentSessionCreateRequest";
}

public sealed record ZbaAgentApprovalModeRequest(
    [property: JsonRequired] string ApprovalMode,
    string? IdempotencyKey = null)
{
    public override string ToString() => "ZbaAgentApprovalModeRequest";
}

public sealed record ZbaWorkspaceApprovalDefaultResponse(string DefaultApprovalMode)
{
    public override string ToString() => "ZbaWorkspaceApprovalDefaultResponse";
}

public sealed record ZbaAgentPromptRequest(
    [property: JsonRequired] string Text,
    string? IdempotencyKey = null)
{
    public override string ToString() => "ZbaAgentPromptRequest";
}

public sealed record ZbaAgentInputRequest(
    [property: JsonRequired] string Kind,
    [property: JsonRequired] string Text,
    string? IdempotencyKey = null)
{
    public override string ToString() => "ZbaAgentInputRequest";
}

public sealed record ZbaAgentInputUpdateRequest(
    string? Text = null,
    bool PromoteToSteer = false,
    string? IdempotencyKey = null)
{
    public override string ToString() => "ZbaAgentInputUpdateRequest";
}

public sealed record ZbaAgentInputReorderRequest(
    [property: JsonRequired] IReadOnlyList<string> OrderedInputIds,
    string? IdempotencyKey = null)
{
    public override string ToString() => "ZbaAgentInputReorderRequest";
}

public sealed record ZbaAgentOptionalActionRequest(
    string? ReasonCode = null,
    string? IdempotencyKey = null)
{
    public override string ToString() => "ZbaAgentOptionalActionRequest";
}

public sealed record ZbaAgentInputView(
    string InputId,
    string SessionId,
    string Kind,
    string State,
    int SortOrder,
    string Text,
    string SourceKind,
    string? ConsumedRunId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public override string ToString() => "ZbaAgentInputView";
}

public sealed record ZbaAgentInputListResponse(
    string SessionId,
    IReadOnlyList<ZbaAgentInputView> Items)
{
    public override string ToString() => "ZbaAgentInputListResponse";
}

public sealed record ZbaAgentActionResult(
    bool Accepted,
    bool Replayed,
    string ReasonCode,
    string? SessionId,
    string? InputId,
    string? RunId)
{
    public override string ToString() => "ZbaAgentActionResult";
}

public sealed record ZbaAgentForkRequest(
    long? ThroughSeq = null,
    string? Title = null,
    string? IdempotencyKey = null)
{
    public override string ToString() => "ZbaAgentForkRequest";
}

public sealed record ZbaAgentRolloutEntryView(
    string EntryId,
    long Seq,
    string Kind,
    string Role,
    string RunId,
    string? ToolCallId,
    string? ToolName,
    string ContentText,
    string PayloadJson,
    long ContentBytes,
    bool Truncated,
    int CompactionEpoch,
    string SourceSessionId,
    DateTimeOffset CreatedAt)
{
    public override string ToString() => "ZbaAgentRolloutEntryView";
}

public sealed record ZbaAgentRolloutPage(
    string SessionId,
    long HeadSeq,
    int CompactionEpoch,
    long? NextBeforeSeq,
    IReadOnlyList<ZbaAgentRolloutEntryView> Items)
{
    public override string ToString() => "ZbaAgentRolloutPage";
}

public sealed record ZbaAgentAttemptView(
    string AttemptId,
    string RunId,
    int StepIndex,
    int AttemptIndex,
    string ProtocolMode,
    string FallbackReason,
    string ProviderId,
    string ModelId,
    string Status,
    int PromptTokens,
    int CompletionTokens,
    int? CachedPromptTokens,
    long DurationMs,
    string ErrorCode,
    string SafeErrorSummary,
    DateTimeOffset CreatedAt)
{
    public override string ToString() => "ZbaAgentAttemptView";
}

public sealed record ZbaAgentAttemptPage(
    string SessionId,
    IReadOnlyList<ZbaAgentAttemptView> Items)
{
    public override string ToString() => "ZbaAgentAttemptPage";
}

public sealed record ZbaAgentSearchRequest(
    [property: JsonRequired] string Query,
    string? ScopeKind = "workspace_owner",
    IReadOnlyList<string>? SessionIds = null,
    int Limit = 50)
{
    public override string ToString() => "ZbaAgentSearchRequest";
}

public sealed record ZbaAgentSearchHitView(
    string SessionId,
    string SourceSessionId,
    string EntryId,
    long Seq,
    string Kind,
    string Snippet,
    int StartOffset,
    int TotalChars,
    DateTimeOffset CreatedAt)
{
    public override string ToString() => "ZbaAgentSearchHitView";
}

public sealed record ZbaAgentSearchResponse(
    string Query,
    IReadOnlyList<ZbaAgentSearchHitView> Hits)
{
    public override string ToString() => "ZbaAgentSearchResponse";
}

public sealed record ZbaSubagentSummary(
    string ChildSessionId,
    string ParentSessionId,
    string Title,
    string State,
    IReadOnlyList<string> DelegatedTools,
    string ModelProfileId,
    bool InheritContext,
    long LastReportSeq,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string ApprovalMode = "tool_level")
{
    public override string ToString() => "ZbaSubagentSummary";
}

public sealed record ZbaSubagentListResponse(
    string ParentSessionId,
    IReadOnlyList<ZbaSubagentSummary> Items)
{
    public override string ToString() => "ZbaSubagentListResponse";
}

public sealed record ZbaSubagentControlRequest(
    [property: JsonRequired] string Action,
    string? Text = null,
    string? IdempotencyKey = null)
{
    public override string ToString() => "ZbaSubagentControlRequest";
}

public sealed record ZbaSubagentControlResult(
    bool Ok,
    string ChildSessionId,
    string Action,
    string State,
    string ReasonCode)
{
    public override string ToString() => "ZbaSubagentControlResult";
}

public sealed record ZbaAgentDirectoryEntry(
    string Name,
    string FullPath,
    bool HasWorkspaceMarker)
{
    public override string ToString() => "ZbaAgentDirectoryEntry";
}

public sealed record ZbaAgentDirectoryListResponse(
    bool Ok,
    string TargetId,
    string CurrentPath,
    string? ParentPath,
    IReadOnlyList<string> SuggestedRoots,
    IReadOnlyList<ZbaAgentDirectoryEntry> Directories,
    string? ErrorCode = null)
{
    public override string ToString() => "ZbaAgentDirectoryListResponse";
}

public sealed record ZbaAgentSessionTargetRequest(
    [property: JsonRequired] string TargetId,
    string? Cwd = null,
    string? IdempotencyKey = null)
{
    public override string ToString() => "ZbaAgentSessionTargetRequest";
}

public sealed record ZbaAgentStreamFrame(
    long Seq,
    string SessionId,
    string RunId,
    int StepIndex,
    string Kind,
    DateTimeOffset Timestamp,
    string? Text = null,
    string? ToolCallId = null,
    string? ToolName = null,
    string? ArgumentsJson = null,
    bool? Ok = null,
    long? DurationMs = null,
    bool? AutoApproved = null,
    string? ReasonCode = null)
{
    public override string ToString() => "ZbaAgentStreamFrame";
}

public sealed record ZbaStreamAuthResult(
    bool Ok,
    string? SessionId,
    long AfterSeq,
    ConfigurationCaller? Caller,
    ZbaResponse? ErrorResponse,
    string? StreamEpoch = null)
{
    public override string ToString() => "ZbaStreamAuthResult";
}
