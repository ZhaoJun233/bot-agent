extern alias StorageModule;

using BotAgent.Domain.Configuration;
using System.Collections.Immutable;
using StorageSecrets = StorageModule::BotAgent.Adapters.Persistence.SecretsStore;
using ConfigurationModule = StorageModule::BotAgent.Storage;
using ConfigurationBridge = StorageModule::BotAgent.Storage.ConfigurationStorageBridge;
using BotAgent.Adapters.Persistence;
using BotAgent.Adapters.Panel;
using BotAgent.Adapters.Panel.Zba;
using BotAgent.Adapters.Model;
using BotAgent.Adapters.Platforms;
using BotAgent.Adapters.Platforms.Feishu;
using BotAgent.Domain.Qq;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Model;
using BotAgent.Services.Platforms;
using BotAgent.Services.Resilience;
using BotAgent.Services;
using BotAgent.Services.Agent;
using BotAgent.Services.NapCat;
using BotAgent.Services.Official;
using BotAgent.Services.OneBot;
using BotAgent.Services.Ops;
using BotAgent.Services.Qq;
using BotAgent.Services.Stickers;
using BotAgent.Services.Voice;
using BotAgent.Services.Links;
using BotAgent.Services.Local;
using BotAgent.Services.Music;
using BotAgent.Services.Net;
using BotAgent.Services.Reply;
using BotAgent.Services.Conversations;
using BotAgent.Services.Poke;
using BotAgent.Services.Permissions;
using BotAgent.Services.Participation;
using BotAgent.Services.Panel;
using BotAgent.Services.Settings;
using BotAgent.Services.Plugins;
using BotAgent.Services.Evaluation;
using BotAgent.Services.Mcp;
using BotAgent.Services.Tools;
namespace BotAgent.Host;

