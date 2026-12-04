using BotAgent.Domain.Agent;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Mcp;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Permissions;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Qq;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Platforms;
using BotAgent.Engine.Runtime;
using BotAgent.Services.Conversations;
using BotAgent.Services.OneBot;
using BotAgent.Services.Panel;
using BotAgent.Services.Permissions;
using BotAgent.Services.Plugins;
using BotAgent.Services.Qq;
using BotAgent.Services.Platforms;
using System.Globalization;
using System.Text.Json.Nodes;

namespace BotAgent.Services.Agent;

/// <summary>
/// 「//」agent 命令整块：解析 → 用户白名单 → 目标路由 → 跑起来 → 把结果说回群里，
/// 外加 agent 会话台账（新建/切换/重命名/删除/重置/导入 pi 会话）与面板要的会话清单。
///
/// 三条纪律（搬进来时原样保留，别改）：
///   ① **命令的权限落到具体某个人**：<c>AgentAllowedUsers</c> 空 = 谁都不能用；
///      官方通道额外认「官方白名单·私聊」里显式列出的人（别名号 8e15 起，见 <see cref="AgentHooks.IsOfficialUserAllowed" />）。
///   ② **结果只往它来的那个会话说**：<c>OnAgentProgress/OnAgentFinished</c> 按 sourceKey 回群，
///      找不到会话就丢（不回面板、也不乱发）。
///   ③ **命令不碰 UI**：所有回话都走 <see cref="AgentHooks.SendPlainAsync" />（不分句、不走人设）。
///
/// 宿主能力（日志、自己的 QQ 号、官方白名单、回话）从 <see cref="AgentHooks" /> 注入 —— 方向是「用例 → 宿主」。
/// </summary>
public sealed partial class AgentCommandService : IAgentCommandService
{
    private readonly SettingsBox _box;
    private readonly IQqChatSource _source;
    private readonly IModelClient _brain;
    private readonly ConversationRegistry _registry;
    private readonly PanelNotifier _ui;
    private readonly IAgentSessionStore _agentSessions;
    private readonly IUnifiedMemory? _unifiedMemory;
    private readonly ServerAgentRunner _serverAgent;
    private readonly IAgentImageStore _images;
    private readonly AgentHooks _hooks;
    private readonly IQqActions? _actionGateway;
    private readonly PlatformPolicyResolver? _platformPolicies;
    private readonly Func<string, bool>? _pluginAllows;
    private readonly PluginManager? _plugins;
    private readonly ChatTaskRuntimeBridge _chatBridge = new();
    private AgentTaskRuntime? _taskRuntime;
    private Func<AgentTaskRequest, AgentTaskRequest>? _prepareTask;
    private IAccessRoleResolver? _accessRoles;
    private Func<HashSet<string>>? _configuredApprovers;

    public AgentCommandService(
        SettingsBox box,
        IQqChatSource source,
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
        _box = box;
        _source = source;
        _brain = brain;
        _registry = registry;
        _ui = ui;
        _agentSessions = agentSessions;
        _unifiedMemory = unifiedMemory;
        _serverAgent = serverAgent;
        _images = images;
        _hooks = hooks;
        _actionGateway = actionGateway;
        _platformPolicies = platformPolicies;
        _pluginAllows = pluginAllows;
        _plugins = plugins;

        // 进度/结果事件只服务这一块，订阅跟着搬过来（以前挂在 BotAgentHost 构造函数里）
        _serverAgent.Progress += OnAgentProgress;
        RebuildAgentUsers();
    }

    private IAgentRuntimeContribution? CurrentAgentRuntime
        => _plugins is not null && _plugins.TryGetContribution<IAgentRuntimeContribution>("system.agent", out var runtime)
            ? runtime
            : null;

    private bool EvaluateAgentAdmission(string channel, bool isOwner, bool isAllowedUser, bool isWebSession)
    {
        if (_plugins is null) return isAllowedUser || isWebSession;
        var runtime = CurrentAgentRuntime;
        if (runtime is null) return false;
        try
        {
            return runtime.EvaluateAdmission(channel, isOwner, isAllowedUser, isWebSession).Allowed;
        }
        catch (InvalidOperationException ex) when (ex.Message is "plugin_contribution_unavailable" or "plugin_dependency_unavailable" or "plugin_contribution_missing")
        {
            return false;
        }
    }

    private AppSettings _settings => _box.Current;

    /// <summary>只读快照：绑定共享的显式任务运行时与 RBAC 解析器，供聊天 // 与自然触发任务收敛入台账。</summary>
    internal void BindTaskRuntime(
        AgentTaskRuntime runtime,
        Func<AgentTaskRequest, AgentTaskRequest> prepareTask,
        IAccessRoleResolver? accessRoles = null,
        Func<HashSet<string>>? configuredApprovers = null)
    {
        if (_taskRuntime is not null)
        {
            _taskRuntime.Changed -= OnTaskRuntimeChanged;
        }

        _taskRuntime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _prepareTask = prepareTask ?? throw new ArgumentNullException(nameof(prepareTask));
        _accessRoles = accessRoles ?? _accessRoles;
        _configuredApprovers = configuredApprovers ?? _configuredApprovers;
        _taskRuntime.Changed += OnTaskRuntimeChanged;
    }

    internal void BindAccessRoles(IAccessRoleResolver accessRoles)
        => _accessRoles = accessRoles ?? throw new ArgumentNullException(nameof(accessRoles));

    internal bool IsChatTask(string taskId) => _chatBridge.TryGet(taskId, out _);

    internal EffectiveConversationSettings? ResolveConversationSettings(string sourceKey, PlatformContext? context = null)
    {
        if (_platformPolicies is null || string.IsNullOrWhiteSpace(sourceKey)) return null;
        EffectivePlatformPolicy policy;
        if (context is not null)
        {
            policy = _platformPolicies.Resolve(context);
        }
        else if (ConversationIdCodec.TryParse(sourceKey, out var parsed))
        {
            var inst = ResolveDeclaredInstanceId(parsed.PlatformId, parsed.AccountScope);
            policy = _platformPolicies.Resolve(new PlatformContext(parsed.PlatformId, parsed.AccountScope, inst));
        }
        else
        {
            var ch = Channels.ChannelOf(sourceKey);
            var pid = PlatformId.Normalize(ch);
            var scope = pid == PlatformId.Feishu ? AccountScope.Default : AccountScope.Legacy;
            var inst = ResolveDeclaredInstanceId(pid, scope);
            policy = !string.IsNullOrEmpty(inst)
                ? _platformPolicies.Resolve(new PlatformContext(pid, scope, inst))
                : _platformPolicies.ResolveForChannel(ch);
        }
        return ConversationProfileResolver.Resolve(_settings, policy, sourceKey);
    }

