using BotAgent.Domain.Ports;

namespace BotAgent.Host;

internal sealed class DelegateHostedComponent(
    string name,
    int shutdownOrder,
    Func<CancellationToken, ValueTask> stop) : IHostedComponent
{
    public string Name { get; } = name;

    public int ShutdownOrder { get; } = shutdownOrder;

    public ValueTask StopAsync(CancellationToken ct = default) => stop(ct);

    public static DelegateHostedComponent Sync(string name, int shutdownOrder, Action stop)
        => new(name, shutdownOrder, _ =>
        {
            stop();
            return ValueTask.CompletedTask;
        });

    public static DelegateHostedComponent Async(string name, int shutdownOrder, Func<CancellationToken, Task> stop)
        => new(name, shutdownOrder, ct => new ValueTask(stop(ct)));
}

/// <summary>按 <see cref="IHostedComponent.ShutdownOrder"/> 稳定升序执行逆序停机，隔离单组件异常并统一聚合。</summary>
internal static class HostedShutdownCoordinator
{
    public static async Task StopAllAsync(
        IEnumerable<IHostedComponent> components,
        string aggregateErrorCode,
        CancellationToken ct = default)
    {
        var ordered = components
            .Select((component, index) => (component, index))
            .OrderBy(item => item.component.ShutdownOrder)
            .ThenBy(item => item.index)
            .Select(item => item.component)
            .ToArray();

        var failures = new List<Exception>();
        for (var i = 0; i < ordered.Length; i++)
        {
            try
            {
                await ordered[i].StopAsync(ct).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }
        }

        if (failures.Count > 0)
        {
            throw new AggregateException(aggregateErrorCode, failures);
        }
    }
}
