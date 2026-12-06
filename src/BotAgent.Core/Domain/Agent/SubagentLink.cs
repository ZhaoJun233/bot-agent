namespace BotAgent.Domain.Agent;

/// <summary>Lifecycle states for single-layer asynchronous subagents (Phase C / ADR-0014).</summary>
public enum SubagentState
{
    Idle = 0,
    Running = 1,
    WaitingApproval = 2,
    Completed = 3,
    Failed = 4,
    Stopped = 5,
    Archived = 6,
}

public static class SubagentStateCodec
{
    public static string ToDb(SubagentState state) => state switch
    {
        SubagentState.Idle => "idle",
        SubagentState.Running => "running",
        SubagentState.WaitingApproval => "waiting_approval",
        SubagentState.Completed => "completed",
        SubagentState.Failed => "failed",
        SubagentState.Stopped => "stopped",
        SubagentState.Archived => "archived",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "unknown_subagent_state"),
    };

    public static SubagentState Parse(string value) => value switch
    {
        "idle" => SubagentState.Idle,
        "running" => SubagentState.Running,
        "waiting_approval" => SubagentState.WaitingApproval,
        "completed" => SubagentState.Completed,
        "failed" => SubagentState.Failed,
        "stopped" => SubagentState.Stopped,
        "archived" => SubagentState.Archived,
        _ => throw new InvalidOperationException("unknown_subagent_state"),
    };

    public static bool IsInFlight(SubagentState state)
        => state is SubagentState.Running or SubagentState.WaitingApproval;

    public static bool IsTerminal(SubagentState state)
        => state is SubagentState.Completed or SubagentState.Failed or SubagentState.Stopped or SubagentState.Archived;
}

public sealed record SubagentDelegation(
    IReadOnlyList<string> DelegatedTools,
    string ModelProfileId,
    bool InheritContext,
    long? InheritedAtSeq);

public sealed record SubagentProgress(
    long LastReportSeq,
    string? LastTerminalRunId,
    string? LastWakeupInputId,
    long CreatedUnix,
    long UpdatedUnix);

public sealed record SubagentLink(
    string ChildSessionId,
    string ParentSessionId,
    AgentScopeKind RootScopeKind,
    string RootScopeKey,
    string Title,
    SubagentState State,
    SubagentDelegation Delegation,
    SubagentProgress Progress);

/// <summary>Single-layer admission, tool narrowing, and forbidden-capability guards (Q7 / ADR-0014).</summary>
public static class SubagentPolicy
{
    public const int HardMaxGlobalActive = 6;
    public const int HardMaxPerRootActive = 2;

    public static readonly IReadOnlyList<string> DefaultReadOnlyTools = ["read", "search_sessions"];

    public static bool IsForbiddenForSubagent(string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return true;
        var trimmed = toolName.Trim();
        if (trimmed.Equals("send_message", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("spawn_agent", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("agent_control", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("qq_send", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("im_send", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("platform_send", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return trimmed.Contains("send_message", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("im.", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("platform.send", StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<string> ComputeDelegatedTools(
        IReadOnlySet<string> parentAllowedTools,
        IReadOnlyList<string>? requestedTools)
    {
        ArgumentNullException.ThrowIfNull(parentAllowedTools);

        var candidates = requestedTools is { Count: > 0 }
            ? requestedTools
            : DefaultReadOnlyTools;

        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var name = raw.Trim();
            if (IsForbiddenForSubagent(name)) continue;
            if (parentAllowedTools.Contains(name)) result.Add(name);
        }

        if (requestedTools is null or { Count: 0 }
            && parentAllowedTools.Contains("read")
            && !IsForbiddenForSubagent("read"))
        {
            result.Add("read");
        }

        return result.ToArray();
    }
}