    private string ResolveDeclaredInstanceId(string platformId, string accountScope)
    {
        var declared = _settings.DeclaredPlatformDrivers;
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

    private (WorkspaceRole Role, bool IsExplicitRbac) ResolveSubjectRoleWithSource(
        SubjectIdentity subject,
        string conversationKey,
        long numericUserId,
        string? channel)
    {
        var officialExplicit = Channels.IsOfficial(channel) && _hooks.IsOfficialUserAllowed(numericUserId);
        if (_accessRoles is not null)
        {
            var isExplicit = _accessRoles.TryResolveExplicitRole(subject, conversationKey, out var explicitRole);
            if (isExplicit) return (explicitRole, true);
            var role = _accessRoles.ResolveRole(subject, conversationKey, _settings.AgentAllowedUsers, officialExplicit);
            return (role, false);
        }

        var legacyAllowed = _agentAllowAll || (_agentUsers.Count > 0 && _agentUsers.Contains(numericUserId)) || officialExplicit;
        return (legacyAllowed ? WorkspaceRole.TrustedMember : WorkspaceRole.Member, false);
    }

    internal IReadOnlyList<string> GetSameScopeReadPluginToolIds(string sourceKey)
        => _serverAgent.GetSameScopeReadPluginToolIds(sourceKey);

    internal string[] BuildGeneralAssistantToolScope(string sourceKey)
    {
        var list = new List<string> { "fetch" };
        list.AddRange(_serverAgent.GetTaskReadOnlyMcpToolNames());
        list.AddRange(_serverAgent.GetSameScopeReadPluginToolIds(sourceKey));
        list.Add("__general_assistant_only__");
        return list.Distinct(StringComparer.Ordinal).ToArray();
    }

    internal async Task<AgentTaskExecution> ExecuteChatTaskAsync(AgentTaskRequest request, CancellationToken ct)
    {
        if (!_chatBridge.TryGet(request.Id, out var entry))
            throw new InvalidOperationException("chat_task_bridge_missing");
        if (!entry.TryEnterExecutor())
            throw new OperationCanceledException(ct);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, entry.Admission.Token);
        try
        {
            await entry.AckGate.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            using var turnScope = BotAgent.Services.Reply.TurnExecutionContext.Enter(new BotAgent.Services.Reply.TurnExecutionContext(
                SourceLease: entry.Task.SourceLease,
                InboundEnvelope: entry.MemoryEnvelope,
                CancellationToken: linked.Token));
            using var memoryTurn = BotAgent.Services.Reply.UnifiedMemoryTurn.Begin(_unifiedMemory, entry.MemoryEnvelope);
            try
            {
                await _serverAgent.RunAsync(entry.Task, linked.Token).ConfigureAwait(false);
            }
            finally
            {
                if (BotAgent.Services.Memory.MemoryUseScope.HasMemory)
                    entry.Task.MemoryDerived = true;
            }
        }
        catch (OperationCanceledException)
        {
            entry.Task.CancelRequested = true;
            entry.Task.Fail("已取消");
        }
        catch (Exception ex)
        {
            entry.Task.Fail("任务执行失败（" + ex.GetType().Name + "）");
        }
        finally
        {
            if (entry.TryFinishExecutor())
            {
                _chatBridge.TryRemove(request.Id, out _);
                entry.Admission.Dispose();
                OnAgentFinished(entry.Task);
            }
        }

        return new AgentTaskExecution
        {
            Ok = entry.Task.Ok,
            Text = null,
            DurationMs = entry.Task.DurationMs,
            ToolCalls = entry.Task.ToolCalls,
            CancelRequested = entry.Task.CancelRequested || ct.IsCancellationRequested
        };
    }

    private void OnTaskRuntimeChanged(AgentTaskSnapshot snapshot)
    {
        if (!AgentTaskTransitions.IsTerminal(snapshot.State)) return;
        if (!_chatBridge.TryGet(snapshot.Id, out var entry)) return;
        if (!entry.TryAbortBeforeStart()) return;

        _chatBridge.TryRemove(snapshot.Id, out _);
        entry.AckGate.TrySetResult();
        var isTimeout = snapshot.State == AgentTaskState.TimedOut;
        entry.Task.CancelRequested = !isTimeout && snapshot.ErrorCode is not ("approval_expired" or "approval_rejected");
        var reasonText = snapshot.ErrorCode switch
        {
            "approval_expired" => "审批超时未处理，任务已取消",
            "approval_rejected" => "审批已拒绝，任务未执行",
            _ when isTimeout => "任务执行超时，已取消",
            _ => "已取消"
        };
        entry.Task.Fail(reasonText);
        entry.Admission.Dispose();
        OnAgentFinished(entry.Task);
    }

    internal bool HasPendingRuntimeApprovalInConversation(QqChatMessage msg)
    {
        if (_taskRuntime is null) return false;
        var parsed = ApprovalFlow.TryParseCommand(msg.Text);
        if (parsed is null) return false;
        if (!_chatBridge.TryGetApprovalOrigin(parsed.Value.RequestId, out var origin)) return false;
        var source = PlatformSourceExecution.Current;
        if (source is not null)
        {
            var resolved = source.Owner.ConversationKey(msg, candidate => string.Equals(candidate, origin.ConversationKey, StringComparison.Ordinal));
            return string.Equals(resolved, origin.ConversationKey, StringComparison.Ordinal);
        }
        var key = Channels.Key(msg.Channel, msg.IsGroup, msg.IsGroup ? msg.GroupId : msg.UserId);
        return string.Equals(key, origin.ConversationKey, StringComparison.Ordinal);
    }

