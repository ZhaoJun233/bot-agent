using BotAgent.Adapters.Panel;
using BotAgent.Adapters.Panel.Zba;
using BotAgent.Adapters.Persistence;
using BotAgent.Domain.Management;
using BotAgent.Services;

namespace BotAgent.Host;

internal static partial class CompositionRoot
{
    internal sealed class BusinessStartupCleanupException(Exception startupFailure, Exception cleanupFailure)
        : AggregateException("business_startup_cleanup_incomplete", startupFailure, cleanupFailure);

    internal sealed class ControlGraph : IAsyncDisposable
    {
        internal readonly Assembly Assembly;
        internal readonly IManagedAuthorization ManagedAuthorization;
        internal int BusinessBuildStarted;
        private int _disposed;

        internal ControlGraph(Assembly assembly, IManagedAuthorization authorization)
        {
            Assembly = assembly;
            ManagedAuthorization = authorization;
            assembly.PluginRuntime.RuntimeAdoptionEnabled = false;
            Plane = new(assembly.Configuration, assembly.Authorization, authorization, assembly.PluginRuntime.Market,
                () => BotAgent.Adapters.Time.Clock.Now, BotConfig.HadStoredSettingsAtLoad);
            assembly.ControlPlane = Plane;
            Server = new(assembly.Settings.HealthPort, Plane.Endpoint);
        }

        internal ZbaControlPlane Plane { get; }
        internal ControlPlaneHttpServer Server { get; }

        internal void CompleteStartup(AppGraph? business)
        {
            if (business is not null)
            {
                if (business.Zba is null) throw new InvalidOperationException("business_zba_missing");
                Server.AttachBusiness(business.Web);
                if (business.LiveStreamHub is not null && business.SessionRepository is not null)
                {
                    Server.AttachAgentStream(new(Plane.Endpoint, ManagedAuthorization, business.LiveStreamHub, business.SessionRepository));
                }
                Assembly.PluginRuntime.RuntimeAdoptionEnabled = true;
            }
            Plane.Backend.CompleteStartup(business?.Zba?.Backend);
        }

