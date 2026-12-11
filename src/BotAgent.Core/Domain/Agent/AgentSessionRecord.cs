namespace BotAgent.Domain.Agent;

public enum AgentSessionStatus
{
    Active = 0,
    Archived = 1,
    Deleted = 2,
}

public enum ApprovalGranularity
{
    ToolLevel = 0,
    TaskPreGate = 1,
    FullAccess = 2,
}

public static class AgentSessionCodecs
{
    public static string ToDbValue(AgentSessionStatus status) => status switch
    {
        AgentSessionStatus.Active => "active",
        AgentSessionStatus.Archived => "archived",
        AgentSessionStatus.Deleted => "deleted",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "unknown_session_status"),
    };

    public static AgentSessionStatus ParseStatus(string value) => value switch
    {
        "active" => AgentSessionStatus.Active,
        "archived" => AgentSessionStatus.Archived,
        "deleted" => AgentSessionStatus.Deleted,
        _ => throw new InvalidOperationException("unknown_session_status"),
    };

    public static string ToDbValue(ApprovalGranularity granularity) => granularity switch
    {
        ApprovalGranularity.ToolLevel => "tool_level",
        ApprovalGranularity.TaskPreGate => "task_pre_gate",
        ApprovalGranularity.FullAccess => "full_access",
        _ => throw new ArgumentOutOfRangeException(nameof(granularity), granularity, "unknown_approval_granularity"),
    };

    public static ApprovalGranularity ParseGranularity(string value) => value switch
    {
        "tool_level" => ApprovalGranularity.ToolLevel,
        "task_pre_gate" => ApprovalGranularity.TaskPreGate,
        "full_access" => ApprovalGranularity.FullAccess,
        _ => throw new InvalidOperationException("unknown_approval_granularity"),
    };

    public static bool TryParseGranularity(string? value, out ApprovalGranularity granularity)
    {
        switch (value?.Trim())
        {
            case "tool_level":
                granularity = ApprovalGranularity.ToolLevel;
                return true;
            case "task_pre_gate":
                granularity = ApprovalGranularity.TaskPreGate;
                return true;
            case "full_access":
                granularity = ApprovalGranularity.FullAccess;
                return true;
            default:
                granularity = ApprovalGranularity.ToolLevel;
                return false;
        }
    }
}

/// <summary>Immutable persistent Agent session snapshot backed by SQLite v16 agent_sessions.</summary>
public sealed record AgentSessionRecord
{
    public required string SessionId { get; init; }
    public AgentScopeKind ScopeKind { get; init; }
    public required string ScopeKey { get; init; }
    public string Title { get; init; } = "默认会话";
    public bool AutoNamed { get; init; } = true;
    public AgentSessionStatus Status { get; init; } = AgentSessionStatus.Active;
    public bool IsCurrent { get; init; }
    public string? ActiveRunId { get; init; }
    public long CurrentHeadSeq { get; init; }
    public string? ActiveCompactionId { get; init; }
    public int CompactionEpoch { get; init; }
    public string? ParentSessionId { get; init; }
    public string? ForkedFromSessionId { get; init; }
    public long? ForkedAtSeq { get; init; }
    public string TargetId { get; init; } = "local.container";
    public string Cwd { get; init; } = string.Empty;
    public string ModelProfileId { get; init; } = string.Empty;
    public ApprovalGranularity ApprovalGranularity { get; init; } = ApprovalGranularity.ToolLevel;
    public long RolloutBytes { get; init; }
    public int TurnCount { get; init; }
    public long CreatedUnix { get; init; }
    public long UpdatedUnix { get; init; }
    public long LastActivityUnix { get; init; }
}