    internal bool TryHandleRuntimeTaskApproval(QqChatMessage msg, ApprovalCommand cmd)
    {
        if (_taskRuntime is null) return false;
        if (!_chatBridge.TryGetApprovalOrigin(cmd.RequestId, out var origin)) return false;
        if (origin.SourceLease is { IsCurrent: false }) return true;

        var incomingSource = PlatformSourceExecution.Current;
        if (origin.SourceLease is not null && (incomingSource is null
            || incomingSource.Origin.Driver != origin.SourceLease.Origin.Driver
            || incomingSource.Lifetime != origin.SourceLease.Lifetime))
        {
            return true;
        }

        string? actualKey = origin.SourceLease is not null
            ? origin.SourceLease.Owner.ConversationKey(msg, candidate => string.Equals(candidate, origin.ConversationKey, StringComparison.Ordinal))
            : Channels.Key(msg.Channel, msg.IsGroup, msg.IsGroup ? msg.GroupId : msg.UserId);
        if (!string.Equals(actualKey, origin.ConversationKey, StringComparison.Ordinal)) return true;

        var subject = InboundSubjectIdentity.Resolve(msg, incomingSource?.Context);
        WorkspaceRole explicitRole = default;
        var hasExplicit = _accessRoles is not null
            && _accessRoles.TryResolveExplicitRole(subject, origin.ConversationKey, out explicitRole);
        var role = hasExplicit
            ? explicitRole
            : (_accessRoles?.ResolveRole(subject, origin.ConversationKey, null, isOfficialExplicitPrivateAllowed: false)
                ?? WorkspaceRole.Member);
        var isExplicitGuest = hasExplicit && explicitRole == WorkspaceRole.Guest;
        var configured = _configuredApprovers?.Invoke() ?? ApprovalStore.NormalizeApprovers(_box.Current.ApprovalApprovers);
        var requesterToken = "user:" + subject.NativeUserId;
        var legacyToken = "user:" + msg.UserId.ToString(CultureInfo.InvariantCulture);
        var explicitDemoted = hasExplicit && explicitRole < WorkspaceRole.GroupManager;
        var isApprover = !isExplicitGuest
            && (role is WorkspaceRole.GroupManager or WorkspaceRole.BotOwner
                || configured.Contains(requesterToken)
                || configured.Contains(legacyToken)
                || (!explicitDemoted && !Channels.IsOfficial(msg.Channel) && origin.IsGroup
                    && msg.SenderRole is { Length: > 0 } sr
                    && ApprovalFlow.GroupApproverRoles.Contains(sr.Trim().ToLowerInvariant(), StringComparer.Ordinal)));

        var conv = _registry.Find(origin.ConversationKey);
        if (!isApprover)
        {
            _hooks.Log($"[审批] 后台任务 {cmd.RequestId} 拒绝非审批人操作（not_an_approver）：{Channels.Describe(origin.ConversationKey)}");
            if (conv is not null)
                _ = SendPlainSafeAsync(conv, origin.SourceLease, "你没有权限审批这个后台任务。");
            return true;
        }

        var approve = cmd.Kind == ApprovalCommandKind.Approve;
        var decision = _taskRuntime.DecideApproval(cmd.RequestId, approve, Clock.Now);
        if (decision == AgentTaskApprovalDecision.Approved)
        {
            _chatBridge.TryRemoveApproval(cmd.RequestId);
            _hooks.Log($"[审批] 后台任务 {cmd.RequestId} 已批准（by {AgentMask.Shorten(subject.NativeUserId)}）：{Channels.Describe(origin.ConversationKey)}");
            if (conv is not null)
                _ = SendPlainSafeAsync(conv, origin.SourceLease, $"✅ 已批准后台任务（编号 {cmd.RequestId}），开始执行。");
            return true;
        }

        if (decision == AgentTaskApprovalDecision.Rejected)
        {
            _chatBridge.TryRemoveApproval(cmd.RequestId);
            _hooks.Log($"[审批] 后台任务 {cmd.RequestId} 已拒绝（by {AgentMask.Shorten(subject.NativeUserId)}）：{Channels.Describe(origin.ConversationKey)}");
            return true;
        }

        _hooks.Log($"[审批] 后台任务 {cmd.RequestId} 状态不可审批（{decision}）：{Channels.Describe(origin.ConversationKey)}");
        if (conv is not null)
            _ = SendPlainSafeAsync(conv, origin.SourceLease, $"审批单 {cmd.RequestId} 已过期或已处理，不能再操作。");
        return true;
    }

    private async Task SendPlainSafeAsync(BotConversation conversation, PlatformSourceLease? lease, string text)
    {
        try
        {
            using var scope = PlatformSourceExecution.Enter(lease);
            await _hooks.SendPlainAsync(conversation, text).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _hooks.Log($"[审批] 回执发送失败（{ex.GetType().Name}）");
        }
    }

    /// <summary>仅转交发现快照中的工具名，不在受理阶段触发 MCP 网络发现。</summary>
    internal IReadOnlyList<string> GetTaskMcpToolNames()
        => _serverAgent.GetTaskMcpToolNames();

    internal IReadOnlyList<McpToolInfo> CaptureTaskPythonLeases(IEnumerable<string> names)
        => _serverAgent.CaptureTaskPythonLeases(names);

    /// <summary>协议端（QQ 动作要用它）—— 只有 OneBot 这条路有。</summary>
    private IQqActions? Gateway => _actionGateway ?? _source as IQqActions;

    // ══════════ 本机 Agent（// 命令，handoff-4 §31）══════════

    /// <summary>允许用 agent 的 QQ 号集合（改设置后会重建）。</summary>
    private HashSet<long> _agentUsers = new();

    /// <summary>节流“你没权限用”的回复：每会话每分钟最多一条（不然人人试一下就是刷屏）。</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _agentDeniedAt = new();

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _agentProgressAt = new();

