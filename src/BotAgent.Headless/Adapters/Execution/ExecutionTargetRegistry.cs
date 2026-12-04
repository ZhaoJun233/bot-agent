using BotAgent.Domain.Ports;
using BotAgent.Services.Agent;

namespace BotAgent.Headless.Adapters.Execution;

/// <summary>Registry of active execution targets for Phase B local container and Phase E remote extension seams.</summary>
public sealed class ExecutionTargetRegistry : IExecutionTargetRegistry
{
    private readonly Dictionary<string, IExecutionTarget> _targets = new(StringComparer.Ordinal);
    private readonly List<ExecutionTargetDescriptor> _descriptors = new();

    public void Register(IExecutionTarget target, string kind, string displayName)
    {
        ArgumentNullException.ThrowIfNull(target);
        _targets[target.TargetId] = target;
        _descriptors.RemoveAll(d => string.Equals(d.TargetId, target.TargetId, StringComparison.Ordinal));
        _descriptors.Add(new ExecutionTargetDescriptor(
            target.TargetId,
            kind,
            displayName,
            target.Capabilities.SupportsAsyncProcess,
            target.Capabilities.SupportsEditFile));
    }

    public bool TryGet(string targetId, out IExecutionTarget? target)
        => _targets.TryGetValue(targetId ?? string.Empty, out target);

    public IReadOnlyList<ExecutionTargetDescriptor> ListDescriptors()
        => _descriptors.ToArray();
}
