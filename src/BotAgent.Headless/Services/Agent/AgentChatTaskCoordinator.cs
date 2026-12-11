using System.Collections.Concurrent;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Permissions;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Qq;
using BotAgent.Engine.Runtime;
using BotAgent.Services.Conversations;
using BotAgent.Services.Memory;
using BotAgent.Services.OneBot;
using BotAgent.Services.Platforms;
using BotAgent.Services.Qq;
using BotAgent.Services.Reply;

namespace BotAgent.Services.Agent;

/// <summary>聊天侧 agent 任务入队、执行闭环、进度与收尾回写协调器。</summary>
internal sealed class AgentChatTaskCoordinator
{
    private readonly SettingsBox _box;
    private readonly IChatChannelSource _source;
    private readonly IModelClient _brain;
    private readonly ConversationRegistry _registry;
    private readonly IAgentSessionStore _agentSessions;
    private readonly IUnifiedMemory? _unifiedMemory;
    private readonly ServerAgentRunner? _serverAgent;
    private readonly IAgentImageStore _images;
    private readonly AgentHooks _hooks;
    private readonly IQqActions? _actionGateway;
    private readonly PlatformPolicyResolver? _platformPolicies;
    private readonly Func<string, bool>? _pluginAllows;
    private readonly ChatTaskRuntimeBridge _chatBridge;
    private readonly AgentCommandAccessPolicy _policy;
    private readonly AgentSessionCommandHandler _sessions;
    private readonly ConcurrentDictionary<string, bool> _serverAgentBusy;
    private readonly ConcurrentDictionary<string, (AgentTask Task, CancellationTokenSource Cts)> _serverAgentCurrent;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _agentProgressAt = new();

    private AgentTaskRuntime? _taskRuntime;
    private Func<AgentTaskRequest, AgentTaskRequest>? _prepareTask;
    private Func<HashSet<string>>? _configuredApprovers;

    public AgentChatTaskCoordinator(
        SettingsBox box, IChatChannelSource source, IModelClient brain, ConversationRegistry registry,
        IAgentSessionStore agentSessions, IUnifiedMemory? unifiedMemory, ServerAgentRunner? serverAgent,
        IAgentImageStore images, AgentHooks hooks, IQqActions? actionGateway,
        PlatformPolicyResolver? platformPolicies, Func<string, bool>? pluginAllows,
        ChatTaskRuntimeBridge chatBridge, AgentCommandAccessPolicy policy, AgentSessionCommandHandler sessions,
        ConcurrentDictionary<string, bool> serverAgentBusy,
        ConcurrentDictionary<string, (AgentTask Task, CancellationTokenSource Cts)> serverAgentCurrent)
    {
        _box = box; _source = source; _brain = brain; _registry = registry;
        _agentSessions = agentSessions; _unifiedMemory = unifiedMemory; _serverAgent = serverAgent;
        _images = images; _hooks = hooks; _actionGateway = actionGateway;
        _platformPolicies = platformPolicies; _pluginAllows = pluginAllows;
        _chatBridge = chatBridge; _policy = policy; _sessions = sessions;
        _serverAgentBusy = serverAgentBusy; _serverAgentCurrent = serverAgentCurrent;
    }

    private AppSettings Settings => _box.Current;
    public AgentTaskRuntime? TaskRuntime => _taskRuntime;
    public Func<HashSet<string>>? ConfiguredApprovers => _configuredApprovers;

    public void BindTaskRuntime(AgentTaskRuntime runtime, Func<AgentTaskRequest, AgentTaskRequest> prepareTask,
        IAccessRoleResolver? accessRoles = null, Func<HashSet<string>>? configuredApprovers = null)
    {
        if (_taskRuntime is not null) _taskRuntime.Changed -= OnTaskRuntimeChanged;
        _taskRuntime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _prepareTask = prepareTask ?? throw new ArgumentNullException(nameof(prepareTask));
        if (accessRoles is not null) _policy.BindAccessRoles(accessRoles);
        _configuredApprovers = configuredApprovers ?? _configuredApprovers;
        _taskRuntime.Changed += OnTaskRuntimeChanged;
    }

    public string[] BuildGeneralAssistantToolScope(string sourceKey)
    {
        var list = new List<string> { "fetch" };
        if (_serverAgent is not null)
        {
            list.AddRange(_serverAgent.GetTaskReadOnlyMcpToolNames());
            list.AddRange(_serverAgent.GetSameScopeReadPluginToolIds(sourceKey));
        }
        list.Add("__general_assistant_only__");
        return list.Distinct(StringComparer.Ordinal).ToArray();
    }