    /// <summary>重建 agent 用户白名单（跟随设置热更新）。</summary>
    public void RebuildAgentUsers()
    {
        var set = new HashSet<long>();
        foreach (var piece in (_settings.AgentAllowedUsers ?? string.Empty)
                     .Split(new[] { ',', '，', ';', '；', ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (long.TryParse(piece.Trim(), out var qq))
            {
                set.Add(qq);
            }
        }

        // 没配就没收（新白名单空 = 谁都不能用）。
        // 不强行把管理员自己加进去 —— 这种“能在电脑上执行命令”的开关必须写清楚才生效。
        //   * = 白名单会话里**所有人都能用**（管理员显式写 * 才生效，不是默认）
        _agentUsers = set;
        _agentAllowAll = (_settings.AgentAllowedUsers ?? string.Empty)
            .Split(new[] { ',', '，', ';', '；', ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
            .Any(p => p.Trim() == "*");
    }

    /// <summary>“白名单会话里所有人都能用”（AgentAllowedUsers 里写了 <c>*</c>）。</summary>
    private bool _agentAllowAll;

    /// <summary>
    /// 这条消息是不是 agent 命令（<c>//</c> 开头）。是则拆出真正的提示词。
    /// 宽容之处：允许前面先 @ 机器人（群里习惯“@bot //xxx”），但**前缀必须真的在开头**。
    /// </summary>
    private bool TryParseAgentCommand(string rawText, out string payload)
    {
        payload = string.Empty;
        if (!_settings.EnableAgentBridge)
        {
            return false;
        }

        var prefix = string.IsNullOrWhiteSpace(_settings.AgentPrefix) ? "//" : _settings.AgentPrefix.Trim();
        var text = (rawText ?? string.Empty).TrimStart();

        // 剥掉开头的 @某人（含 @全体成员）：只剥 @QQ 号这种形状，不碰正文里的 @
        while (text.StartsWith('@'))
        {
            var space = text.IndexOf(' ');
            if (space <= 0 || space > 20)
            {
                break;
            }

            var handle = text[1..space];
            if (!handle.All(char.IsDigit) && handle != "全体成员")
            {
                break;
            }

            text = text[(space + 1)..].TrimStart();
        }

        if (!text.StartsWith(prefix, StringComparison.Ordinal) || text.Length <= prefix.Length)
        {
            // 光写一个前缀（“//”后面没东西）当用法提示处理，不当普通聊天
            if (text.Equals(prefix, StringComparison.Ordinal))
            {
                payload = string.Empty;
                return true;
            }

            return false;
        }

        payload = text[prefix.Length..].Trim();
        return true;
    }

    /// <summary>
    /// 把这条消息带的图片整理成 agent 任务能用的“附件说明”，追加在任务正文后面（纯文本）。
    /// </summary>
    /// <remarks>
    /// 为什么要有这玩意儿：`//` 任务此前只把**文本**交给 agent —— 消息里的图片段在解析时
    /// 已经变成「[图片]」三个字，URL 根本没跟过去，于是外部设备（本机 pi）与服务器 agent
    /// 都不知道有图（2026-09-19 管理员报“给 Agent 发图片识别不了”，日志里就是 `agent 命令: [图片]`）。
    /// <para>
    /// 两种取法都给上，谁顺手用谁：
    /// ① QQ 直链（带时效 rkey，尽快取）；② 顺手下载一份留档到 <c>data/agent-images/</c>，
    /// 在这台服务器上跑的 agent 可以直接读文件（容器里是 <c>/data/…</c>）。
    /// 不改桥的协议 —— 只是正文里多几行。
    /// </para>
    /// </remarks>
    private async Task<string> BuildAgentImageNoteAsync(QqChatMessage msg)
    {
        if (msg.ImageUrls is not { Count: > 0 } urls)
        {
            return string.Empty;
        }

        var dir = Path.Combine(AppPaths.DataDir, "agent-images");
        var lines = new List<string>();
        var count = 0;
        foreach (var url in urls.Take(3))       // 与聊天识图一致：每条最多 3 张
        {
            count++;
            string? saved = null;
            try
            {
                // 给它 10 秒：下载慢不该把“收到，去跑”这句回话拖太久（失败也不影响任务）。
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var downloaded = await _brain.DownloadImageAsync(url, timeout.Token, msg.MessageId);
                if (downloaded is not null)
                {
                    var ext = string.IsNullOrWhiteSpace(downloaded.Value.Ext) ? ".jpg" : downloaded.Value.Ext;
                    var name = $"{Clock.LocalDateTime:yyyyMMdd-HHmmss}-{msg.MessageId}-{count}{ext}";
            saved = await _images.SaveAsync(dir, name, downloaded.Value.Data);
                }
            }
            catch (Exception ex)
            {
                _hooks.Log($"agent 图片留档失败（不影响任务）：{ex.GetType().Name} {ex.Message}");
            }

            lines.Add($"  图{count}: {url}");
            if (saved is not null)
            {
                lines.Add($"        服务器留档: /data/agent-images/{saved}（宿主 /opt/qqchat/data/agent-images/{saved}）");
            }
        }

            _images.Prune(dir, TimeSpan.FromDays(3));

        _hooks.Log($"agent 任务带了 {count} 张图（已把直链/留档写进任务正文）");
        return "\n\n（这条消息带了 " + count + " 张图片：agent 侧看不到图本体，需要就自己取 ——\n" +
               string.Join("\n", lines) +
               "\n  直链带时效签名、会过期，要看得尽快；取回存成本地文件后当图片打开（本机 pi 可用 read 读图）；" +
               "服务器上的 agent 直接读留档路径。）";
    }

    /// <summary>agent 命令的主入口：权限 → 子命令（stop/status）→ 排任务。</summary>
    /// <remarks>
    /// 包一层 try/catch：调用处是 fire-and-forget（`_ = …`），不接住的话异常会被静默吞掉 ——
    /// 群里表现为“发了 //status 什么都没回”，而日志里一行痕迹都没有（2026-09-17 实测踩过）。
    /// </remarks>
    private async Task RunAgentCommandSafeAsync(BotConversation conversation, QqChatMessage msg, string payload)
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


    /// <summary>
    /// 抽出命令开头的 <c>@目标</c>（`@server` / `@host` / `@服务器` / `@外部` / `@<设备名>`）。
    /// 为什么要这个：面板里改的是“对以后所有命令生效”的优先项，但管理员常常只是**这一条**想指定另一台设备 ⋯（“有时候需要修改不同的外部设备接入”）。
    /// </summary>
    private static (string Target, string Payload) StripTargetPrefix(string payload)
    {
        var text = payload.TrimStart();
        if (!text.StartsWith('@'))
        {
            return (string.Empty, payload);
        }

        var space = text.IndexOf(' ');
        if (space <= 1)
        {
            return (string.Empty, payload);   // 只有 @ 没内容 → 当普通提示词
        }

        var head = text[1..space].Trim();
        if (head.Length == 0 || head.Length > 32)
        {
            return (string.Empty, payload);
        }

        return (head, text[(space + 1)..].TrimStart());
    }

    /// <summary>面板“试一条”用的：直接在容器里跑一次服务器内置 agent（不经过 QQ、不经过外部设备）。</summary>
    public async Task<AgentTask> RunServerAgentDirectAsync(string prompt, int timeoutSeconds, CancellationToken ct = default,
        IReadOnlyList<string>? toolScope = null, IReadOnlyList<McpToolInfo>? pythonToolLeases = null, string? sourceKey = null,
        bool allowQqHost = true)
    {
        var effectiveSourceKey = string.IsNullOrWhiteSpace(sourceKey) ? "panel:test" : sourceKey.Trim();
        var allowDirectQq = allowQqHost
            && Gateway is not null
            && !string.Equals(effectiveSourceKey, "workspace:owner", StringComparison.Ordinal)
            && !effectiveSourceKey.StartsWith("feishu:", StringComparison.OrdinalIgnoreCase)
            && !effectiveSourceKey.StartsWith("official:", StringComparison.OrdinalIgnoreCase)
            && !effectiveSourceKey.StartsWith("local:", StringComparison.OrdinalIgnoreCase);
        var task = new AgentTask
        {
            Id = $"p{Clock.Now.ToUnixTimeMilliseconds()}-{Guid.NewGuid().ToString("N")[..6]}",
            SourceKey = effectiveSourceKey,
            Prompt = prompt,
            Session = string.Equals(effectiveSourceKey, "workspace:owner", StringComparison.Ordinal) ? "workspace-owner" : "qqchat-panel",
            ToolScope = toolScope,
            PythonToolLeases = Array.AsReadOnly((pythonToolLeases ?? []).ToArray()),
            // 面板试跑：没有哪个群/哪个人，参数里的 sender/this 用不了；workspace:owner / 非 QQ 通道 / 计划任务严格禁用 QQ 动作宿。
            QqHost = allowDirectQq
                ? new SessionQqActionHost(Gateway!, true, 0, 0, 0, _hooks.SelfId(), _platformPolicies, Channels.Private, _pluginAllows)
                : null
        };

        if (_serverAgent is null)
        {
            task.Fail("服务器内置 agent 没开（面板里打上）");
            return task;
        }
        if (!EvaluateAgentAdmission("web", isOwner: true, isAllowedUser: true, isWebSession: true))
        {
            task.Fail("Agent 运行时插件（system.agent）未启用或不可用");
            return task;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 10, 900)));
        await _serverAgent.RunAsync(task, timeout.Token);
        return task;
    }

    /// <summary>面板工作台用的持久化单次执行入口：把运行流水写回指定 Agent 会话。</summary>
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

        var runId = _agentSessions.StartRun(sourceKey, session.Id, prompt, null);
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
    /// <summary>
    /// 剥掉“接着上一句说”的前缀（<c>//接着 …</c> / <c>//继续 …</c> / <c>//+ …</c>）。
    /// 只有写了前缀（或面板开了开关）才把上文喂给模型 —— 管理员 2026-09-18：
    /// “每次发送新指令都会把旧指令的内容发送回来，要把每条指令输出单独对待”。
    /// </summary>
    private static (bool Continue, string Prompt) StripContinuePrefix(string payload)
    {
        var text = (payload ?? string.Empty).TrimStart();
        foreach (var prefix in new[] { "接着", "继续", "继承" })
        {
            if (!text.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var rest = text[prefix.Length..].TrimStart(' ', '：', ':', '，', ',', '。', '、');
            // 光写“接着”（后面没说干什么）= 让模型看着上文自己接一句
            return (true, rest.Length == 0 ? "接着上文继续（上一件事接着做或接着说）" : rest);
        }

        return (false, payload ?? string.Empty);
    }

    /// <summary>把会话改回中性的自动名（<c>//reset</c> 用；不动手动改过名的会话）。</summary>
    private void RenameSessionQuietly(string sourceKey, string sessionId)
    {
        try
        {
            var list = _agentSessions.List(sourceKey);
            var index = list.FindIndex(s => s.Id == sessionId);
            var name = index >= 0 ? $"新会话 {index + 1}" : "新会话";
            _agentSessions.SetAutoTitle(sourceKey, sessionId, name);
        }
        catch (Exception ex)
        {
            _hooks.Log($"会话改名失败（无所谓，不影响清空）: {ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>丢给服务器 agent 的 QQ 动作现场</summary>
    private IQqActionHost? BuildQqHost(BotConversation conversation, QqChatMessage msg)
    {
        var lease = PlatformSourceExecution.Current;
        var (isGroup, targetId) = conversation.Target;
        if (lease?.Context.PlatformId == BotAgent.Domain.Platforms.PlatformId.QqOfficial)
            return new OfficialSessionQqActionHost(lease, isGroup, targetId, _platformPolicies, _pluginAllows);
        var actions = lease?.Source as IQqActions ?? (_source is ChannelRouter ? null : Gateway);
        if (actions is null || lease is { IsCurrent: false }) return null;
        return new SessionQqActionHost(actions, isGroup, targetId, msg.UserId, msg.MessageId, _hooks.SelfId(), _platformPolicies,
            Channels.ChannelOf(conversation.SourceKey), _pluginAllows);
    }

    /// <summary>服务器内置 agent 正在跑的会话（单会话串行）。</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _serverAgentBusy = new();

    /// <summary>面板用的：某个聊天的 agent 会话表（含当前标记与外层信息）。</summary>
    public JsonArray BuildAgentSessionsPayload(string sourceKey)
        => new(_agentSessions.List(sourceKey).Select(s => (JsonNode)BuildSessionNode(sourceKey, s)).ToArray());

    /// <summary>面板总览：所有有 agent 会话的聊天（群/好友）。</summary>
    public JsonObject BuildAllAgentSessionsPayload()
    {
        var chats = new JsonObject();
        var total = 0;
        foreach (var (key, sessions) in _agentSessions.AllChats())
        {
            if (string.Equals(key, "workspace:owner", StringComparison.Ordinal))
                continue;
            var conv = _registry.Snapshot().FirstOrDefault(c => c.SourceKey == key);
            var shown = key.Equals("panel:workspace", StringComparison.Ordinal)
                ? "面板工作区"
                : conv is not null ? ChatLabel(conv) : (_settings.AgentMaskSensitive ? AgentMask.ChatLabel(key) : key);
            total += sessions.Count;
            chats[key] = new JsonObject
            {
                ["name"] = shown,
                ["nameRaw"] = conv?.Name ?? key,
                ["sessions"] = new JsonArray(sessions.Select(s => (JsonNode)BuildSessionNode(key, s)).ToArray())
            };
        }

        return new JsonObject
        {
            ["total"] = total,
            ["chatCount"] = chats.Count,
            ["chats"] = chats
        };
    }

    /// <summary>单个会话的面板节点（BuildAgentSessionsPayload 与总览共用）。</summary>
    private JsonObject BuildSessionNode(string sourceKey, AgentSession s)
        => new()
        {
            ["id"] = s.Id,
            ["name"] = MaybeMask(s.Name, sourceKey),
            ["nameRaw"] = s.Name,
            ["backend"] = s.Backend,
            ["device"] = s.Device,
            ["turns"] = s.Turns,
            ["piSession"] = s.PiSessionId,
            ["createdAt"] = s.CreatedAt.ToString("O"),
            ["updatedAt"] = s.UpdatedAt.ToString("O"),
            ["current"] = _agentSessions.IsCurrent(sourceKey, s),
            ["autoNamed"] = s.AutoNamed,
            ["piOwned"] = s.PiOwned,
            ["historyChars"] = s.History.Sum(h => h.Text.Length),
            ["runs"] = new JsonArray(s.Runs.Select(r => (JsonNode)new JsonObject
            {
                ["id"] = r.Id,
                ["at"] = r.At.ToString("O"),
                ["prompt"] = r.Prompt,
                ["ok"] = r.Ok,
                ["durationMs"] = r.DurationMs,
                ["toolCalls"] = r.ToolCalls,
                ["result"] = r.Result,
                ["device"] = r.Device,
                ["piSession"] = r.PiSession
            }).ToArray())
        };

    /// <summary>面板/其它入口：新建 agent 会话（cfg-0.3.3 起只允许 server）。</summary>
    public AgentSession CreateAgentSession(string sourceKey, string backend, string? name)
        => _agentSessions.Create(sourceKey, backend == "server" ? "server" : throw new InvalidOperationException("host_backend_removed"), name);

    /// <summary>面板/其它入口：切换会话。</summary>
    public bool UseAgentSession(string sourceKey, string idOrName)
        => _agentSessions.Use(sourceKey, idOrName, out _);

    /// <summary>面板/其它入口：删除服务器会话（host 历史只读，不在这里删）。</summary>
    public bool DeleteAgentSession(string sourceKey, string idOrName)
    {
        var deleted = _agentSessions.Delete(sourceKey, idOrName);
        return deleted is not null;
    }

    /// <summary>面板/其它入口：清空会话历史。</summary>
    public AgentSession? ImportPiSession(string sourceKey, string piSessionId, string? name)
        => throw new InvalidOperationException("host_backend_removed");

    /// <summary>面板/其它入口：给会话改名（改过就不再被自动标题覆盖）。</summary>
    public bool RenameAgentSession(string sourceKey, string idOrName, string title)
        => _agentSessions.Rename(sourceKey, idOrName, title);

    public bool ResetAgentSession(string sourceKey, string idOrName)
    {
        var session = _agentSessions.Find(sourceKey, idOrName);
        var reset = session is null ? null : _agentSessions.Reset(sourceKey, session.Id);
        return session is not null && reset is not null;
    }

    /// <summary>
    /// 这一条命令**实际**会走哪边。cfg-0.3.3 起只有 server；host/@设备 是已移除目标，
    /// 返回 none + RemovedTarget，由调用方在创建会话/入队/模型调用之前拒绝。
    /// </summary>
    private sealed record AgentRoute(
        string Backend,          // server / none
        bool UseHost,
        bool UseServer,
        bool HostSwitch,
        bool ServerSwitch,
        bool HostOnline,
        bool DeviceDisabled,
        string? DeviceName,
        bool RemovedTarget);

    private AgentRoute ResolveRoute(string want, string? named)
    {
        var serverSwitch = _settings.EnableServerAgent;
        var removed = named is not null
            || want.Equals("host", StringComparison.OrdinalIgnoreCase)
            || want.Equals("外部", StringComparison.OrdinalIgnoreCase)
            || (want.Length > 0
                && !want.Equals("auto", StringComparison.OrdinalIgnoreCase)
                && !want.Equals("server", StringComparison.OrdinalIgnoreCase)
                && !want.Equals("服务器", StringComparison.OrdinalIgnoreCase));
        var useServer = !removed && serverSwitch && _serverAgent is not null;
        return new(useServer ? "server" : "none", false, useServer, false, serverSwitch,
            false, false, named, removed);
    }

    /// <summary>把“名字”或“序号”解析成会话 id（//sessions 里给的序号可用）。</summary>
    private string ResolveSessionRef(string sourceKey, string reference)
    {
        var list = _agentSessions.List(sourceKey);
        if (int.TryParse(reference.Trim(), out var index) && index >= 1 && index <= list.Count)
        {
            return list[index - 1].Id;
        }

        return reference.Trim();
    }

    /// <summary>//help：把所有命令列出来（管理员：“忘记一些命令可以添加一个 help 命令”）。</summary>
    private string HelpText(string sourceKey)
    {
        var list = _agentSessions.List(sourceKey);
        var current = list.FirstOrDefault(s => _agentSessions.IsCurrent(sourceKey, s));
        return
            "服务器 Agent 命令：\n" +
            "//<要做的事>         把这句话交给服务器内置 agent 去干（例：//看下 E:/bot 里最新的报错）\n" +
            "//@server <事>       这一条强制走服务器内置 agent\n" +
            "//sessions         列出这个聊天的会话（几个、叫什么、多少轮、哪个是当前）\n" +
            "//sessions all     列出**所有聊天**的会话总数与标题\n" +
            "//new [名字]       开一个新会话并切过去（不带名字就用第一句话自动起标题）\n" +
            "//use 序号|名字     切到某个会话\n" +
            "//rename 名字      给当前会话改名字\n" +
            "//reset            清空当前服务器会话\n" +
            "//del 序号|名字     删掉某个服务器会话\n" +
            "//stop             停掉正在跑的服务器任务\n" +
            "//status           看服务器 agent 的开关/当前会走哪边\n" +
            "//help             看这份说明\n" +
            "（//@host、//@设备名、//import、//pi 已随本机桥退役，会被明确拒绝）\n" +
            $"（当前会话：{(current is null ? "还没有，发一句 //指令 会自动建" : $"「{MaybeMask(current.Name, sourceKey)}」 {current.Turns} 轮")}）";
    }

    /// <summary>//sessions all：所有聊天的服务器会话总数与标题（严格排除本人 Web 工作台）。</summary>
    private string DescribeAllSessions()
    {
        var chats = _agentSessions.AllChats()
            .Where(c => !string.Equals(c.SourceKey, BotAgent.Domain.Scheduler.SchedulerLimits.WorkspaceOwnerScopeKey, StringComparison.Ordinal))
            .ToList();
        var total = chats.Sum(c => c.Sessions.Count);
        if (total == 0)
        {
            return "现在一个 agent 会话都没有（发一句 //指令 就有了）。";
        }

        var lines = new List<string> { $"全部 agent 会话：{chats.Count} 个聊天 / 共 {total} 个会话" };
        var chatIndex = 0;
        foreach (var (key, sessions) in chats.Take(10))
        {
            chatIndex++;
            var conv = _registry.Snapshot().FirstOrDefault(c => c.SourceKey == key);
            var name = conv is not null ? ChatLabel(conv) : (_settings.AgentMaskSensitive ? AgentMask.ChatLabel(key) : key);
            var titles = sessions.Take(6).Select((s, i) =>
                $"{i + 1}) 服务器·{MaybeMask(s.Name, key)}({s.Turns}轮){(_agentSessions.IsCurrent(key, s) ? "←" : string.Empty)}");
            var more = sessions.Count > 6 ? $" 等 {sessions.Count} 个" : string.Empty;
            lines.Add($"{chatIndex}. {name}（{sessions.Count} 个）：{string.Join("、", titles)}{more}");
        }

        if (chats.Count > 10)
        {
            lines.Add($"（还有 {chats.Count - 10} 个聊天的没列出来）");
        }

        lines.Add("看某个聊天的完整列表：在那个聊天里发 //sessions。");
        return string.Join("\n", lines);
    }

    /// <summary>//sessions 的展示文本（只列服务器会话）。</summary>
    private string DescribeSessions(string sourceKey)
    {
        var list = _agentSessions.List(sourceKey);
        if (list.Count == 0)
        {
            return "这个会话还没有 agent 会话（发第一条 //指令 时会自动建一个）。\n" +
                   "用法：//new [名字] 新建、//use <名字|序号> 切换、//del <名字|序号> 删除、//reset 清空当前。";
        }

        var primary = _agentSessions.FindCurrent(sourceKey, "server");
        var lines = new List<string> { $"agent 会话（共 {list.Count} 个，← 是下一句指令会用的；改它们用 //use 序号）：" };
        for (var i = 0; i < list.Count; i++)
        {
            var s = list[i];
            var where = "服务器内置";
            var ago = Clock.Now - s.UpdatedAt;
            var when = ago.TotalMinutes < 1 ? "刚刚"
                : ago.TotalHours < 1 ? $"{(int)ago.TotalMinutes} 分钟前"
                : ago.TotalDays < 1 ? $"{(int)ago.TotalHours} 小时前"
                : $"{(int)ago.TotalDays} 天前";
            // “当前”要标得让人一眼分清：只有主那个（下一句真会用的）带 ←，
            // 另一个后端的当前会话写成「另一路的当前」—— 不然 //rename/`//reset` 改到哪个全靠猜。
            var mark = primary is not null && s.Id == primary.Id ? " ←" : string.Empty;
            lines.Add($"{i + 1}. {MaybeMask(s.Name, sourceKey)} [{where}] {s.Turns} 轮 · {when}{mark}");
        }

        lines.Add("用法：//new [名字] 新建并切换、//use 序号|名字 切换、//rename 名字 改名（改标 ← 那个）、//del 序号|名字 删除、//reset 清空标 ← 那个；//help 看全部命令。");
        return string.Join("\n", lines);
    }

    /// <summary>正在跑的服务器 agent 任务（//stop 要能把它连命令一起杀掉）。</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (AgentTask Task, CancellationTokenSource Cts)> _serverAgentCurrent = new();

    private bool ShouldReplyDenied(string sourceKey)
    {
        var now = Clock.Now;
        if (_agentDeniedAt.TryGetValue(sourceKey, out var last) && now - last < TimeSpan.FromSeconds(60))
        {
            return false;
        }

        _agentDeniedAt[sourceKey] = now;
        return true;
    }

    /// <summary>agent 任务的进度回群（服务器路径）。</summary>
    private async void OnAgentProgress(AgentTask task)
    {
        using var sourceScope = PlatformSourceExecution.Enter(task.SourceLease);
        if (_source is ChannelRouter && (task.SourceLease is null || !task.SourceLease.IsCurrent)) return;
        try
        {
            var every = Math.Clamp(_settings.AgentProgressSeconds, 0, 3600);
            if (every <= 0 || !ConversationsByKey(task.SourceKey, out var conversation))
            {
                return;
            }

            var now = Clock.Now;
            if (_agentProgressAt.TryGetValue(task.SourceKey, out var last) && now - last < TimeSpan.FromSeconds(every))
            {
                return;
            }

            _agentProgressAt[task.SourceKey] = now;
            var elapsed = now - task.StartedAt;
            var note = string.IsNullOrWhiteSpace(task.LastNote) ? string.Empty : $"（{MaybeMask(task.LastNote, task.SourceKey)}）";
            await _hooks.SendPlainAsync(conversation, $"⏳ 还在服务器上跑…已 {elapsed.TotalSeconds:F0} 秒{note}");
        }
        catch (Exception ex)
        {
            _hooks.Log("agent 进度回话失败: " + ex.Message);
        }
    }

    private async void OnAgentFinished(AgentTask task)
    {
        using var sourceScope = PlatformSourceExecution.Enter(task.SourceLease);
        var memoryDerived = task.MemoryDerived || BotAgent.Services.Memory.MemoryUseScope.HasMemory;
        try
        {
            // 服务器内置后端：把这一轮的对话存回会话（下一轮同一会话能接上）
            if (!memoryDerived
                && task.Conversation is { Count: > 0 } && task.SessionRef is { } session &&
                session.Backend == "server")
            {
                _agentSessions.AppendTurn(task.SourceKey, session.Id, task.Conversation);
                var saved = _agentSessions.History(task.SourceKey, session.Id);
                _hooks.Log($"[会话] 「{session.Name}」记下本轮对话（共 {saved.Count} 条 / {saved.Sum(x => x.Text.Length)} 字）——下一句接着聊");
            }

            // 不论哪个后端，都把这次执行的结果写进“小会话”记录
            if (task.SessionRef is { } runSession && task.RunId is { Length: > 0 } runId)
            {
                _agentSessions.FinishRun(task.SourceKey, runSession.Id, runId, task.Ok, task.DurationMs,
                    task.ToolCalls, memoryDerived
                        ? "受控记忆任务：不持久化模型派生上下文。"
                        : task.Ok ? (task.Text ?? string.Empty) : (task.Error ?? "失败"));
            }

            if (_source is ChannelRouter && (task.SourceLease is null || !task.SourceLease.IsCurrent)) return;
            if (!ConversationsByKey(task.SourceKey, out var conversation))
            {
                return;
            }

            var seconds = task.DurationMs > 0 ? task.DurationMs / 1000.0 : (Clock.Now - task.StartedAt).TotalSeconds;
            if (task.Ok)
            {
                _hooks.Log(memoryDerived
                    ? $"agent 完成（{seconds:F0}s，{task.ToolCalls} 次工具调用；受控记忆结果不记正文）"
                    : $"agent 完成（{seconds:F0}s，{task.ToolCalls} 次工具调用）: {TextRules.Shorten(task.Text ?? string.Empty, 80)}");

                // agent 会翻日志/数据，结论里很可能带 QQ 号或群友昵称 —— 回群前过一遍脱敏开关
                //（面板里的“列出会话时脱敏”默认是开的；关掉就原样发，管理员自己的选择）。
                await _hooks.SendPlainAsync(conversation, MaybeMask(task.Text ?? string.Empty, task.SourceKey));
            }
            else
            {
                _hooks.Log(memoryDerived ? $"agent 失败（{seconds:F0}s；受控记忆错误不记正文）" : $"agent 失败（{seconds:F0}s）: {task.Error}");
                await _hooks.SendPlainAsync(conversation, $"❌ 服务器上跑失败了（{seconds:F0}s）：{TextRules.Shorten(task.Error ?? "未知错误", 300)}");
            }

            // 跑完再综结标题：拿最近的轮次（含刚刚这轮）给模型，综结出一个能认出“这个会话在干什么”的标题。
            // 放在回话之后（主人先看到结果），失败也不影响任何东西；手动改过名的会话不动。
            if (!memoryDerived) await SummarizeSessionTitleAsync(task);
        }
        catch (Exception ex)
        {
            _hooks.Log("agent 结果回话失败: " + (memoryDerived ? ex.GetType().Name : ex.Message));
        }
    }

    /// <summary>
    /// 一轮跑完后按上下文综结会话标题（只改自动名的会话）。
    /// 管理员要求：“不要每发一条指令就重新命名，执行完按上下文内容综结标题，而不是简单复用”。
    /// </summary>
    private async Task SummarizeSessionTitleAsync(AgentTask task)
    {
        try
        {
            if (task.SessionRef is not { } session || _brain is null)
            {
                return;
            }

            // 手动改过名的会话不动（//rename 的意图优先）
            if (_agentSessions.Find(task.SourceKey, session.Id) is not { AutoNamed: true } current)
            {
                return;
            }

            var digest = _agentSessions.SessionDigest(task.SourceKey, session.Id);
            if (string.IsNullOrWhiteSpace(digest))
            {
                return;
            }

            var title = await _brain.SummarizeSessionTitleAsync(digest, current.Name, CancellationToken.None);
            if (string.IsNullOrWhiteSpace(title))
            {
                return;
            }

            if (_agentSessions.SetAutoTitle(task.SourceKey, session.Id, title))
            {
                _hooks.Log($"[会话] 按上下文综结标题：「{current.Name}」→「{title}」");
            }
        }
        catch (Exception ex)
        {
            _hooks.Log("[会话] 综结标题失败（不影响任务）: " + ex.Message);
        }
    }

    // ══════════ 宿主要用的窄口（改名/转发用，不改语义） ══════════

    /// <summary>按开关决定要不要遮盖文本（开关关掉就原样返回）。策略在 <see cref="MaskingRules" />。</summary>
    private string MaybeMask(string text, string? sourceKey = null)
        => MaskingRules.Text(_settings.AgentMaskSensitive, text, sourceKey is null ? null : _registry.KnownNames(sourceKey));

    /// <summary>按开关决定聊天的显示名：开=「群聊 940***75」，关=真名。</summary>
    private string ChatLabel(BotConversation conversation)
        => MaskingRules.ChatLabel(_settings.AgentMaskSensitive, conversation);

    /// <summary>按 sourceKey 找会话（agent 结果回来时只能用 key）。</summary>
    private bool ConversationsByKey(string sourceKey, out BotConversation conversation)
    {
        conversation = _registry.Find(sourceKey)!;
        return conversation is not null;
    }

    // ══════════ 入站与面板的入口（同名转发，签名不变） ══════════

    /// <summary>这条消息是不是 agent 命令（<c>//</c> 开头）。是则拆出真正的提示词。</summary>
    public bool TryParseCommand(string rawText, out string payload) => TryParseAgentCommand(rawText, out payload);

    /// <summary>跑一条 agent 命令（异常只记日志：命令挂了不该带崩接收循环）。</summary>
    public Task RunCommandSafeAsync(BotConversation conversation, QqChatMessage msg, string payload)
        => RunAgentCommandSafeAsync(conversation, msg, payload);
}

/// <summary>
/// agent 命令这块要用到的宿主能力（由 BotAgentHost 提供实现）。
/// 全是回调而不是接口实现，是为了让宿主那边**一个方法都不新增**：接线只写在构造函数的参数里。
/// </summary>
/// <param name="Log">普通运行日志（写文件 + 推面板）。</param>
/// <param name="SelfId">登录的 QQ 号（0 = 未知）；QQ 动作里要带上它。</param>
/// <param name="IsOfficialUserAllowed">
/// 官方通道里这个（别名）号是不是被「官方白名单·私聊」显式列出 —— 列出才算有权限（空 = 全部接受不算）。
/// </param>
/// <param name="SendPlainAsync">发一条纯文本（agent 回话专用：不走人设、不分句、不受群冷却限制）。</param>
public readonly record struct AgentHooks(
    Action<string> Log,
    Func<long> SelfId,
    Func<long, bool> IsOfficialUserAllowed,
    Func<BotConversation, string, Task> SendPlainAsync);
