namespace BotAgent.Domain.Agent;

public enum AgentStreamEventKind
{
    RunStarted = 0,
    StepStarted = 1,
    ReasoningDelta = 2,
    ReasoningDone = 3,
    AssistantDelta = 4,
    AssistantDone = 5,
    ToolCallDelta = 6,
    ToolCallStarted = 7,
    ToolCallOutputDelta = 8,
    ToolCallCompleted = 9,
    ApprovalWaiting = 10,
    RunCompleted = 11,
    RunFailed = 12,
    RunCancelled = 13,
}

public static class AgentStreamEventCodecs
{
    public static string ToWireValue(AgentStreamEventKind kind) => kind switch
    {
        AgentStreamEventKind.RunStarted => "run_started",
        AgentStreamEventKind.StepStarted => "step_started",
        AgentStreamEventKind.ReasoningDelta => "reasoning_delta",
        AgentStreamEventKind.ReasoningDone => "reasoning_done",
        AgentStreamEventKind.AssistantDelta => "assistant_delta",
        AgentStreamEventKind.AssistantDone => "assistant_done",
        AgentStreamEventKind.ToolCallDelta => "tool_call_delta",
        AgentStreamEventKind.ToolCallStarted => "tool_call_started",
        AgentStreamEventKind.ToolCallOutputDelta => "tool_call_output_delta",
        AgentStreamEventKind.ToolCallCompleted => "tool_call_completed",
        AgentStreamEventKind.ApprovalWaiting => "approval_waiting",
        AgentStreamEventKind.RunCompleted => "run_completed",
        AgentStreamEventKind.RunFailed => "run_failed",
        AgentStreamEventKind.RunCancelled => "run_cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "unknown_stream_event_kind"),
    };

    public static bool TryParseWireValue(string? value, out AgentStreamEventKind kind)
    {
        switch (value)
        {
            case "run_started": kind = AgentStreamEventKind.RunStarted; return true;
            case "step_started": kind = AgentStreamEventKind.StepStarted; return true;
            case "reasoning_delta": kind = AgentStreamEventKind.ReasoningDelta; return true;
            case "reasoning_done": kind = AgentStreamEventKind.ReasoningDone; return true;
            case "assistant_delta": kind = AgentStreamEventKind.AssistantDelta; return true;
            case "assistant_done": kind = AgentStreamEventKind.AssistantDone; return true;
            case "tool_call_delta": kind = AgentStreamEventKind.ToolCallDelta; return true;
            case "tool_call_started": kind = AgentStreamEventKind.ToolCallStarted; return true;
            case "tool_call_output_delta": kind = AgentStreamEventKind.ToolCallOutputDelta; return true;
            case "tool_call_completed": kind = AgentStreamEventKind.ToolCallCompleted; return true;
            case "approval_waiting": kind = AgentStreamEventKind.ApprovalWaiting; return true;
            case "run_completed": kind = AgentStreamEventKind.RunCompleted; return true;
            case "run_failed": kind = AgentStreamEventKind.RunFailed; return true;
            case "run_cancelled": kind = AgentStreamEventKind.RunCancelled; return true;
            default: kind = default; return false;
        }
    }
}

/// <summary>Immutable live execution stream frame emitted per session run step.</summary>
public sealed record AgentStreamFrame
{
    public long Seq { get; init; }
    public required string SessionId { get; init; }
    public required string RunId { get; init; }
    public int StepIndex { get; init; }
    public AgentStreamEventKind Kind { get; init; }
    public DateTimeOffset Timestamp { get; init; }
    public string? Text { get; init; }
    public string? ToolCallId { get; init; }
    public string? ToolName { get; init; }
    public string? ArgumentsJson { get; init; }
    public bool? Ok { get; init; }
    public long? DurationMs { get; init; }
    public bool? AutoApproved { get; init; }
    public string? ReasonCode { get; init; }
}
