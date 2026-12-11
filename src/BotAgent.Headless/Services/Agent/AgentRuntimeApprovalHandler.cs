using System.Globalization;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Permissions;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Qq;
using BotAgent.Engine.Runtime;
using BotAgent.Services.Conversations;
using BotAgent.Services.OneBot;
using BotAgent.Services.Qq;

namespace BotAgent.Services.Agent;

/// <summary>
/// 聊天侧后台任务审批流（仅服务通过 <see cref="ChatTaskRuntimeBridge" /> 受理的任务）。
/// </summary>
internal sealed class AgentRuntimeApprovalHandler
{
    private readonly SettingsBox _box;
    private readonly ConversationRegistry _registry;
    private readonly AgentHooks _hooks;
    private readonly ChatTaskRuntimeBridge _chatBridge;
    private readonly Func<AgentTaskRuntime?> _getTaskRuntime;
    private readonly Func<IAccessRoleResolver?> _getAccessRoles;
    private readonly Func<Func<HashSet<string>>?> _getConfiguredApprovers;

    public AgentRuntimeApprovalHandler(
        SettingsBox box,
        ConversationRegistry registry,
        AgentHooks hooks,
        ChatTaskRuntimeBridge chatBridge,
        Func<AgentTaskRuntime?> getTaskRuntime,
        Func<IAccessRoleResolver?> getAccessRoles,
        Func<Func<HashSet<string>>?> getConfiguredApprovers)
    {
        _box = box;
        _registry = registry;
        _hooks = hooks;
        _chatBridge = chatBridge;
        _getTaskRuntime = getTaskRuntime;
        _getAccessRoles = getAccessRoles;
        _getConfiguredApprovers = getConfiguredApprovers;
    }

    public bool HasPendingApprovalInConversation(InboundChatMessage msg)
    {
        if (_getTaskRuntime() is null) return false;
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

    public bool TryHandleApproval(InboundChatMessage msg, ApprovalCommand cmd)
    {
        var taskRuntime = _getTaskRuntime();
        if (taskRuntime is null) return false;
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
        var accessRoles = _getAccessRoles();
        WorkspaceRole explicitRole = default;
        var hasExplicit = accessRoles is not null
            && accessRoles.TryResolveExplicitRole(subject, origin.ConversationKey, out explicitRole);
        var role = hasExplicit
            ? explicitRole
            : (accessRoles?.ResolveRole(subject, origin.ConversationKey, null, isOfficialExplicitPrivateAllowed: false)
                ?? WorkspaceRole.Member);
        var isExplicitGuest = hasExplicit && explicitRole == WorkspaceRole.Guest;
        var configured = _getConfiguredApprovers()?.Invoke() ?? ApprovalStore.NormalizeApprovers(_box.Current.ApprovalApprovers);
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
        var decision = taskRuntime.DecideApproval(cmd.RequestId, approve, Clock.Now);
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
}