    public int CancelRunning(string sourceKey)
    {
        if (!_serverAgentCurrent.TryGetValue(sourceKey, out var running)) return 0;

        running.Task.CancelRequested = true;
        _taskRuntime?.Cancel(running.Task.Id);
        try { running.Cts.Cancel(); }
        catch (ObjectDisposedException) { }
        return 1;
    }

    public async Task<string> BuildAgentImageNoteAsync(InboundChatMessage msg)
    {
        if (msg.ImageUrls is not { Count: > 0 } urls) return string.Empty;

        var dir = Path.Combine(AppPaths.DataDir, "agent-images");
        var lines = new List<string>();
        var count = 0;
        foreach (var url in urls.Take(3))
        {
            count++;
            string? saved = null;
            try
            {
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
                lines.Add($"        服务器留档: /data/agent-images/{saved}（宿主 /opt/botagent/data/agent-images/{saved}）");
        }

        _images.Prune(dir, TimeSpan.FromDays(3));
        _hooks.Log($"agent 任务带了 {count} 张图（已把直链/留档写进任务正文）");
        return "\n\n（这条消息带了 " + count + " 张图片：agent 侧看不到图本体，需要就自己取 ——\n" +
               string.Join("\n", lines) +
               "\n  直链带时效签名、会过期，要看得尽快；取回存成本地文件后当图片打开（本机 pi 可用 read 读图）；" +
               "服务器上的 agent 直接读留档路径。）";
    }

    public async Task RunOnServerWithRoleAsync(BotConversation conversation, InboundChatMessage msg, string payload,
        string? ack = null, bool natural = false, bool isOpsAuthorized = false)
    {
        if (MemoryUseScope.HasMemory) return;
        var convSettings = _policy.ResolveConversationSettings(conversation.SourceKey, PlatformSourceExecution.Current?.Context);
        if (convSettings?.EffectiveToolTier == ConversationToolTier.ChatOnly)
        {
            await _hooks.SendPlainAsync(conversation, "当前会话工具档位为纯聊天（ChatOnly），未开放后台代理任务。");
            return;
        }
        using var memoryTurn = UnifiedMemoryTurn.Begin(_unifiedMemory, msg.Envelope);
        _taskRuntime?.SweepApprovals(Clock.Now);
        var admission = ServerAgentAdmission.TryAcquire(conversation.SourceKey, _serverAgentBusy, _serverAgentCurrent);
        if (admission is null)
        {
            await _hooks.SendPlainAsync(conversation, natural
                ? "上一件事我还在弄，等我弄完再接这个～（想让我先停下就说一声“停一下”）"
                : "这个会话上一条 //指令还在跑，等它完事再发。");
            return;
        }

        AgentTask? task = null;
        var scheduled = false;
        try
        {
            var (wantsContinue, promptText) = AgentCommandAccessPolicy.StripContinuePrefix(payload);
            var useHistory = wantsContinue || Settings.AgentServerKeepContext;
            var serverSession = _agentSessions.EnsureCurrent(conversation.SourceKey, "server");
            var seededHistory = useHistory ? _agentSessions.History(conversation.SourceKey, serverSession.Id) : new List<(string, string)>();
            var requireGeneralMode = !isOpsAuthorized || convSettings?.EffectiveToolTier == ConversationToolTier.ReadOnlyTools;
            IReadOnlyList<string>? initialScope = requireGeneralMode ? BuildGeneralAssistantToolScope(conversation.SourceKey) : null;
            task = new AgentTask
            {
                Id = $"s{Clock.Now.ToUnixTimeMilliseconds()}-{Guid.NewGuid().ToString("N")[..6]}",
                SourceKey = conversation.SourceKey,
                SourceLease = PlatformSourceExecution.Current,
                Prompt = promptText,
                Session = string.Empty,
                SessionRef = serverSession,
                History = seededHistory,
                UseHistory = useHistory,
                QqHost = BuildQqHost(conversation, msg),
                Natural = natural,
                ToolScope = initialScope
            };
            admission.Bind(task);

            if (_taskRuntime is null)
            {
                task.RunId = _agentSessions.StartRun(conversation.SourceKey, serverSession.Id, promptText);
                _hooks.Log($"[会话] 内置 agent 本轮历史 {seededHistory.Count} 条，指令长度 {promptText.Length}");
                await _hooks.SendPlainAsync(conversation, natural
                    ? (string.IsNullOrWhiteSpace(ack) ? "好，我去弄一下～" : ack.Trim())
                    : $"收到，我在服务器上跑一下（会话「{_sessions.MaybeMask(serverSession.Name, conversation.SourceKey)}」）：{TextRules.Shorten(payload, 40)}");
                _ = Task.Run(() => RunAdmittedServerAsync(task, admission));
                scheduled = true;
                return;
            }

            scheduled = await SubmitRuntimeTaskAsync(
                conversation, msg, payload, ack, natural, admission, task, serverSession, promptText, seededHistory, initialScope);
        }
        catch (Exception ex)
        {
            if (!scheduled) task?.Fail("任务启动失败（" + ex.GetType().Name + "）");
            throw;
        }
        finally
        {
            if (!scheduled)
            {
                admission.Dispose();
                if (task?.RunId is { Length: > 0 }) OnAgentFinished(task);
            }
        }
    }

    private async Task<bool> SubmitRuntimeTaskAsync(
        BotConversation conversation, InboundChatMessage msg, string payload, string? ack, bool natural,
        ServerAgentAdmission admission, AgentTask task, AgentSession serverSession,
        string promptText, List<(string, string)> seededHistory, IReadOnlyList<string>? initialScope)
    {
        var timeoutSeconds = Math.Clamp(Settings.AgentTimeoutSeconds > 0 ? Settings.AgentTimeoutSeconds : 300, 10, 900);
        var runtimeReq = new AgentTaskRequest
        {
            Id = task.Id, SourceKey = conversation.SourceKey, SessionId = serverSession.Id,
            Prompt = promptText, Target = "server", Timeout = TimeSpan.FromSeconds(timeoutSeconds),
            CaptureResult = false, ToolScope = initialScope
        };
        if (_prepareTask is not null && _serverAgent is not null) await _serverAgent.EnsureMcpCatalogReadyAsync().ConfigureAwait(false);
        var prepared = _prepareTask is not null ? _prepareTask(runtimeReq) : runtimeReq;
        task.ToolScope = prepared.ToolScope;
        task.PythonToolLeases = prepared.PythonToolLeases;

        var entry = new ChatTaskRuntimeBridge.Entry(task, admission, conversation, msg.Envelope, msg.IsGroup);
        if (!_chatBridge.TryRegister(entry))
        {
            await _hooks.SendPlainAsync(conversation, "当前后台任务繁忙，请稍后再试。");
            return false;
        }

        task.RunId = _agentSessions.StartRun(conversation.SourceKey, serverSession.Id, promptText);
        var submit = _taskRuntime!.Submit(prepared);
        if (!submit.Accepted || submit.Task is null)
        {
            _chatBridge.TryRemoveExact(task.Id, entry);
            entry.TryAbortBeforeStart();
            task.Fail("未受理（" + submit.Rejection + "）");
            await _hooks.SendPlainAsync(conversation, $"当前后台任务繁忙（{submit.Rejection}），请稍后再试。");
            return false;
        }

        try
        {
            _hooks.Log($"[会话] 内置 agent 本轮历史 {seededHistory.Count} 条，指令长度 {promptText.Length}");
            if (submit.Task.State == AgentTaskState.WaitingApproval && submit.Task.ApprovalRequestId is { Length: > 0 } reqId)
            {
                entry.WasWaitingApproval = true;
                _chatBridge.TryRegisterApproval(entry, reqId, new(task.Id, conversation.SourceKey, task.SourceLease, msg.IsGroup));
                var allowGroupAdmins = msg.IsGroup && !Channels.IsOfficial(msg.Channel);
                var toolLabel = submit.Task.ApprovalToolId ?? "task";
                var announcement = $"【需要确认】后台任务（工具 {toolLabel}）｜编号 {reqId}"
                    + $"（{(allowGroupAdmins ? "群主/管理员" : "配置名单中的审批人")}回复「同意 {reqId}」或「拒绝 {reqId}」；"
                    + $"{ApprovalFlow.TtlSeconds} 秒内有效，过期作废，只能批一次）";
                using (ApprovalOutboundScope.EnterSystemAnnouncement())
                    await _hooks.SendPlainAsync(conversation, announcement);
            }
            else
            {
                await _hooks.SendPlainAsync(conversation, natural
                    ? (string.IsNullOrWhiteSpace(ack) ? "好，我去弄一下～" : ack.Trim())
                    : $"收到，我在服务器上跑一下（会话「{_sessions.MaybeMask(serverSession.Name, conversation.SourceKey)}」）：{TextRules.Shorten(payload, 40)}");
            }
        }
        catch
        {
            if (entry.WasWaitingApproval) _taskRuntime.Cancel(task.Id);
            throw;
        }
        finally { entry.AckGate.TrySetResult(); }

        return true;
    }

    public async Task<AgentTaskExecution> ExecuteChatTaskAsync(AgentTaskRequest request, CancellationToken ct)
    {
        if (!_chatBridge.TryGet(request.Id, out var entry)) throw new InvalidOperationException("chat_task_bridge_missing");
        if (!entry.TryEnterExecutor()) throw new OperationCanceledException(ct);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, entry.Admission.Token);
        try
        {
            await entry.AckGate.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            using var turnScope = TurnExecutionContext.Enter(new TurnExecutionContext(
                SourceLease: entry.Task.SourceLease, InboundEnvelope: entry.MemoryEnvelope, CancellationToken: linked.Token));
            using var memoryTurn = UnifiedMemoryTurn.Begin(_unifiedMemory, entry.MemoryEnvelope);
            try { await (_serverAgent ?? throw new InvalidOperationException("server_agent_missing")).RunAsync(entry.Task, linked.Token).ConfigureAwait(false); }
            finally { if (MemoryUseScope.HasMemory) entry.Task.MemoryDerived = true; }
        }
        catch (OperationCanceledException)
        {
            entry.Task.CancelRequested = true;
            entry.Task.Fail("已取消");
        }
        catch (Exception ex) { entry.Task.Fail("任务执行失败（" + ex.GetType().Name + "）"); }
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
            Ok = entry.Task.Ok, Text = null, DurationMs = entry.Task.DurationMs,
            ToolCalls = entry.Task.ToolCalls, CancelRequested = entry.Task.CancelRequested || ct.IsCancellationRequested
        };
    }

    public async void OnAgentProgress(AgentTask task)
    {
        using var sourceScope = PlatformSourceExecution.Enter(task.SourceLease);
        if (_source is ChannelRouter && (task.SourceLease is null || !task.SourceLease.IsCurrent)) return;
        try
        {
            var every = Math.Clamp(Settings.AgentProgressSeconds, 0, 3600);
            if (every <= 0 || !ConversationsByKey(task.SourceKey, out var conversation)) return;

            var now = Clock.Now;
            if (_agentProgressAt.TryGetValue(task.SourceKey, out var last) && now - last < TimeSpan.FromSeconds(every)) return;

            _agentProgressAt[task.SourceKey] = now;
            var elapsed = now - task.StartedAt;
            var note = string.IsNullOrWhiteSpace(task.LastNote) ? string.Empty : $"（{_sessions.MaybeMask(task.LastNote, task.SourceKey)}）";
            await _hooks.SendPlainAsync(conversation, $"⏳ 还在服务器上跑…已 {elapsed.TotalSeconds:F0} 秒{note}");
        }
        catch (Exception ex) { _hooks.Log("agent 进度回话失败: " + ex.Message); }
    }

    public IQqActionHost? BuildQqHost(BotConversation conversation, InboundChatMessage msg)
    {
        var lease = PlatformSourceExecution.Current;
        var (isGroup, targetId) = conversation.Target;
        if (lease?.Context.PlatformId == PlatformId.QqOfficial)
            return new OfficialSessionQqActionHost(lease, isGroup, targetId, _platformPolicies, _pluginAllows);
        var gateway = _actionGateway ?? _source as IQqActions;
        var actions = lease?.Source as IQqActions ?? (_source is ChannelRouter ? null : gateway);
        if (actions is null || lease is { IsCurrent: false }) return null;
        return new SessionQqActionHost(actions, isGroup, targetId, msg.UserId, msg.MessageId, _hooks.SelfId(), _platformPolicies,
            Channels.ChannelOf(conversation.SourceKey), _pluginAllows);
    }

    private void OnTaskRuntimeChanged(AgentTaskSnapshot snapshot)
    {
        if (!AgentTaskTransitions.IsTerminal(snapshot.State)) return;
        if (!_chatBridge.TryGet(snapshot.Id, out var entry) || !entry.TryAbortBeforeStart()) return;

        _chatBridge.TryRemove(snapshot.Id, out _);
        entry.AckGate.TrySetResult();
        var isTimeout = snapshot.State == AgentTaskState.TimedOut;
        entry.Task.CancelRequested = !isTimeout && snapshot.ErrorCode is not ("approval_expired" or "approval_rejected");
        entry.Task.Fail(snapshot.ErrorCode switch
        {
            "approval_expired" => "审批超时未处理，任务已取消",
            "approval_rejected" => "审批已拒绝，任务未执行",
            _ when isTimeout => "任务执行超时，已取消",
            _ => "已取消"
        });
        entry.Admission.Dispose();
        OnAgentFinished(entry.Task);
    }

    private async Task RunAdmittedServerAsync(AgentTask task, ServerAgentAdmission admission)
    {
        try
        {
            using var sourceScope = PlatformSourceExecution.Enter(task.SourceLease);
            await (_serverAgent ?? throw new InvalidOperationException("server_agent_missing")).RunAsync(task, admission.Token);
        }
        catch (OperationCanceledException) { task.Fail("已取消"); }
        catch (Exception ex) { task.Fail("任务执行失败（" + ex.GetType().Name + "）"); }
        finally { admission.Dispose(); OnAgentFinished(task); }
    }

    private async void OnAgentFinished(AgentTask task)
    {
        using var sourceScope = PlatformSourceExecution.Enter(task.SourceLease);
        var memoryDerived = task.MemoryDerived || MemoryUseScope.HasMemory;
        try
        {
            if (!memoryDerived && task.Conversation is { Count: > 0 } && task.SessionRef is { } session && session.Backend == "server")
            {
                _agentSessions.AppendTurn(task.SourceKey, session.Id, task.Conversation);
                var saved = _agentSessions.History(task.SourceKey, session.Id);
                _hooks.Log($"[会话] 「{session.Name}」记下本轮对话（共 {saved.Count} 条 / {saved.Sum(x => x.Text.Length)} 字）——下一句接着聊");
            }

            if (task.SessionRef is { } runSession && task.RunId is { Length: > 0 } runId)
            {
                _agentSessions.FinishRun(task.SourceKey, runSession.Id, runId, task.Ok, task.DurationMs,
                    task.ToolCalls, memoryDerived
                        ? "受控记忆任务：不持久化模型派生上下文。"
                        : task.Ok ? (task.Text ?? string.Empty) : (task.Error ?? "失败"));
            }

            if (_source is ChannelRouter && (task.SourceLease is null || !task.SourceLease.IsCurrent)) return;
            if (!ConversationsByKey(task.SourceKey, out var conversation)) return;

            var seconds = task.DurationMs > 0 ? task.DurationMs / 1000.0 : (Clock.Now - task.StartedAt).TotalSeconds;
            if (task.Ok)
            {
                _hooks.Log(memoryDerived
                    ? $"agent 完成（{seconds:F0}s，{task.ToolCalls} 次工具调用；受控记忆结果不记正文）"
                    : $"agent 完成（{seconds:F0}s，{task.ToolCalls} 次工具调用）: {TextRules.Shorten(task.Text ?? string.Empty, 80)}");
                await _hooks.SendPlainAsync(conversation, _sessions.MaybeMask(task.Text ?? string.Empty, task.SourceKey));
            }
            else
            {
                _hooks.Log(memoryDerived ? $"agent 失败（{seconds:F0}s；受控记忆错误不记正文）" : $"agent 失败（{seconds:F0}s）: {task.Error}");
                await _hooks.SendPlainAsync(conversation, $"❌ 服务器上跑失败了（{seconds:F0}s）：{TextRules.Shorten(task.Error ?? "未知错误", 300)}");
            }

            if (!memoryDerived) await _sessions.SummarizeSessionTitleAsync(task);
        }
        catch (Exception ex) { _hooks.Log("agent 结果回话失败: " + (memoryDerived ? ex.GetType().Name : ex.Message)); }
    }

    private bool ConversationsByKey(string sourceKey, out BotConversation conversation)
    {
        conversation = _registry.Find(sourceKey)!;
        return conversation is not null;
    }
}
