namespace BotAgent.Domain.Agent;

public enum ToolProtocolMode
{
    NativeTools = 0,
    JsonFallback = 1,
}

public enum AgentModelAttemptStatus
{
    Started = 0,
    Succeeded = 1,
    Failed = 2,
    Cancelled = 3,
    Retrying = 4,
}

public static class AgentModelAttemptCodecs
{
    public static string ToDbValue(ToolProtocolMode mode) => mode switch
    {
        ToolProtocolMode.NativeTools => "native_tools",
        ToolProtocolMode.JsonFallback => "json_fallback",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "unknown_protocol_mode"),
    };

    public static ToolProtocolMode ParseProtocolMode(string value) => value switch
    {
        "native_tools" => ToolProtocolMode.NativeTools,
        "json_fallback" => ToolProtocolMode.JsonFallback,
        _ => throw new InvalidOperationException("unknown_protocol_mode"),
    };

    public static string ToDbValue(AgentModelAttemptStatus status) => status switch
    {
        AgentModelAttemptStatus.Started => "started",
        AgentModelAttemptStatus.Succeeded => "succeeded",
        AgentModelAttemptStatus.Failed => "failed",
        AgentModelAttemptStatus.Cancelled => "cancelled",
        AgentModelAttemptStatus.Retrying => "retrying",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "unknown_attempt_status"),
    };

    public static AgentModelAttemptStatus ParseStatus(string value) => value switch
    {
        "started" => AgentModelAttemptStatus.Started,
        "succeeded" => AgentModelAttemptStatus.Succeeded,
        "failed" => AgentModelAttemptStatus.Failed,
        "cancelled" => AgentModelAttemptStatus.Cancelled,
        "retrying" => AgentModelAttemptStatus.Retrying,
        _ => throw new InvalidOperationException("unknown_attempt_status"),
    };
}

/// <summary>Diagnostic model attempt ledger stored independently from logical Rollout history.</summary>
public sealed record AgentModelAttempt
{
    public required string AttemptId { get; init; }
    public required string SessionId { get; init; }
    public required string RunId { get; init; }
    public int StepIndex { get; init; }
    public int AttemptIndex { get; init; }
    public ToolProtocolMode ProtocolMode { get; init; }
    public string FallbackReason { get; init; } = string.Empty;
    public string ProviderId { get; init; } = string.Empty;
    public string ModelId { get; init; } = string.Empty;
    public AgentModelAttemptStatus Status { get; init; }
    public long HeadSeqBoundary { get; init; }
    public string? ResultEntryId { get; init; }
    public int PromptTokens { get; init; }
    public int CompletionTokens { get; init; }
    public int? CachedPromptTokens { get; init; }
    public int? CacheWriteTokens { get; init; }
    public long DurationMs { get; init; }
    public string ErrorCode { get; init; } = string.Empty;
    public string SafeErrorSummary { get; init; } = string.Empty;
    public long CreatedUnix { get; init; }
}
