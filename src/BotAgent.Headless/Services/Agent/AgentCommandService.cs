using System.Collections.Concurrent;
using System.Globalization;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Mcp;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Permissions;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Qq;
using BotAgent.Engine.Runtime;
using BotAgent.Services.Conversations;
using BotAgent.Services.OneBot;
using BotAgent.Services.Panel;
using BotAgent.Services.Platforms;
using BotAgent.Services.Plugins;
using BotAgent.Services.Qq;

namespace BotAgent.Services.Agent;

/// <summary>
/// <c>//</c> 与自然对话 agent 门面：协调准入策略、会话台账子命令、聊天审批与任务执行闭环。
/// </summary>
public sealed class AgentCommandService : IAgentCommandService
{
    private readonly SettingsBox _box;
    private readonly IChatChannelSource _source;
    private readonly IAgentSessionStore _agentSessions;
    private readonly ServerAgentRunner? _serverAgent;
    private readonly AgentHooks _hooks;
    private readonly IQqActions? _actionGateway;
    private readonly PlatformPolicyResolver? _platformPolicies;
    private readonly Func<string, bool>? _pluginAllows;
    private readonly ChatTaskRuntimeBridge _chatBridge = new();
    private readonly ConcurrentDictionary<string, bool> _serverAgentBusy = new();
    private readonly ConcurrentDictionary<string, (AgentTask Task, CancellationTokenSource Cts)> _serverAgentCurrent = new();

    private readonly AgentCommandAccessPolicy _policy;
    private readonly AgentSessionCommandHandler _sessions;
    private readonly AgentRuntimeApprovalHandler _approvals;
    private readonly AgentChatTaskCoordinator _tasks;

    public AgentCommandService(
        SettingsBox box,
        IChatChannelSource source,
        IModelClient brain,
        ConversationRegistry registry,
        PanelNotifier ui,
        IAgentSessionStore agentSessions,
        ServerAgentRunner serverAgent,
        IAgentImageStore images,
        AgentHooks hooks,
        IQqActions? actionGateway = null,
        PlatformPolicyResolver? platformPolicies = null,
        Func<string, bool>? pluginAllows = null,
        IUnifiedMemory? unifiedMemory = null,
        PluginManager? plugins = null)
    {
        _ = ui;
        _box = box;
        _source = source;
        _agentSessions = agentSessions;
        _serverAgent = serverAgent;
        _hooks = hooks;
        _actionGateway = actionGateway;
        _platformPolicies = platformPolicies;
        _pluginAllows = pluginAllows;

        _policy = new AgentCommandAccessPolicy(box, hooks, platformPolicies, plugins, serverAgent is not null);
        _sessions = new AgentSessionCommandHandler(box, agentSessions, registry, brain, hooks, _policy);
        _tasks = new AgentChatTaskCoordinator(
            box, source, brain, registry, agentSessions, unifiedMemory, serverAgent, images, hooks,
            actionGateway, platformPolicies, pluginAllows, _chatBridge, _policy, _sessions,
            _serverAgentBusy, _serverAgentCurrent);
        _approvals = new AgentRuntimeApprovalHandler(
            box, registry, hooks, _chatBridge,
            () => _tasks.TaskRuntime, () => _policy.AccessRoles, () => _tasks.ConfiguredApprovers);

        if (_serverAgent is not null)
        {
            _serverAgent.Progress += _tasks.OnAgentProgress;
        }

        RebuildAgentUsers();
    }

    private AppSettings _settings => _box.Current;

    internal void BindTaskRuntime(
        AgentTaskRuntime runtime,
        Func<AgentTaskRequest, AgentTaskRequest> prepareTask,
        IAccessRoleResolver? accessRoles = null,
        Func<HashSet<string>>? configuredApprovers = null)
        => _tasks.BindTaskRuntime(runtime, prepareTask, accessRoles, configuredApprovers);

    internal void BindAccessRoles(IAccessRoleResolver accessRoles)
        => _policy.BindAccessRoles(accessRoles);

    internal bool IsChatTask(string taskId) => _chatBridge.TryGet(taskId, out _);

    internal EffectiveConversationSettings? ResolveConversationSettings(string sourceKey, PlatformContext? context = null)
        => _policy.ResolveConversationSettings(sourceKey, context);

    internal IReadOnlyList<string> GetSameScopeReadPluginToolIds(string sourceKey)
        => _serverAgent?.GetSameScopeReadPluginToolIds(sourceKey) ?? [];

    internal string[] BuildGeneralAssistantToolScope(string sourceKey)
        => _tasks.BuildGeneralAssistantToolScope(sourceKey);

