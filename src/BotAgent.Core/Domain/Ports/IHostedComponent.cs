namespace BotAgent.Domain.Ports;

/// <summary>宿主逆序停机的六个拓扑阶段优先级（数值越小越先停机）。</summary>
public static class HostedShutdownOrder
{
    public const int WebSurface = 100;
    public const int InboundIngress = 200;
    public const int BackgroundWorkers = 300;
    public const int AgentAndPlugins = 400;
    public const int PersistenceFlush = 500;
    public const int DatabaseShutdown = 600;
}

/// <summary>
/// 宿主生命周期组件契约：按 <see cref="ShutdownOrder"/> 升序（装配拓扑的严格逆序）执行停机排空。
/// </summary>
public interface IHostedComponent
{
    /// <summary>组件可读标识（仅用于停机诊断，不含敏感正文）。</summary>
    string Name { get; }

    /// <summary>停机阶段优先级，参考 <see cref="HostedShutdownOrder"/>。</summary>
    int ShutdownOrder { get; }

    /// <summary>执行优雅停机或排空；单个组件失败由协调器隔离并聚合上报。</summary>
    ValueTask StopAsync(CancellationToken ct = default);
}
