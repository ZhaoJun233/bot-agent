using BotAgent.Domain.Agent;
using BotAgent.Services.Agent;

namespace BotAgent.Domain.Ports;

public sealed record TargetFileReadResult(bool Ok, string Content, long TotalBytes, bool Truncated, string? ErrorCode);
public sealed record TargetFileWriteResult(bool Ok, long BytesWritten, string? ErrorCode);
public sealed record TargetProcessStartResult(bool Ok, string? ProcessHandleId, int? ExitCode, string Stdout, string Stderr, bool Completed, bool Truncated, string? ErrorCode);
public sealed record TargetProcessIoResult(bool Ok, bool Exited, int? ExitCode, string Stdout, string Stderr, bool Truncated, string? ErrorCode);
public sealed record WorkspaceDiscoveryResult(IReadOnlyList<SkillMetadata> Skills, string? AgentsMdEscaped, string AgentsMdHash, bool Partial, string? ReasonCode);

/// <summary>Execution target abstraction separating file/process/discovery operations from orchestration.</summary>
public interface IExecutionTarget
{
    string TargetId { get; }
    ExecutionTargetCapabilities Capabilities { get; }

    ValueTask<ExecutionBinding> BindAsync(string requestedCwd, CancellationToken ct = default);
    ValueTask<TargetFileReadResult> ReadFileAsync(ExecutionBinding binding, string path, int maxChars, CancellationToken ct = default);
    ValueTask<TargetFileWriteResult> WriteFileAsync(ExecutionBinding binding, string path, string content, CancellationToken ct = default);
    ValueTask<TargetFileWriteResult> EditFileAsync(ExecutionBinding binding, string path, string oldText, string newText, bool replaceAll, CancellationToken ct = default);

    ValueTask<TargetProcessStartResult> StartCommandAsync(ExecutionBinding binding, string command, string? workDirOverride, TimeSpan waitTimeout, bool background, CancellationToken ct = default);
    ValueTask<TargetProcessIoResult> WriteStdinAsync(ExecutionBinding binding, string processHandleId, string? stdinText, bool closeStdin, TimeSpan waitTimeout, CancellationToken ct = default);
    ValueTask<bool> TerminateProcessAsync(ExecutionBinding binding, string processHandleId, CancellationToken ct = default);

    ValueTask<WorkspaceDiscoveryResult> DiscoverWorkspaceAsync(ExecutionBinding binding, IReadOnlyList<string> allowlistedRoots, CancellationToken ct = default);
}

public interface IExecutionTargetMetadata
{
    string OsDescription { get; }
}

public interface IExecutionTargetRegistry
{
    bool TryGet(string targetId, out IExecutionTarget? target);
    IReadOnlyList<ExecutionTargetDescriptor> ListDescriptors();
}
