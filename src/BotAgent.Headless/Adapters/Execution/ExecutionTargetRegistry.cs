using BotAgent.Domain.Ports;
using BotAgent.Services.Agent;

namespace BotAgent.Headless.Adapters.Execution;

/// <summary>Thread-safe registry of active execution targets for local container and Phase E remote nodes.</summary>
public sealed class ExecutionTargetRegistry : IExecutionTargetRegistry
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, IExecutionTarget> _targets = new(StringComparer.Ordinal);
    private readonly List<ExecutionTargetDescriptor> _descriptors = new();

    public void Register(IExecutionTarget target, string kind, string displayName)
    {
        ArgumentNullException.ThrowIfNull(target);
        lock (_gate)
        {
            _targets[target.TargetId] = target;
            _descriptors.RemoveAll(d => string.Equals(d.TargetId, target.TargetId, StringComparison.Ordinal));
            _descriptors.Add(new ExecutionTargetDescriptor(
                target.TargetId,
                kind,
                displayName,
                target.Capabilities.SupportsAsyncProcess,
                target.Capabilities.SupportsEditFile));
        }
    }

    public bool Unregister(string targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId)
            || string.Equals(targetId, "local.container", StringComparison.Ordinal))
        {
            return false;
        }

        lock (_gate)
        {
            var removed = _targets.Remove(targetId);
            _descriptors.RemoveAll(d => string.Equals(d.TargetId, targetId, StringComparison.Ordinal));
            return removed;
        }
    }

    public bool TryGet(string targetId, out IExecutionTarget? target)
    {
        lock (_gate)
        {
            return _targets.TryGetValue(targetId ?? string.Empty, out target);
        }
    }

    public IReadOnlyList<ExecutionTargetDescriptor> ListDescriptors()
    {
        lock (_gate)
        {
            return _descriptors.ToArray();
        }
    }
}