    internal Task<AgentTaskExecution> ExecuteChatTaskAsync(AgentTaskRequest request, CancellationToken ct)
        => _tasks.ExecuteChatTaskAsync(request, ct);

    internal bool HasPendingRuntimeApprovalInConversation(InboundChatMessage msg)
        => _approvals.HasPendingApprovalInConversation(msg);

    internal bool TryHandleRuntimeTaskApproval(InboundChatMessage msg, ApprovalCommand cmd)
        => _approvals.TryHandleApproval(msg, cmd);

    internal IReadOnlyList<string> GetTaskMcpToolNames()
        => _serverAgent?.GetTaskMcpToolNames() ?? [];

    internal IReadOnlyList<McpToolInfo> CaptureTaskPythonLeases(IEnumerable<string> names)
        => _serverAgent?.CaptureTaskPythonLeases(names) ?? [];

    public void RebuildAgentUsers() => _policy.RebuildAgentUsers();

    public async Task<AgentTask> RunServerAgentDirectAsync(string prompt, int timeoutSeconds, CancellationToken ct = default,
        IReadOnlyList<string>? toolScope = null, IReadOnlyList<McpToolInfo>? pythonToolLeases = null, string? sourceKey = null,
        bool allowQqHost = true)
    {
        var effectiveSourceKey = string.IsNullOrWhiteSpace(sourceKey) ? "panel:test" : sourceKey.Trim();
        var gateway = _actionGateway ?? _source as IQqActions;
        var allowDirectQq = allowQqHost
            && gateway is not null
            && !string.Equals(effectiveSourceKey, "workspace:owner", StringComparison.Ordinal)
            && !effectiveSourceKey.StartsWith("feishu:", StringComparison.OrdinalIgnoreCase)
            && !effectiveSourceKey.StartsWith("official:", StringComparison.OrdinalIgnoreCase)
            && !effectiveSourceKey.StartsWith("local:", StringComparison.OrdinalIgnoreCase);
        var task = new AgentTask
        {
            Id = $"p{Clock.Now.ToUnixTimeMilliseconds()}-{Guid.NewGuid().ToString("N")[..6]}",
            SourceKey = effectiveSourceKey,
            Prompt = prompt,
            Session = string.Equals(effectiveSourceKey, "workspace:owner", StringComparison.Ordinal) ? "workspace-owner" : "botagent-panel",
            ToolScope = toolScope,
            PythonToolLeases = Array.AsReadOnly((pythonToolLeases ?? []).ToArray()),
            QqHost = allowDirectQq
                ? new SessionQqActionHost(gateway!, true, 0, 0, 0, _hooks.SelfId(), _platformPolicies, Channels.Private, _pluginAllows)
                : null
        };

        if (_serverAgent is null)
        {
            task.Fail("服务器内置 agent 没开（面板里打上）");
            return task;
        }
        if (!_policy.EvaluateAgentAdmission("web", isOwner: true, isAllowedUser: true, isWebSession: true))
        {
            task.Fail("Agent 运行时插件（system.agent）未启用或不可用");
            return task;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 10, 900)));
        await _serverAgent.RunAsync(task, timeout.Token);
        return task;
    }

    public async Task<AgentTask> RunPanelAgentDirectAsync(string sourceKey, string sessionId, string prompt,
        int timeoutSeconds, string target, CancellationToken ct = default,
        IReadOnlyList<string>? toolScope = null, IReadOnlyList<McpToolInfo>? pythonToolLeases = null,
        bool allowQqHost = true)
    {
        if (!target.Equals("server", StringComparison.OrdinalIgnoreCase)
            && !target.Equals("服务器", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("host_backend_removed");
        }

        var session = _agentSessions.Find(sourceKey, sessionId);
        if (session is null || session.Backend != "server")
        {
            throw new InvalidOperationException("Agent 会话不存在或已被删除");
        }

        var runId = _agentSessions.StartRun(sourceKey, session.Id, prompt);
        try
        {
            var task = await RunServerAgentDirectAsync(prompt, timeoutSeconds, ct, toolScope, pythonToolLeases, sourceKey, allowQqHost);
            _agentSessions.FinishRun(sourceKey, session.Id, runId, task.Ok, task.DurationMs, task.ToolCalls,
                task.Ok ? (task.Text ?? string.Empty) : (task.Error ?? "失败"));
            return task;
        }
        catch (OperationCanceledException)
        {
            _agentSessions.FinishRun(sourceKey, session.Id, runId, false, 0, 0, "cancelled");
            throw;
        }
        catch (Exception ex)
        {
            _agentSessions.FinishRun(sourceKey, session.Id, runId, false, 0, 0, ex.Message);
            throw;
        }
    }

    public bool TryParseCommand(string rawText, out string payload)
        => _policy.TryParseAgentCommand(rawText, out payload);

    public async Task RunCommandSafeAsync(BotConversation conversation, InboundChatMessage msg, string payload)
    {
        try
        {
            await HandleAgentCommandAsync(conversation, msg, payload);
        }
        catch (Exception ex)
        {
            _hooks.Log($"agent 命令处理异常: {ex.GetType().Name} {ex.Message}");
        }
    }

    public bool CanRunNatural(BotConversation conversation, long senderId)
        => CanRunNatural(conversation, new ChatMessage
        {
            Role = MessageRole.Peer,
            Text = string.Empty,
            Timestamp = Clock.Current.UtcNow,
            SenderId = senderId
        }, envelope: null);

    public bool CanRunNatural(BotConversation conversation, ChatMessage trigger, PlatformInboundEnvelope? envelope = null)
        => _policy.CanRunNatural(conversation, trigger, envelope);

    public Task RunNaturalSafeAsync(BotConversation conversation, ChatMessage trigger, string task, string? ack)
        => RunNaturalSafeAsync(conversation, trigger, envelope: null, task, ack);

    public async Task RunNaturalSafeAsync(
        BotConversation conversation, ChatMessage trigger, PlatformInboundEnvelope? envelope, string task, string? ack)
    {
        try
        {
            await HandleNaturalAsync(conversation, trigger, envelope, task, ack);
        }
        catch (Exception ex)
        {
            _hooks.Log($"自然 agent 处理异常: {ex.GetType().Name} {ex.Message}");
        }
    }

    public static string? NaturalSubCommand(string payload) => AgentCommandAccessPolicy.NaturalSubCommand(payload);

    private async Task HandleAgentCommandAsync(BotConversation conversation, InboundChatMessage msg, string payload)
    {
        if (_serverAgent is null || !await _policy.AllowAgentCommandAsync(conversation, msg, payload))
        {
            return;
        }

        _hooks.Log($"agent 命令（{AgentMask.Shorten(msg.UserId.ToString(CultureInfo.InvariantCulture))}）: 长度 {payload.Length}");

        var (wantParsed, payloadStripped) = AgentCommandAccessPolicy.StripTargetPrefix(payload);
        payload = payloadStripped;

        var want = wantParsed.Length > 0 ? wantParsed : (_settings.AgentTarget ?? "auto").Trim();
        var named = want.Length > 0 &&
                    !new[] { "auto", "server", "服务器", "host", "外部" }
                        .Contains(want, StringComparer.OrdinalIgnoreCase)
            ? want
            : null;

        var route = _policy.ResolveRoute(want, named);
        if (route.RemovedTarget)
        {
            await _sessions.ReplyRemovedTargetAsync(conversation, named ?? want);
            return;
        }

        var subject = InboundSubjectIdentity.Resolve(msg, PlatformSourceExecution.Current?.Context);
        var (role, isExplicitRbac) = _policy.ResolveSubjectRoleWithSource(subject, conversation.SourceKey, msg.UserId, msg.Channel);
        var isOpsAuthorized = !isExplicitRbac || role == WorkspaceRole.BotOwner;
        if (await TryHandleAgentSubCommandAsync(conversation, msg, payload, want, named, isOpsAuthorized))
        {
            return;
        }

        if (payload.Length == 0)
        {
            await _hooks.SendPlainAsync(conversation, _sessions.HelpText(conversation.SourceKey));
            return;
        }

        payload += await _tasks.BuildAgentImageNoteAsync(msg);

        if (!route.UseServer)
        {
            await _sessions.ReplyNoRouteAsync(conversation, route.ServerSwitch);
            return;
        }

        await _tasks.RunOnServerWithRoleAsync(conversation, msg, payload, isOpsAuthorized: isOpsAuthorized);
    }

    private async Task HandleNaturalAsync(
        BotConversation conversation, ChatMessage trigger, PlatformInboundEnvelope? envelope, string task, string? ack)
    {
        if (trigger.SenderId is not long senderId || !CanRunNatural(conversation, trigger, envelope))
        {
            _hooks.Log("[自然 agent] 资格复核未通过，丢弃");
            return;
        }

        var (isGroup, targetId) = conversation.Target;
        var msg = new InboundChatMessage(
            trigger.QqMessageId ?? 0, isGroup, senderId, isGroup ? targetId : 0,
            trigger.SenderName ?? string.Empty, trigger.Text, trigger.Timestamp, trigger.MentionedBot,
            ImageUrls: trigger.ImageUrls,
            Channel: Channels.ChannelOf(conversation.SourceKey))
        {
            Envelope = envelope
        };

        var payload = task.Trim();
        _hooks.Log($"[自然 agent]（{AgentMask.Shorten(senderId.ToString(CultureInfo.InvariantCulture))}）: 任务 {payload.Length} 字");

        if (NaturalSubCommand(payload) is { } sub)
        {
            await TryHandleAgentSubCommandAsync(conversation, msg, sub, "auto", null);
            return;
        }

        var route = _policy.ResolveRoute("auto", null);
        if (!route.UseServer)
        {
            await _hooks.SendPlainAsync(conversation, "这件事我现在动不了手（服务器 agent 没开），等管理员打开再找我～");
            return;
        }

        var handleSubject = AgentCommandAccessPolicy.ResolveInboundSubject(
            conversation.SourceKey, senderId, envelope, PlatformSourceExecution.Current?.Context);
        var (handleRole, handleExplicit) = _policy.ResolveSubjectRoleWithSource(
            handleSubject, conversation.SourceKey, senderId, Channels.ChannelOf(conversation.SourceKey));
        var isOpsAuthorized = !handleExplicit || handleRole == WorkspaceRole.BotOwner;

        payload += await _tasks.BuildAgentImageNoteAsync(msg);
        await _tasks.RunOnServerWithRoleAsync(conversation, msg, payload, ack, natural: true, isOpsAuthorized: isOpsAuthorized);
    }

    // 供回归测试直接通过反射验证状态与子命令分支；业务统一由协作类承载。
    private Task RunOnServerAsync(BotConversation conversation, InboundChatMessage msg, string payload,
        string? ack = null, bool natural = false)
        => _tasks.RunOnServerWithRoleAsync(conversation, msg, payload, ack, natural, isOpsAuthorized: true);

    private async Task<bool> TryHandleAgentSubCommandAsync(
        BotConversation conversation, InboundChatMessage msg, string payload, string want, string? named, bool isOpsAuthorized = true)
    {
        _ = msg;
        var head = payload.Split(' ', 2)[0].ToLowerInvariant();
        if (head is "stop" or "cancel" or "停止" or "取消" or "中断")
        {
            var cancelled = _tasks.CancelRunning(conversation.SourceKey);
            await _hooks.SendPlainAsync(conversation,
                cancelled > 0 ? $"已让它停掉（{cancelled} 个任务）。" : "现在没有在跑的任务。");
            return true;
        }

        if (head is "status" or "状态")
        {
            if (!isOpsAuthorized)
            {
                await _hooks.SendPlainAsync(conversation, "该运维查询仅限号主（BotOwner）操作。");
                return true;
            }
            var preferred = (_settings.AgentTarget ?? "auto").Trim();
            var serverOn = _settings.EnableServerAgent;
            var decision = _policy.ResolveRoute(want, named);
            var willUse = decision.RemovedTarget
                ? "（已退役的 host/@设备目标；请把 AgentTarget 改成 server 或 auto）"
                : decision.UseServer ? "服务器 agent" : "（服务器 agent 开关关闭）";

            await _hooks.SendPlainAsync(conversation,
                $"服务器内置 agent：{(serverOn ? "开" : "关")}（工具 {(_settings.AgentServerTools.Length == 0 ? "全部" : _settings.AgentServerTools)}）\n" +
                $"  QQ 动作：{QqActionCatalog.Summarize(QqActionCatalog.ParseAllowed(_settings.AgentServerQqActions))}\n" +
                $"优先：{preferred}\n当前会走：{willUse}\n单条指定：//@server …（//@host、//@设备名、//import、//pi 已退役）");
            return true;
        }

        if (head is "help" or "?" or "帮助" or "命令")
        {
            await _hooks.SendPlainAsync(conversation, _sessions.HelpText(conversation.SourceKey));
            return true;
        }

        return await _sessions.TryHandleSessionSubCommandAsync(conversation, payload, head, want, named, isOpsAuthorized);
    }
}

/// <summary>
/// agent 命令要用到的宿主回调契约（方向：用例 → 宿主）。
/// </summary>
public readonly record struct AgentHooks(
    Action<string> Log,
    Func<long> SelfId,
    Func<long, bool> IsOfficialUserAllowed,
    Func<BotConversation, string, Task> SendPlainAsync);
