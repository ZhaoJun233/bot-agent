namespace BotAgent.Domain.Agent;

public enum AgentInputKind
{
    Prompt = 0,
    Steer = 1,
    FollowUp = 2,
    Context = 3,
}

public enum AgentInputState
{
    Pending = 0,
    Consumed = 1,
    Cancelled = 2,
    Expired = 3,
}

public static class AgentInputCodecs
{
    private static readonly HashSet<string> ValidSources = new(StringComparer.Ordinal)
    {
        "web", "chat_cmd", "natural", "subagent", "schedule", "wake"
    };

    public static string ToDbValue(AgentInputKind kind) => kind switch
    {
        AgentInputKind.Prompt => "prompt",
        AgentInputKind.Steer => "steer",
        AgentInputKind.FollowUp => "followup",
        AgentInputKind.Context => "context",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "unknown_input_kind"),
    };

    public static AgentInputKind ParseKind(string value) => value switch
    {
        "prompt" => AgentInputKind.Prompt,
        "steer" => AgentInputKind.Steer,
        "followup" => AgentInputKind.FollowUp,
        "context" => AgentInputKind.Context,
        _ => throw new InvalidOperationException("unknown_input_kind"),
    };

    public static string ToDbValue(AgentInputState state) => state switch
    {
        AgentInputState.Pending => "pending",
        AgentInputState.Consumed => "consumed",
        AgentInputState.Cancelled => "cancelled",
        AgentInputState.Expired => "expired",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "unknown_input_state"),
    };

    public static AgentInputState ParseState(string value) => value switch
    {
        "pending" => AgentInputState.Pending,
        "consumed" => AgentInputState.Consumed,
        "cancelled" => AgentInputState.Cancelled,
        "expired" => AgentInputState.Expired,
        _ => throw new InvalidOperationException("unknown_input_state"),
    };

    public static bool IsValidSourceKind(string sourceKind)
        => !string.IsNullOrEmpty(sourceKind) && ValidSources.Contains(sourceKind);
}

/// <summary>Queued driver input for a persistent Agent session.</summary>
public sealed record AgentInputQueueItem
{
    public required string InputId { get; init; }
    public required string SessionId { get; init; }
    public AgentInputKind Kind { get; init; }
    public AgentInputState State { get; init; } = AgentInputState.Pending;
    public int SortOrder { get; init; }
    public string? IdempotencyKey { get; init; }
    public string ContentDigest { get; init; } = string.Empty;
    public string PayloadJson { get; init; } = "{}";
    public required string SourceKind { get; init; }
    public string? ConsumedRunId { get; init; }
    public long CreatedUnix { get; init; }
    public long UpdatedUnix { get; init; }
}