internal static partial class CompositionRoot
{    /// <summary>
    /// ⑤ 装配阶段五：插件门禁、agent 命令与后台评估队列（#110 第 2 步拆出）。
    ///
    /// 顺序是硬的：插件门禁先于 agent 命令与回复链（显式 QQ 动作要吃掉同一份门禁），
    /// agent 命令先于回复链，后台评估队列先于面板（面板的"评估"页要读它的水位）。
    /// </summary>
    private static void AssembleTools(Assembly a)
    {
        // Wave3：插件注册与能力门禁先于 agent 命令与回复链建立；显式 QQ 动作也要吃同一份门禁。
        a.Plugins = a.PluginRuntime.Registry;
        a.PluginRuntime.Packages.OnPluginToolsChanged = ct => a.Mcp.UseCase.RefreshAsync(ct);
        a.PluginGate = new PluginGate(a.Plugins);
        a.Poke.PluginEnabled = () => a.PluginGate.Allows(PluginGate.PokeCapability);
        a.Stickers.PluginEnabled = () => a.PluginGate.Allows(PluginGate.StickersCapability);

        var allowPrivateDocs = EnvironmentAliases.Get("BOTAGENT_ALLOW_PRIVATE_IMAGE_HOSTS", "QQCHAT_ALLOW_PRIVATE_IMAGE_HOSTS") == "1";
        var docHttp = new HttpFetcher(
            TimeSpan.FromSeconds(30),
            msg => FileLog.Write("Net", msg),
            "documents",
            allowAutoRedirect: false,
            rejectPrivateDestinations: !allowPrivateDocs);
        a.OwnedTransports.Add(docHttp);
        a.DocumentPorts = new Services.Documents.DocumentHostPortsAdapter(
            docHttp,
            () => allowPrivateDocs,
            () => a.PluginRuntime.TryReadEffectiveValues("preset.feature.documents"),
            msg => FileLog.Write("Documents", msg),
            a.Plugins);
        a.PluginServices.RegisterForPlugin<Services.Documents.IDocumentHostPorts>("preset.feature.documents", a.DocumentPorts);
        a.PluginServices.RegisterForPlugin<Services.Digest.IDigestHostPorts>(
            "preset.feature.digest",
            new Services.Digest.DigestHostPortsAdapter(
                a.Registry,
                a.Brain,
                () => a.Box.Current,
                () => a.PluginRuntime.TryReadEffectiveValues("preset.feature.digest")));

        a.IdentityLinkStore = new StorageModule::BotAgent.Storage.IdentityLinkStore();
        a.IdentityLinks = new BotAgent.Engine.Identity.IdentityLinkService(
            a.IdentityLinkStore,
            () => BotAgent.Adapters.Time.Clock.UtcNow,
            raw => AgentMask.Shorten(raw));

        var knowledgeStore = new StorageModule::BotAgent.Storage.KnowledgeStore();
        a.KnowledgePorts = new Services.Knowledge.KnowledgeHostPortsAdapter(
            knowledgeStore,
            () => a.PluginRuntime.TryReadEffectiveValues("preset.feature.knowledge"),
            msg => FileLog.Write("Knowledge", msg),
            a.DocumentPorts,
            a.Plugins,
            a.UnifiedMemory,
            a.Box,
            a.PlatformPolicies,
            a.IdentityLinks);
        a.OwnedTransports.Add(a.KnowledgePorts);
        a.PluginServices.RegisterForPlugin<Services.Knowledge.IKnowledgeHostPorts>("preset.feature.knowledge", a.KnowledgePorts);
        a.KnowledgeCommands = new Services.Knowledge.KnowledgeCommandService(
            a.Source, a.Box, a.PlatformPolicies, a.Plugins, a.PluginGate, a.KnowledgePorts, a.Registry, a.AccessRoles);

        a.WorkspaceStore = new StorageModule::BotAgent.Storage.WorkspaceConversationStore();
        a.ScheduledJobStore = new StorageModule::BotAgent.Storage.ScheduledJobStore();
        a.SchedulerPorts = new Services.Scheduler.SchedulerHostPortsAdapter(
            a.ScheduledJobStore,
            () => a.PluginRuntime.TryReadEffectiveValues("preset.feature.scheduler"),
            () => BotAgent.Adapters.Time.Clock.UtcNow,
            () => a.ScheduledJobs?.NotifyScheduleChanged());
        a.PluginServices.RegisterForPlugin<Services.Scheduler.ISchedulerHostPorts>("preset.feature.scheduler", a.SchedulerPorts);
        a.SchedulerCommands = new Services.Scheduler.SchedulerCommandService(
            a.Source, a.Box, a.PlatformPolicies, a.Plugins, a.PluginGate, a.Registry, a.AccessRoles);

        a.PersonalTodoStore = new StorageModule::BotAgent.Storage.PersonalTodoStore();
        a.TodoPorts = new Services.Todo.PersonalTodoHostPortsAdapter(
            a.PersonalTodoStore,
            a.ScheduledJobStore,
            a.IdentityLinks,
            () => BotAgent.Adapters.Time.Clock.UtcNow,
            () => a.ScheduledJobs?.NotifyScheduleChanged(),
            a.Box,
            a.PluginGate,
            () => a.PluginRuntime.TryReadEffectiveValues("preset.feature.personal-todo"),
            (ownerScope, item, maxPerOwner) => a.PersonalTodoStore.SaveItem(ownerScope, item, maxPerOwner));
        a.PluginServices.RegisterForPlugin<Services.Todo.IPersonalTodoHostPorts>("preset.feature.personal-todo", a.TodoPorts);
        a.TodoCommands = new Services.Todo.PersonalTodoCommandService(
            a.Source, a.Box, a.PlatformPolicies, a.Plugins, a.PluginGate, a.TodoPorts, a.Registry);
        a.IdentityCommands = new Services.Identity.IdentityCommandService(
            a.Source, a.Box, a.IdentityLinks, a.Registry, a.AccessRoles);

        var episodeRepo = new EpisodeStore();
        var jargonRepo = new JargonStore();
        var jargonService = new Services.Jargon.JargonService(jargonRepo, a.Box);
        a.CommunityMemory = new Services.Memory.ScopedCommunityMemoryService(
            a.Box, a.PlatformPolicies, episodeRepo, jargonRepo, jargonService, a.UnifiedMemory, a.Ui.EmitLog);
        a.OwnedTransports.Add(a.CommunityMemory);
        a.ProfileProvenance = new Services.Profiles.AttestedProfileProvenanceRegistry(
            () => AppDatabase.GetMeta(Services.Profiles.AttestedProfileProvenanceRegistry.MetaKey),
            val => AppDatabase.SetMeta(Services.Profiles.AttestedProfileProvenanceRegistry.MetaKey, val));
        var localTarget = AssembleExecutionAndSessionKernel(a);
        a.Sessions = new AgentSessionStore(Path.Combine(AppPaths.DataDir, "agent-sessions.json"), msg => FileLog.Write("Agent", msg));
        var serverAgentHttp = new HttpFetcher(
            TimeSpan.FromSeconds(60),
            msg => FileLog.Write("Net", msg),
            "server-agent",
            allowAutoRedirect: false,
            rejectPrivateDestinations: true);
        a.OwnedTransports.Add(serverAgentHttp);
        a.ServerAgent = new ServerAgentRunner(a.Box, a.Brain,
            serverAgentHttp,
            msg => FileLog.Write("ServerAgent", msg), a.Mcp.UseCase,
            (sourceKey, toolId, args, token) => ExecuteSameScopeReadPluginToolAsync(a, sourceKey, toolId, args, token),
            sourceKey => ListSameScopeReadPluginTools(a, sourceKey),
            executionTarget: localTarget);
        a.AgentCmds = new AgentCommandService(a.Box, a.Source, a.Brain, a.Registry, a.Ui, a.Sessions, a.ServerAgent,
            new AgentImageStore(),
            new AgentHooks(
                Log: a.Ui.EmitLog,
                SelfId: () => a.Identity.SelfId,
                IsOfficialUserAllowed: a.Whitelist.IsOfficialPrivateExplicit,
                SendPlainAsync: a.Plain.SendPlainAsync),
             actionGateway: a.PlatformRegistry.GetCapability<IQqActions>(),
             platformPolicies: a.PlatformPolicies,
             pluginAllows: a.PluginGate.Allows, unifiedMemory: a.UnifiedMemory, plugins: a.Plugins);

        var taskLedger = new AgentTaskLedgerStore();
        taskLedger.Prune(0);
        var taskApprovalGate = new BotAgent.Adapters.Agent.TaskApprovalGate(
            () => BotAgent.Adapters.Time.Clock.Now,
            () => a.Box.Current.EnableApprovals,
            () => a.Box.Current,
            () => DockerAvailability.IsAvailable,
            a.AgentCmds.CaptureTaskPythonLeases);
        var taskRuntime = new BotAgent.Engine.Runtime.AgentTaskRuntime(
            new BotAgent.Adapters.Agent.AgentTaskExecutor(a.AgentCmds),
            () => BotAgent.Adapters.Time.Clock.Now,
            log: message => FileLog.Write("TaskRuntime", message),
            ledger: taskLedger,
            bootSeq: taskLedger.BootSeq,
            approvalGate: taskApprovalGate);
        Func<BotAgent.Domain.Agent.AgentTaskRequest, BotAgent.Domain.Agent.AgentTaskRequest> taskPrepare =
            request => taskApprovalGate.PrepareWithPluginTools(
                request,
                a.AgentCmds.GetTaskMcpToolNames(),
                a.AgentCmds.GetSameScopeReadPluginToolIds(request.SourceKey));
        a.TaskRuntime = taskRuntime;
        a.TaskPrepare = taskPrepare;
        a.AgentCmds.BindTaskRuntime(taskRuntime, taskPrepare, a.AccessRoles, () => a.Approvals.Approvers());
        a.Approvals.BindRuntimeTaskApprovals(a.AgentCmds.HasPendingRuntimeApprovalInConversation, a.AgentCmds.TryHandleRuntimeTaskApproval);
        long lastAgentPruneUnix = 0;
        a.Approvals.BindPeriodicSweep(now =>
        {
            taskRuntime.SweepApprovals(now);
            var nowUnix = now.ToUnixTimeSeconds();
            var prev = Volatile.Read(ref lastAgentPruneUnix);
            if (nowUnix - prev >= 21600 && Interlocked.CompareExchange(ref lastAgentPruneUnix, nowUnix, prev) == prev)
            {
                var (deletedAttempts, deletedRollout, workspaceBytes) = a.SessionRepository!.PruneRetention(now);
                if (deletedAttempts > 0 || deletedRollout > 0)
                    FileLog.Write("AgentStorage", $"Q8 留存裁剪：attempts={deletedAttempts}，chat_rollout={deletedRollout}，workspace_bytes={workspaceBytes}");
                if (BotAgent.Domain.Agent.AgentRetentionPolicy.IsWorkspaceSoftLimitExceeded(workspaceBytes))
                    FileLog.Warn("AgentStorage", $"workspace:owner 会话存储已达 {workspaceBytes / (1024 * 1024)} MiB，接近或超过 256 MiB 软上限。");
            }
            if (a.WakeDispatcher is { } wakeDispatcher)
            {
                _ = wakeDispatcher.FlushDueBuffersAsync().AsTask().ContinueWith(
                    t => FileLog.Write("Wake", $"周期唤醒投递巡检异常: {t.Exception?.GetBaseException().GetType().Name}"),
                    TaskContinuationOptions.OnlyOnFaulted);
            }
        });

        a.Background = new BackgroundEvaluatorQueue(new BackgroundEvaluatorOptions
        {
            Capacity = 64,
            MaxConcurrency = 2,
            MaxAttempts = 1,
            PerJobTimeout = TimeSpan.FromSeconds(30),
            DrainTimeout = TimeSpan.FromSeconds(3),
        });

        var delivery = new Services.Scheduler.ScheduledDeliveryAdapter(
            a.Box,
            a.Source,
            a.PlatformPolicies,
            a.Whitelist,
            a.Plugins,
            workspaceStore: a.WorkspaceStore,
            onWorkspaceAppended: _ => a.NotifyWorkspaceAppended?.Invoke(),
            dispatchTask: (scopeKey, prompt, ct) => DispatchScheduledAgentTask(a, scopeKey, prompt, ct),
            utcNow: () => BotAgent.Adapters.Time.Clock.UtcNow,
            log: a.Ui.EmitLog,
            pluginGate: a.PluginGate,
            dispatchSessionExecution: (job, schedUnix, prompt, ct) => DispatchScheduledSessionExecutionAsync(a, job, schedUnix, prompt, ct));
        a.ScheduledJobs = new BotAgent.Engine.Scheduler.ScheduledJobRunner(
            a.ScheduledJobStore,
            delivery,
            () => BotAgent.Adapters.Time.Clock.UtcNow,
            a.Ui.EmitLog,
            isExecutionSessionArchived: sid => a.SessionRepository?.GetSessionInternal(sid) is not { Status: BotAgent.Domain.Agent.AgentSessionStatus.Active });
    }