        internal void DetachBusiness()
        {
            Assembly.PluginRuntime.RuntimeAdoptionEnabled = false;
            Server.DetachBusiness();
            Plane.Backend.DetachBusiness();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            DetachBusiness();
            await Server.StopAsync().ConfigureAwait(false);
            await Assembly.PluginRuntime.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal static ControlGraph BuildControl(AppSettings settings, IManagedAuthorization authorization)
    {
        InitializeAssemblyPrerequisites(settings);
        var assembly = new Assembly(settings);
        AssembleControlCore(assembly);
        return new(assembly, authorization);
    }

    internal static async Task<AppGraph> BuildBusinessAsync(ControlGraph control)
    {
        if (Interlocked.Exchange(ref control.BusinessBuildStarted, 1) != 0)
            throw new InvalidOperationException("business_build_requires_restart");
        var assembly = control.Assembly;
        try
        {
            AssembleBusinessCore(assembly);
            AssembleChannels(assembly);
            AssembleModel(assembly);
            AssembleStores(assembly);
            AssembleTools(assembly);
            AssembleReply(assembly);
            AssembleSurface(assembly, control.ManagedAuthorization);
            return assembly.Complete() with { OwnsPluginRuntime = false };
        }
        catch (Exception constructionFailure)
        {
            try { await DisposeIncompleteBusinessAsync(assembly).ConfigureAwait(false); }
            catch (Exception cleanupFailure) { throw new BusinessStartupCleanupException(constructionFailure, cleanupFailure); }
            throw;
        }
    }

    private static Task DisposeIncompleteBusinessAsync(Assembly a)
        => HostedShutdownCoordinator.StopAllAsync(BuildIncompleteShutdownComponents(a), "business_cleanup_incomplete");

    private static IEnumerable<BotAgent.Domain.Ports.IHostedComponent> BuildIncompleteShutdownComponents(Assembly a)
    {
        if (a.Web is not null)
            yield return DelegateHostedComponent.Async("web-surface", BotAgent.Domain.Ports.HostedShutdownOrder.WebSurface, ct => a.Web.StopAsync(ct));
        if (a.Management is not null)
        {
            yield return DelegateHostedComponent.Async("management-stop", BotAgent.Domain.Ports.HostedShutdownOrder.InboundIngress, _ => a.Management.StopAsync());
            yield return new DelegateHostedComponent("management-dispose", BotAgent.Domain.Ports.HostedShutdownOrder.InboundIngress, _ => a.Management.DisposeAsync());
        }
        if (a.Background is not null)
            yield return DelegateHostedComponent.Async("background-evaluator", BotAgent.Domain.Ports.HostedShutdownOrder.BackgroundWorkers, _ => a.Background.StopAsync());
        if (a.ScheduledJobs is not null)
            yield return new DelegateHostedComponent("scheduled-jobs", BotAgent.Domain.Ports.HostedShutdownOrder.BackgroundWorkers, _ => a.ScheduledJobs.DisposeAsync());
        if (a.ExecutionNodeHub is not null)
            yield return new DelegateHostedComponent("execution-node-hub", BotAgent.Domain.Ports.HostedShutdownOrder.BackgroundWorkers, _ => a.ExecutionNodeHub.DisposeAsync());
        if (a.Zba is not null)
            yield return new DelegateHostedComponent("zba-runtime", BotAgent.Domain.Ports.HostedShutdownOrder.BackgroundWorkers, _ => a.Zba.DisposeAsync());
        if (a.TaskRuntime is not null)
            yield return new DelegateHostedComponent("agent-task-runtime", BotAgent.Domain.Ports.HostedShutdownOrder.BackgroundWorkers, _ => a.TaskRuntime.DisposeAsync());
        if (a.HealthReports is not null)
            yield return DelegateHostedComponent.Sync("health-reports", BotAgent.Domain.Ports.HostedShutdownOrder.BackgroundWorkers, () => a.HealthReports.Dispose());
        if (a.Backups is not null)
            yield return DelegateHostedComponent.Sync("database-backups", BotAgent.Domain.Ports.HostedShutdownOrder.BackgroundWorkers, () => a.Backups.Dispose());
        if (a.Agent is not null)
            yield return DelegateHostedComponent.Sync("bot-agent-host", BotAgent.Domain.Ports.HostedShutdownOrder.AgentAndPlugins, () => a.Agent.Dispose());
        if (a.Source is IDisposable disposableSource)
            yield return DelegateHostedComponent.Sync("platform-source", BotAgent.Domain.Ports.HostedShutdownOrder.AgentAndPlugins, () => disposableSource.Dispose());
        if (a.Mcp?.Runtime is { } mcp)
            yield return new DelegateHostedComponent("mcp-runtime", BotAgent.Domain.Ports.HostedShutdownOrder.AgentAndPlugins, _ => mcp.DisposeAsync());
        for (var i = 0; i < a.OwnedTransports.Count; i++)
        {
            var transport = a.OwnedTransports[i];
            yield return DelegateHostedComponent.Sync($"owned-transport-{i}", BotAgent.Domain.Ports.HostedShutdownOrder.AgentAndPlugins, () => transport.Dispose());
        }
        if (a.Registry is not null)
            yield return DelegateHostedComponent.Async("conversation-registry-flush", BotAgent.Domain.Ports.HostedShutdownOrder.PersistenceFlush, ct => a.Registry.FlushAsync(ct));
        if (a.Traces is not null)
            yield return DelegateHostedComponent.Async("turn-trace-flush", BotAgent.Domain.Ports.HostedShutdownOrder.PersistenceFlush, ct => a.Traces.FlushAsync(ct));
    }
}
