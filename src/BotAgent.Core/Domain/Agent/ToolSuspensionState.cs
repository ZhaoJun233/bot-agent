using System.Security.Cryptography;
using System.Text;

namespace BotAgent.Domain.Agent;

public enum ToolSuspensionStatus
{
    Waiting = 0,
    Approved = 1,
    Rejected = 2,
    Expired = 3,
    Cancelled = 4,
    LostOnRestart = 5,
}

public static class ToolSuspensionCodecs
{
    public static string ToDbValue(ToolSuspensionStatus status) => status switch
    {
        ToolSuspensionStatus.Waiting => "waiting",
        ToolSuspensionStatus.Approved => "approved",
        ToolSuspensionStatus.Rejected => "rejected",
        ToolSuspensionStatus.Expired => "expired",
        ToolSuspensionStatus.Cancelled => "cancelled",
        ToolSuspensionStatus.LostOnRestart => "lost_on_restart",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "unknown_suspension_status"),
    };

    public static ToolSuspensionStatus ParseStatus(string value) => value switch
    {
        "waiting" => ToolSuspensionStatus.Waiting,
        "approved" => ToolSuspensionStatus.Approved,
        "rejected" => ToolSuspensionStatus.Rejected,
        "expired" => ToolSuspensionStatus.Expired,
        "cancelled" => ToolSuspensionStatus.Cancelled,
        "lost_on_restart" => ToolSuspensionStatus.LostOnRestart,
        _ => throw new InvalidOperationException("unknown_suspension_status"),
    };
}

/// <summary>
/// Persisted tool-level approval suspension record (SQLite v17 agent_tool_suspensions).
/// Never stores HMAC keys or signed ApprovalTicket signatures.
/// </summary>
public sealed record ToolSuspensionState
{
    public required string SuspensionId { get; init; }
    public required string SessionId { get; init; }
    public required string RunId { get; init; }
    public int StepIndex { get; init; }
    public required string ApprovalRequestId { get; init; }
    public required string ToolCallId { get; init; }
    public required string ToolId { get; init; }
    public required string ArgsDigest { get; init; }
    public string ArgsJson { get; init; } = "{}";
    public required string ExecutionBindingJson { get; init; }
    public int PolicyVersion { get; init; }
    public ApprovalGranularity Granularity { get; init; } = ApprovalGranularity.ToolLevel;
    public ToolSuspensionStatus State { get; init; } = ToolSuspensionStatus.Waiting;
    public long ExpiresUnix { get; init; }
    public long CreatedUnix { get; init; }
    public long? DecidedUnix { get; init; }

    public static string ComputeArgsDigest(string? normalizedArgsJson)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedArgsJson ?? "{}"))).ToLowerInvariant();
}
