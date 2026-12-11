using System.Text;

namespace BotAgent.Domain.Agent;

public enum AgentRolloutKind
{
    UserInput = 0,
    AssistantMessage = 1,
    ToolCall = 2,
    ToolResult = 3,
    CompactionSummary = 4,
    EnvSnapshot = 5,
    PassiveContext = 6,
    SubagentReport = 7,
    SystemNotice = 8,
    Reasoning = 9,
}

public enum AgentRolloutRole
{
    System = 0,
    User = 1,
    Assistant = 2,
    Tool = 3,
}

public static class AgentRolloutCodecs
{
    public static string ToDbValue(AgentRolloutKind kind) => kind switch
    {
        AgentRolloutKind.UserInput => "user_input",
        AgentRolloutKind.AssistantMessage => "assistant_message",
        AgentRolloutKind.ToolCall => "tool_call",
        AgentRolloutKind.ToolResult => "tool_result",
        AgentRolloutKind.CompactionSummary => "compaction_summary",
        AgentRolloutKind.EnvSnapshot => "env_snapshot",
        AgentRolloutKind.PassiveContext => "passive_context",
        AgentRolloutKind.SubagentReport => "subagent_report",
        AgentRolloutKind.SystemNotice => "system_notice",
        AgentRolloutKind.Reasoning => "reasoning",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "unknown_rollout_kind"),
    };

    public static AgentRolloutKind ParseKind(string value) => value switch
    {
        "user_input" => AgentRolloutKind.UserInput,
        "assistant_message" => AgentRolloutKind.AssistantMessage,
        "tool_call" => AgentRolloutKind.ToolCall,
        "tool_result" => AgentRolloutKind.ToolResult,
        "compaction_summary" => AgentRolloutKind.CompactionSummary,
        "env_snapshot" => AgentRolloutKind.EnvSnapshot,
        "passive_context" => AgentRolloutKind.PassiveContext,
        "subagent_report" => AgentRolloutKind.SubagentReport,
        "system_notice" => AgentRolloutKind.SystemNotice,
        "reasoning" => AgentRolloutKind.Reasoning,
        _ => throw new InvalidOperationException("unknown_rollout_kind"),
    };

    public static string ToDbValue(AgentRolloutRole role) => role switch
    {
        AgentRolloutRole.System => "system",
        AgentRolloutRole.User => "user",
        AgentRolloutRole.Assistant => "assistant",
        AgentRolloutRole.Tool => "tool",
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "unknown_rollout_role"),
    };

    public static AgentRolloutRole ParseRole(string value) => value switch
    {
        "system" => AgentRolloutRole.System,
        "user" => AgentRolloutRole.User,
        "assistant" => AgentRolloutRole.Assistant,
        "tool" => AgentRolloutRole.Tool,
        _ => throw new InvalidOperationException("unknown_rollout_role"),
    };
}

/// <summary>Append-only logical conversation history entry in agent_rollout_entries.</summary>
public sealed record AgentRolloutEntry
{
    public required string SessionId { get; init; }
    public long Seq { get; init; }
    public required string EntryId { get; init; }
    public AgentRolloutKind Kind { get; init; }
    public AgentRolloutRole Role { get; init; }
    public string RunId { get; init; } = string.Empty;
    public string? ToolCallId { get; init; }
    public string? ToolName { get; init; }
    public string ContentText { get; init; } = string.Empty;
    public string PayloadJson { get; init; } = "{}";
    public long ContentBytes { get; init; }
    public bool Truncated { get; init; }
    public int CompactionEpoch { get; init; }
    public string SourceSessionId { get; init; } = string.Empty;
    public long CreatedUnix { get; init; }
}

/// <summary>Q8 persistence truncation policy capping single tool outputs at 32 KiB without corrupting UTF-8/UTF-16 sequences.</summary>
public static class RolloutTruncationPolicy
{
    public static (string Text, long OriginalBytes, bool Truncated) TruncateForPersistence(
        string? text, int maxBytes = AgentRetentionPolicy.MaxToolOutputBytes)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        var value = text ?? string.Empty;
        var totalBytes = Encoding.UTF8.GetByteCount(value);
        if (totalBytes <= maxBytes) return (value, totalBytes, false);

        var bytesUsed = 0;
        var charIndex = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            if (bytesUsed + runeBytes > maxBytes) break;
            bytesUsed += runeBytes;
            charIndex += rune.Utf16SequenceLength;
        }

        return (value[..charIndex], totalBytes, true);
    }
}