    private static async Task<BotAgent.Domain.Scheduler.ScheduledDeliveryResult> DispatchScheduledSessionExecutionAsync(
        Assembly a,
        BotAgent.Domain.Scheduler.ScheduledJobRecord job,
        long scheduledUnix,
        string prompt,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!a.Box.Current.EnableAgentBridge)
            return new(false, BotAgent.Domain.Scheduler.ScheduledDeliveryStatus.Skipped, "agent_bridge_disabled");
        if (!a.Box.Current.EnableServerAgent)
            return new(false, BotAgent.Domain.Scheduler.ScheduledDeliveryStatus.Skipped, "server_agent_disabled");
        if (a.SessionRepository is null || a.SessionCoordinator is null || string.IsNullOrWhiteSpace(job.ExecutionSessionId))
            return new(false, BotAgent.Domain.Scheduler.ScheduledDeliveryStatus.Failed, "agent_sessions_unavailable");

        var session = a.SessionRepository.GetSessionInternal(job.ExecutionSessionId.Trim());
        if (session is null)
            return new(false, BotAgent.Domain.Scheduler.ScheduledDeliveryStatus.Failed, "execution_session_not_found");
        if (session.ScopeKind == BotAgent.Domain.Agent.AgentScopeKind.Subagent)
            return new(false, BotAgent.Domain.Scheduler.ScheduledDeliveryStatus.Skipped, "wake_subagent_forbidden");
        if (session.Status != BotAgent.Domain.Agent.AgentSessionStatus.Active)
            return new(false, BotAgent.Domain.Scheduler.ScheduledDeliveryStatus.Skipped, "execution_session_archived");

