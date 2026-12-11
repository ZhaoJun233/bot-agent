using BotAgent.Domain.Agent;

namespace BotAgent.ExecutionNode.Protocol;

/// <summary>Phase E protocol constants for remote .NET 10 NativeAOT execution nodes.</summary>
public static class ExecutionNodeProtocolLimits
{
    public const int MaxFrameBytes = 4 * 1024 * 1024;
    public const int HandshakeTimeoutSeconds = 5;
    public const int DefaultRpcTimeoutSeconds = 60;
    public const int DefaultPairingTtlSeconds = 120;
    public const int MaxPairingTtlSeconds = 900;
    public const string EphemeralTokenEnvVar = "BOTAGENT_EPHEMERAL_API_TOKEN";
    public const string TargetPrefix = "node:";
    public const string OpListDirectories = "fs.list_dirs";
}

public sealed record NodeHello(
    string Version,
    string BootId,
    string Os,
    string Arch,
    string Shell,
    string AgentHome);

public sealed record NodeEnvelope(
    string MessageId,
    string Kind,
    string PayloadJson);

public sealed record NodeAuthHello(
    string NodeId,
    string PairingToken,
    string ServerPinSha256,
    NodeHello Hello)
{
    public override string ToString() => "NodeAuthHello";
}

public sealed record NodeAuthAck(
    bool Accepted,
    string? ReasonCode,
    string? AssignedTargetId,
    long TargetEpoch,
    string? ServerPinSha256,
    bool ApiEnabled);

public sealed record NodeRpcRequest(
    string RequestId,
    string Op,
    string PayloadJson);

public sealed record NodeRpcResponse(
    string RequestId,
    bool Ok,
    string PayloadJson,
    string? ErrorCode);

public sealed record NodeBindRequest(string RequestedCwd);

public sealed record NodeFileReadRequest(
    ExecutionBinding Binding,
    string Path,
    int MaxChars);

public sealed record NodeFileWriteRequest(
    ExecutionBinding Binding,
    string Path,
    string Content);

public sealed record NodeFileEditRequest(
    ExecutionBinding Binding,
    string Path,
    string OldText,
    string NewText,
    bool ReplaceAll);

public sealed record NodeCommandDispatch(
    string DispatchId,
    ExecutionBinding Binding,
    string Command,
    string? WorkDir,
    TimeSpan Timeout,
    string? EphemeralApiBearerToken,
    bool Background = false)
{
    public override string ToString() => "NodeCommandDispatch";
}

public sealed record NodeWriteStdinRequest(
    ExecutionBinding Binding,
    string ProcessHandleId,
    string? StdinText,
    bool CloseStdin,
    int WaitMs);

public sealed record NodeTerminateProcessRequest(
    ExecutionBinding Binding,
    string ProcessHandleId);

public sealed record NodeDiscoverRequest(
    ExecutionBinding Binding,
    string[] AllowlistedRoots);

public sealed record NodeListDirectoriesRequest(string? RequestedPath);

public sealed record NodeBoolResult(bool Ok);

public sealed record NodeProcessExited(
    string DispatchId,
    string? ProcessHandleId,
    int? ExitCode);

public sealed record NodeKillCommand(string ReasonCode);
