using System.Text.Json;

namespace BotAgent.Domain.Agent;

/// <summary>Capabilities declared by an <c>IExecutionTarget</c> implementation.</summary>
public sealed record ExecutionTargetCapabilities(
    bool SupportsShell,
    bool SupportsFileRead,
    bool SupportsFileWrite,
    bool SupportsEditFile,
    bool SupportsAsyncProcess,
    bool SupportsDocker);

/// <summary>
/// Non-drifting execution binding pinned for a tool call, process handle, or suspended approval.
/// </summary>
public sealed record ExecutionBinding(
    string TargetId,
    string Cwd,
    string Shell,
    long TargetEpoch,
    string WorkingRoot)
{
    public string ToJson() => JsonSerializer.Serialize(this);

    public static ExecutionBinding? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<ExecutionBinding>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public bool Matches(ExecutionBinding other)
        => other is not null
           && string.Equals(TargetId, other.TargetId, StringComparison.Ordinal)
           && TargetEpoch == other.TargetEpoch;
}
