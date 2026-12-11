using System.Text.Json.Serialization;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;
using BotAgent.ExecutionNode.Protocol;

namespace BotAgent.Headless.Adapters.Execution;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(NodeHello))]
[JsonSerializable(typeof(NodeEnvelope))]
[JsonSerializable(typeof(NodeAuthHello))]
[JsonSerializable(typeof(NodeAuthAck))]
[JsonSerializable(typeof(NodeRpcRequest))]
[JsonSerializable(typeof(NodeRpcResponse))]
[JsonSerializable(typeof(NodeBindRequest))]
[JsonSerializable(typeof(NodeFileReadRequest))]
[JsonSerializable(typeof(NodeFileWriteRequest))]
[JsonSerializable(typeof(NodeFileEditRequest))]
[JsonSerializable(typeof(NodeCommandDispatch))]
[JsonSerializable(typeof(NodeWriteStdinRequest))]
[JsonSerializable(typeof(NodeTerminateProcessRequest))]
[JsonSerializable(typeof(NodeDiscoverRequest))]
[JsonSerializable(typeof(NodeListDirectoriesRequest))]
[JsonSerializable(typeof(TargetDirectoryEntry))]
[JsonSerializable(typeof(TargetDirectoryListResult))]
[JsonSerializable(typeof(NodeBoolResult))]
[JsonSerializable(typeof(NodeProcessExited))]
[JsonSerializable(typeof(NodeKillCommand))]
[JsonSerializable(typeof(ExecutionBinding))]
[JsonSerializable(typeof(TargetFileReadResult))]
[JsonSerializable(typeof(TargetFileWriteResult))]
[JsonSerializable(typeof(TargetProcessStartResult))]
[JsonSerializable(typeof(TargetProcessIoResult))]
[JsonSerializable(typeof(WorkspaceDiscoveryResult))]
[JsonSerializable(typeof(SkillMetadata))]
internal sealed partial class ExecutionNodeJsonContext : JsonSerializerContext
{
}