        var idempKey = $"sched:{job.JobId}:{scheduledUnix}";
        var metadata = System.Text.Json.JsonSerializer.Serialize(new
        {
            jobId = job.JobId,
            originScopeKey = job.EffectiveOriginScopeKey,
            executionSessionId = session.SessionId,
            deliveryTargetKey = job.EffectiveDeliveryTargetKey,
        });
        var contextText = $"[ScheduledTask:{job.JobId} origin={job.EffectiveOriginScopeKey} delivery={job.EffectiveDeliveryTargetKey}] {prompt}";
        await a.SessionCoordinator.InjectContextAsync(session.SessionId, "schedule", contextText, metadata, idempKey, ct).ConfigureAwait(false);

        var access = new BotAgent.Domain.Agent.AgentAccessContext(
            session.ScopeKind,
            session.ScopeKey,
            session.ScopeKind == BotAgent.Domain.Agent.AgentScopeKind.WorkspaceOwner,
            session.SessionId);
        var fresh = a.SessionRepository.GetSessionInternal(session.SessionId);
        if (fresh is { Status: BotAgent.Domain.Agent.AgentSessionStatus.Active, ActiveRunId: null })
        {
            var cont = await a.SessionCoordinator.ContinueAsync(access, session.SessionId, ct).ConfigureAwait(false);
            return cont.Accepted
                ? new(true, BotAgent.Domain.Scheduler.ScheduledDeliveryStatus.Succeeded, $"session_dispatched:{cont.RunId}")
                : new(false, BotAgent.Domain.Scheduler.ScheduledDeliveryStatus.Failed, cont.ReasonCode);
        }
        return new(true, BotAgent.Domain.Scheduler.ScheduledDeliveryStatus.Succeeded, "session_queued");
    }

    private static Task<(bool Delivered, string Code)> DispatchScheduledAgentTask(
        Assembly a,
        string scopeKey,
        string prompt,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!a.Box.Current.EnableAgentBridge)
            return Task.FromResult((false, "agent_bridge_disabled"));
        if (!a.Box.Current.EnableServerAgent)
            return Task.FromResult((false, "server_agent_disabled"));
        IReadOnlyList<string>? narrowedScope = null;
        if (!string.Equals(scopeKey, BotAgent.Domain.Scheduler.SchedulerLimits.WorkspaceOwnerScopeKey, StringComparison.Ordinal))
        {
            var convSettings = ConversationProfileResolver.Resolve(
                a.Box.Current, a.PlatformPolicies.Resolve(ResolveSourcePlatformContext(a.Box.Current, scopeKey)), scopeKey);
            if (convSettings.EffectiveToolTier == BotAgent.Domain.Configuration.ConversationToolTier.ChatOnly)
                return Task.FromResult((false, "conversation_profile_denied"));
            if (convSettings.EffectiveToolTier == BotAgent.Domain.Configuration.ConversationToolTier.ReadOnlyTools)
                narrowedScope = a.AgentCmds.BuildGeneralAssistantToolScope(scopeKey);
        }
        var session = a.Sessions.FindCurrent(scopeKey, "server") ?? a.Sessions.EnsureCurrent(scopeKey, "server");
        var req = new BotAgent.Domain.Agent.AgentTaskRequest
        {
            Id = $"st-{BotAgent.Adapters.Time.Clock.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid().ToString("N")[..8]}",
            SourceKey = scopeKey,
            SessionId = session.Id,
            Prompt = prompt,
            Target = "server",
            Timeout = TimeSpan.FromSeconds(120),
            ToolScope = narrowedScope,
            CaptureResult = string.Equals(scopeKey, BotAgent.Domain.Scheduler.SchedulerLimits.WorkspaceOwnerScopeKey, StringComparison.Ordinal)
        };
        var prepared = a.TaskPrepare is not null ? a.TaskPrepare(req) : req;
        var submitted = a.TaskRuntime?.Submit(prepared);
        if (submitted is null || !submitted.Accepted || submitted.Task is null)
            return Task.FromResult((false, submitted?.Rejection.ToString()?.ToLowerInvariant() ?? "task_runtime_unavailable"));
        var code = submitted.Task.State == BotAgent.Domain.Agent.AgentTaskState.WaitingApproval
            ? $"task_waiting_approval:{submitted.Task.Id}"
            : $"task_dispatched:{submitted.Task.Id}";
        return Task.FromResult((true, code));
    }

    private static async Task<BotAgent.Domain.Tools.ToolOutcome?> ExecuteSameScopeReadPluginToolAsync(
        Assembly a,
        string sourceKey,
        string toolId,
        System.Text.Json.Nodes.JsonObject args,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sourceKey) || string.IsNullOrWhiteSpace(toolId)
            || !a.Box.Current.AiModeEnabled
            || BotAgent.Domain.Memory.MemoryTaintPolicy.ClassifyTool(toolId, readOnly: true)
                != BotAgent.Domain.Memory.ToolEgressClass.SameScopeRead)
            return null;
        if (!a.PluginGate.AllowsTool(toolId)) return null;
        var catalog = a.Plugins.GetToolCatalog();
        var binding = catalog.FindBinding(toolId);
        if (binding is null
            || binding.Definition.Spec.Origin != BotAgent.Domain.Tools.ToolOrigin.Plugin
            || !binding.Definition.Spec.ReadOnly
            || !binding.IsReady)
            return null;

        var isWorkspace = string.Equals(sourceKey, BotAgent.Domain.Scheduler.SchedulerLimits.WorkspaceOwnerScopeKey, StringComparison.Ordinal);
        if (!isWorkspace)
        {
            var effective = ConversationProfileResolver.Resolve(
                a.Box.Current, a.PlatformPolicies.Resolve(ResolveSourcePlatformContext(a.Box.Current, sourceKey)), sourceKey);
            if (!effective.AllowsReadOnlyTools) return null;

            var featureKey = binding.Definition.Spec.FeatureKey;
            if (featureKey == BotAgent.Domain.Tools.ToolFeature.PersonalTodo && IsGroupSourceKey(sourceKey))
                return null;
            if (!string.IsNullOrWhiteSpace(featureKey) && !effective.FeatureEnabled(featureKey))
                return null;
        }

        if (BotAgent.Services.Memory.MemoryUseScope.HasMemory)
        {
            try
            {
                return await BotAgent.Services.Memory.MemoryUseScope
                    .Use(() => binding.ExecuteAsync(sourceKey, new(toolId, args), ct))
                    .ConfigureAwait(false);
            }
            catch (BotAgent.Services.Memory.MemoryUseInvalidatedException)
            {
                return null;
            }
        }
        return await binding.ExecuteAsync(sourceKey, new(toolId, args), ct).ConfigureAwait(false);
    }

    private static IReadOnlyList<string> ListSameScopeReadPluginTools(Assembly a, string sourceKey)
    {
        if (string.IsNullOrWhiteSpace(sourceKey) || !a.Box.Current.AiModeEnabled) return Array.Empty<string>();
        var isWorkspace = string.Equals(sourceKey, BotAgent.Domain.Scheduler.SchedulerLimits.WorkspaceOwnerScopeKey, StringComparison.Ordinal);
        EffectiveConversationSettings? effective = null;
        if (!isWorkspace)
        {
            effective = ConversationProfileResolver.Resolve(
                a.Box.Current, a.PlatformPolicies.Resolve(ResolveSourcePlatformContext(a.Box.Current, sourceKey)), sourceKey);
            if (!effective.AllowsReadOnlyTools) return Array.Empty<string>();
        }
        var isGroup = !isWorkspace && IsGroupSourceKey(sourceKey);

        var catalog = a.Plugins.GetToolCatalog();
        var items = new List<string>();
        foreach (var spec in catalog.Specs)
        {
            if (spec.Origin != BotAgent.Domain.Tools.ToolOrigin.Plugin || !spec.ReadOnly) continue;
            if (spec.FeatureKey == BotAgent.Domain.Tools.ToolFeature.PersonalTodo && isGroup) continue;
            if (BotAgent.Domain.Memory.MemoryTaintPolicy.ClassifyTool(spec.Id, readOnly: true)
                != BotAgent.Domain.Memory.ToolEgressClass.SameScopeRead) continue;
            if (!a.PluginGate.AllowsTool(spec.Id)) continue;
            if (catalog.FindBinding(spec.Id) is not { IsReady: true }) continue;
            if (effective is not null && !string.IsNullOrWhiteSpace(spec.FeatureKey) && !effective.FeatureEnabled(spec.FeatureKey)) continue;
            items.Add(string.IsNullOrWhiteSpace(spec.Parameters)
                ? $"{spec.Id}({spec.Summary})"
                : $"{spec.Id}({spec.Summary}；参数：{spec.Parameters})");
        }
        return items;
    }

    private static bool IsGroupSourceKey(string sourceKey)
    {
        if (BotAgent.Domain.Messaging.ConversationIdCodec.TryParse(sourceKey, out var conv))
            return conv.Kind == BotAgent.Domain.Conversation.ConversationKind.GroupChat;
        return sourceKey.StartsWith("group:", StringComparison.OrdinalIgnoreCase)
            || sourceKey.Contains(":group:", StringComparison.OrdinalIgnoreCase);
    }

    private static PlatformContext ResolveSourcePlatformContext(AppSettings settings, string sourceKey)
    {
        if (PlatformSourceExecution.Current is { IsCurrent: true } current)
            return current.Context;
        if (BotAgent.Domain.Messaging.ConversationIdCodec.TryParse(sourceKey, out var parsedConv))
            return new PlatformContext(parsedConv.PlatformId, parsedConv.AccountScope,
                ResolveDeclaredInstanceId(settings, parsedConv.PlatformId, parsedConv.AccountScope));
        var ch = Channels.ChannelOf(sourceKey);
        var pid = PlatformId.Normalize(ch);
        var scope = pid == PlatformId.Feishu ? AccountScope.Default : AccountScope.Legacy;
        return new PlatformContext(pid, scope, ResolveDeclaredInstanceId(settings, pid, scope));
    }

    private static string ResolveDeclaredInstanceId(AppSettings settings, string platformId, string accountScope)
    {
        var declared = settings.DeclaredPlatformDrivers;
        if (declared.IsDefaultOrEmpty) return string.Empty;
        DriverKey? match = null;
        var count = 0;
        var norm = PlatformId.Normalize(platformId);
        foreach (var d in declared)
        {
            if (string.Equals(PlatformId.Normalize(d.PlatformId), norm, StringComparison.OrdinalIgnoreCase)
                && string.Equals(d.AccountScope, accountScope, StringComparison.OrdinalIgnoreCase))
            {
                match = d;
                count++;
            }
        }
        return count == 1 ? (match?.InstanceId ?? string.Empty) : string.Empty;
    }

    private static BotAgent.Headless.Adapters.Execution.LocalContainerExecutionTarget AssembleExecutionAndSessionKernel(Assembly a)
    {
        var legacySessionsPath = Path.Combine(AppPaths.DataDir, "agent-sessions.json");
        StorageModule::BotAgent.Adapters.Persistence.LegacyAgentSessionImporter.ImportIfNeeded(
            legacySessionsPath, msg => FileLog.Write("Agent", msg));
        var sessionRepo = new StorageModule::BotAgent.Adapters.Persistence.AgentSessionRepository();
        var subagentRepo = new StorageModule::BotAgent.Adapters.Persistence.AgentSubagentStore();
        var suspensionRepo = new StorageModule::BotAgent.Adapters.Persistence.AgentToolSuspensionStore();
        var envSnapshotRepo = new StorageModule::BotAgent.Adapters.Persistence.AgentEnvSnapshotStore();
        var skillDiscovery = new BotAgent.Headless.Adapters.Execution.SkillDiscoveryAdapter(() =>
            a.Plugins.GetContributions<ISkillProviderContribution>()
                .SelectMany(c => c.GetDeclaredSkills())
                .ToArray());
        var localTarget = new BotAgent.Headless.Adapters.Execution.LocalContainerExecutionTarget(
            () => string.IsNullOrWhiteSpace(a.Box.Current.AgentServerWorkDir) ? "/data" : a.Box.Current.AgentServerWorkDir.Trim(),
            discovery: skillDiscovery);
        a.OwnedTransports.Add(localTarget);
        a.ExecutionTarget = localTarget;
        var targetRegistry = new BotAgent.Headless.Adapters.Execution.ExecutionTargetRegistry();
        targetRegistry.Register(localTarget, "local.container", "Local Container");
        a.ExecutionTargets = targetRegistry;
        var handleAffinity = new BotAgent.Engine.Agent.ProcessHandleAffinityMap();
        a.ProcessHandleAffinity = handleAffinity;
        a.ExecutionNodeHub = BuildExecutionNodeHubIfEnabled(a, targetRegistry, handleAffinity);
        var envBuilder = new BotAgent.Engine.Agent.EnvironmentSnapshotBuilder(
            envSnapshotRepo,
            sessionRepo,
            () => BotAgent.Adapters.Time.Clock.Now,
            () =>
            {
                var wd = a.Box.Current.AgentServerWorkDir;
                return string.IsNullOrWhiteSpace(wd) ? [AppPaths.DataDir] : [wd.Trim(), AppPaths.DataDir];
            });
        var toolApprovals = new BotAgent.Engine.Agent.ToolApprovalCoordinator(
            suspensionRepo,
            sessionRepo,
            a.Approvals.Store,
            () => BotAgent.Adapters.Time.Clock.Now,
            () => a.Approvals.Capabilities.Policy.PolicyVersion,
            () => a.Approvals.Approvers(),
            isLeaseValid: scopeKey =>
            {
                if (!scopeKey.StartsWith("qq", StringComparison.OrdinalIgnoreCase) && !scopeKey.StartsWith("group:", StringComparison.OrdinalIgnoreCase))
                    return true;
                var lease = PlatformSourceExecution.Current;
                return lease is null || lease.IsCurrent;
            },
            onWaiting: s => a.OnToolApprovalWaiting?.Invoke(s));
        a.ToolApprovals = toolApprovals;
        var liveStreamHub = new BotAgent.Engine.Agent.AgentLiveStreamHub();
        a.OwnedTransports.Add(liveStreamHub);
        a.LiveStreamHub = liveStreamHub;
        var execLoop = new BotAgent.Engine.Agent.AgentExecutionLoop(
            sessionRepo, a.AgentModel, targetRegistry, envBuilder, toolApprovals,
            () => BotAgent.Adapters.Time.Clock.Now,
            () => a.Box.Current.EnableApprovals,
            liveStreamHub);
        a.ExecutionLoop = execLoop;
        a.SessionRepository = sessionRepo;
        a.SubagentStore = subagentRepo;
        BotAgent.Engine.Agent.ISubagentOrchestrator? subagentOrch = null;
        BotAgent.Engine.Agent.WakeEventDispatcher? wakeDispatcher = null;
        var dispatcher = new LiveAgentRunDispatcher(a, targetRegistry, handleAffinity, sessionRepo, subagentRepo, () => subagentOrch, execLoop);
        var coordinator = new BotAgent.Engine.Agent.AgentSessionCoordinator(
            sessionRepo, () => BotAgent.Adapters.Time.Clock.Now,
            dispatcher: dispatcher,
            log: msg => FileLog.Write("AgentCoordinator", msg),
            toolApprovals: toolApprovals,
            resumeDispatcher: (sess, resumeRunId, susp, ticket, token) =>
            {
                var tools = ComposeSessionTools(a, sess, targetRegistry, handleAffinity, sessionRepo, subagentRepo, subagentOrch);
                var opts = BuildLoopOptions(a.Box.Current);
                return execLoop.ResumeAfterApprovalAsync(
                    sess, resumeRunId, susp, ticket,
                    SessionSystemPrompt(sess), tools, opts, ct: token);
            },
            onEvent: (evtType, sid, state, reason) => a.OnAgentSessionEvent?.Invoke(evtType, sid, state, reason),
            onRunCompleted: async (sid, rid, ok, susp, err, tok) =>
            {
                if (subagentOrch is not null)
                    await subagentOrch.HandleChildRunOutcomeAsync(sid, rid, ok, susp, err, tok).ConfigureAwait(false);
                if (!susp && wakeDispatcher is not null)
                    await wakeDispatcher.FlushDueBuffersAsync(sid, tok).ConfigureAwait(false);
            },
            liveStream: liveStreamHub);
        subagentOrch = new BotAgent.Engine.Agent.SubagentOrchestrator(
            sessionRepo,
            subagentRepo,
            coordinator,
            () => BotAgent.Adapters.Time.Clock.Now,
            () => ServerToolAccess.Resolve(a.Box.Current, DockerAvailability.IsAvailable).Tools,
            isModelProfileAllowed: profileId => a.ModelRegistry.Captured.Any(
                p => p.IsEnabled && string.Equals(p.Id, profileId, StringComparison.Ordinal)),
            onUpdated: link => a.OnAgentSessionEvent?.Invoke(
                "agent.subagent.updated",
                link.ParentSessionId,
                BotAgent.Domain.Agent.SubagentStateCodec.ToDb(link.State),
                link.ChildSessionId));
        a.SubagentOrchestrator = subagentOrch;
        a.SessionCoordinator = coordinator;
        a.SessionCoordinator.ReconcileOnStartup();
        var wakeStore = new StorageModule::BotAgent.Adapters.Persistence.AgentWakeStore();
        a.WakeStore = wakeStore;
        wakeDispatcher = new BotAgent.Engine.Agent.WakeEventDispatcher(
            wakeStore,
            sessionRepo,
            coordinator,
            () => BotAgent.Adapters.Time.Clock.UtcNow,
            (evtType, sid, state, reason) => a.OnAgentSessionEvent?.Invoke(evtType, sid, state, reason),
            msg => FileLog.Write("Wake", msg));
        a.OwnedTransports.Add(wakeDispatcher);
        a.WakeDispatcher = wakeDispatcher;
        return localTarget;
    }

    private static BotAgent.Headless.Adapters.Execution.ExecutionNodeHub? BuildExecutionNodeHubIfEnabled(
        Assembly a,
        BotAgent.Headless.Adapters.Execution.ExecutionTargetRegistry targetRegistry,
        BotAgent.Engine.Agent.ProcessHandleAffinityMap handleAffinity)
    {
        var rawEnabled = EnvironmentAliases.Get("BOTAGENT_EXECUTION_NODES_ENABLED", "QQCHAT_EXECUTION_NODES_ENABLED")?.Trim();
        var enabled = string.Equals(rawEnabled, "1", StringComparison.Ordinal)
            || string.Equals(rawEnabled, "true", StringComparison.OrdinalIgnoreCase);
        if (!enabled) return null;

        var configuredPin = EnvironmentAliases.Get("BOTAGENT_EXECUTION_NODE_SERVER_PIN", "QQCHAT_EXECUTION_NODE_SERVER_PIN");
        return new BotAgent.Headless.Adapters.Execution.ExecutionNodeHub(
            targetRegistry,
            handleAffinity,
            () => BotAgent.Adapters.Time.Clock.UtcNow,
            isEnabled: true,
            configuredServerPin: configuredPin,
            matchesZbaToken: MatchesZbaTokenFromEnv,
            onEvent: (evtType, nodeId, state, reason) => a.OnAgentSessionEvent?.Invoke(evtType, nodeId, state, reason));
    }

    private static bool MatchesZbaTokenFromEnv(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        var candBytes = System.Text.Encoding.UTF8.GetBytes(candidate.Trim());
        var admin = EnvironmentAliases.Get("BOTAGENT_ZBA_TOKEN", "QQCHAT_ZBA_TOKEN")?.Trim();
        if (!string.IsNullOrEmpty(admin))
        {
            var adminBytes = System.Text.Encoding.UTF8.GetBytes(admin);
            if (candBytes.Length == adminBytes.Length
                && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(candBytes, adminBytes))
                return true;
        }
        var read = EnvironmentAliases.Get("BOTAGENT_ZBA_READ_TOKEN", "QQCHAT_ZBA_READ_TOKEN")?.Trim();
        if (!string.IsNullOrEmpty(read))
        {
            var readBytes = System.Text.Encoding.UTF8.GetBytes(read);
            if (candBytes.Length == readBytes.Length
                && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(candBytes, readBytes))
                return true;
        }
        return false;
    }

    private sealed class LiveAgentRunDispatcher(
        Assembly a,
        IExecutionTargetRegistry targetRegistry,
        BotAgent.Engine.Agent.ProcessHandleAffinityMap handleAffinity,
        BotAgent.Domain.Ports.IAgentSessionRepository sessionRepo,
        BotAgent.Domain.Ports.ISubagentRepository subagentRepo,
        Func<BotAgent.Engine.Agent.ISubagentOrchestrator?> getSubagents,
        BotAgent.Engine.Agent.AgentExecutionLoop execLoop) : BotAgent.Engine.Agent.IAgentRunDispatcher
    {
        public async ValueTask<BotAgent.Engine.Agent.AgentRunResult> DispatchRunAsync(
            BotAgent.Engine.Agent.AgentRunContext context,
            Func<IReadOnlyList<BotAgent.Domain.Agent.AgentInputQueueItem>> drainSteerInputs,
            CancellationToken ct)
        {
            var tools = ComposeSessionTools(a, context.Session, targetRegistry, handleAffinity, sessionRepo, subagentRepo, getSubagents());
            var opts = BuildLoopOptions(a.Box.Current);
            var loopRes = await execLoop.RunTurnAsync(
                context.Session, context.RunId, SessionSystemPrompt(context.Session), tools, opts, drainSteerInputs, ct)
                .ConfigureAwait(false);
            return new BotAgent.Engine.Agent.AgentRunResult(
                loopRes.Ok, loopRes.Cancelled, loopRes.Summary, loopRes.Suspended, loopRes.ErrorCode);
        }
    }

    private static BotAgent.Engine.Agent.AgentLoopOptions BuildLoopOptions(AppSettings settings)
        => new(
            MaxSteps: Math.Clamp(settings.AgentServerMaxSteps, 1, 30),
            MaxTokens: settings.AgentServerMaxTokens,
            ReasoningEffort: settings.AgentReasoningEffort);

    private static string SessionSystemPrompt(BotAgent.Domain.Agent.AgentSessionRecord session) => session.ScopeKind switch
    {
        BotAgent.Domain.Agent.AgentScopeKind.Subagent
            => "你是受控单层异步子代理。仅在授权工具与当前工作区内完成委派任务，禁止嵌套派生或越权访问外部会话。",
        BotAgent.Domain.Agent.AgentScopeKind.WorkspaceOwner
            => "你是 BotAgent 个人工作台执行 Agent（workspace:owner），严禁访问或推测任何外部群聊或私聊。",
        _ => "你是受控服务器执行 Agent。遵循工具策略与审批边界。"
    };

    private static IReadOnlyList<BotAgent.Engine.Agent.IAgentTool> ComposeSessionTools(
        Assembly a,
        BotAgent.Domain.Agent.AgentSessionRecord session,
        IExecutionTargetRegistry targetRegistry,
        BotAgent.Engine.Agent.ProcessHandleAffinityMap handleAffinity,
        BotAgent.Domain.Ports.IAgentSessionRepository sessionRepo,
        BotAgent.Domain.Ports.ISubagentRepository subagentRepo,
        BotAgent.Engine.Agent.ISubagentOrchestrator? subagentOrch)
    {
        var serverAccess = ServerToolAccess.Resolve(a.Box.Current, DockerAvailability.IsAvailable);
        IReadOnlySet<string> allowed = serverAccess.Tools;
        if (session.ScopeKind == BotAgent.Domain.Agent.AgentScopeKind.Subagent)
        {
            var link = subagentRepo.GetByChildId(session.SessionId);
            var delegated = link is not null
                ? BotAgent.Domain.Agent.SubagentPolicy.ComputeDelegatedTools(allowed, link.Delegation.DelegatedTools)
                : BotAgent.Domain.Agent.SubagentPolicy.ComputeDelegatedTools(allowed, null);
            allowed = new HashSet<string>(delegated, StringComparer.Ordinal);
        }

        var list = BotAgent.Engine.Agent.BuiltinExecutionTools.CreateAll(
            targetRegistry, allowed, handleAffinity: handleAffinity).ToList();
        var access = new BotAgent.Domain.Agent.AgentAccessContext(
            session.ScopeKind,
            session.ScopeKey,
            IsOwner: session.ScopeKind == BotAgent.Domain.Agent.AgentScopeKind.WorkspaceOwner,
            CallerSessionId: session.SessionId);
        foreach (var extra in BotAgent.Engine.Agent.SubagentAndSearchTools.CreateForSession(
            session, access, sessionRepo, session.ScopeKind == BotAgent.Domain.Agent.AgentScopeKind.Subagent ? null : subagentOrch))
        {
            if (session.ScopeKind != BotAgent.Domain.Agent.AgentScopeKind.Subagent || allowed.Contains(extra.Schema.Name))
                list.Add(extra);
        }
        if (session.ScopeKind == BotAgent.Domain.Agent.AgentScopeKind.WorkspaceOwner && access.IsOwner)
        {
            list.Add(new BotAgent.Engine.Agent.SwitchTargetTool(
                session, access, targetRegistry, sessionRepo, () => BotAgent.Adapters.Time.Clock.Now));
        }
        return list;
    }
}
