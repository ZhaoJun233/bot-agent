using BotAgent.Domain.Configuration;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Permissions;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Qq;
using BotAgent.Services.Conversations;
using BotAgent.Services.OneBot;
using BotAgent.Services.Platforms;
using BotAgent.Services.Plugins;
using BotAgent.Services.Qq;

namespace BotAgent.Services.Agent;

internal sealed record AgentRoute(
    string Backend,
    bool UseServer,
    bool ServerSwitch,
    string? DeviceName,
    bool RemovedTarget);

/// <summary>
/// <c>//</c> 与自然对话 agent 的准入、RBAC、路由与命令文本解析策略。
/// </summary>
internal sealed class AgentCommandAccessPolicy
{
    private static readonly string[] NaturalPrefixes = ["帮我", "麻烦", "请", "把"];
    private static readonly string[] NaturalSuffixes = ["任务", "一下", "吧", "呢", "了", "下"];

    private readonly SettingsBox _box;
    private readonly AgentHooks _hooks;
    private readonly PlatformPolicyResolver? _platformPolicies;
    private readonly PluginManager? _plugins;
    private readonly bool _hasServerAgent;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _agentDeniedAt = new();

    private HashSet<long> _agentUsers = new();
    private bool _agentAllowAll;
    private IAccessRoleResolver? _accessRoles;

    public AgentCommandAccessPolicy(
        SettingsBox box,
        AgentHooks hooks,
        PlatformPolicyResolver? platformPolicies,
        PluginManager? plugins,
        bool hasServerAgent)
    {
        _box = box;
        _hooks = hooks;
        _platformPolicies = platformPolicies;
        _plugins = plugins;
        _hasServerAgent = hasServerAgent;
    }

    private AppSettings Settings => _box.Current;

    public IAccessRoleResolver? AccessRoles => _accessRoles;

    public void BindAccessRoles(IAccessRoleResolver accessRoles)
        => _accessRoles = accessRoles ?? throw new ArgumentNullException(nameof(accessRoles));

    public void RebuildAgentUsers()
    {
        var set = new HashSet<long>();
        foreach (var piece in (Settings.AgentAllowedUsers ?? string.Empty)
                     .Split(new[] { ',', '，', ';', '；', ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (long.TryParse(piece.Trim(), out var qq))
            {
                set.Add(qq);
            }
        }

        _agentUsers = set;
        _agentAllowAll = (Settings.AgentAllowedUsers ?? string.Empty)
            .Split(new[] { ',', '，', ';', '；', ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
            .Any(p => p.Trim() == "*");
    }

    public bool EvaluateAgentAdmission(string channel, bool isOwner, bool isAllowedUser, bool isWebSession)
    {
        if (_plugins is null) return isAllowedUser || isWebSession;
        var runtime = _plugins.TryGetContribution<IAgentRuntimeContribution>("system.agent", out var candidate)
            ? candidate
            : null;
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

    public EffectiveConversationSettings? ResolveConversationSettings(string sourceKey, PlatformContext? context = null)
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
        return ConversationProfileResolver.Resolve(Settings, policy, sourceKey);
    }

    public (WorkspaceRole Role, bool IsExplicitRbac) ResolveSubjectRoleWithSource(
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
            var role = _accessRoles.ResolveRole(subject, conversationKey, Settings.AgentAllowedUsers, officialExplicit);
            return (role, false);
        }

        var legacyAllowed = _agentAllowAll || (_agentUsers.Count > 0 && _agentUsers.Contains(numericUserId)) || officialExplicit;
        return (legacyAllowed ? WorkspaceRole.TrustedMember : WorkspaceRole.Member, false);
    }

    public async Task<bool> AllowAgentCommandAsync(BotConversation conversation, InboundChatMessage msg, string payload)
    {
        var who = msg.UserId > 0 ? msg.UserId.ToString() : (msg.Envelope?.Message.Sender.NativeUserId ?? "unknown");
        var subject = InboundSubjectIdentity.Resolve(msg, PlatformSourceExecution.Current?.Context);
        var (role, _) = ResolveSubjectRoleWithSource(subject, conversation.SourceKey, msg.UserId, msg.Channel);
        var allowed = EvaluateAgentAdmission(
            "qq",
            isOwner: role == WorkspaceRole.BotOwner,
            isAllowedUser: role >= WorkspaceRole.TrustedMember,
            isWebSession: false);
        if (!allowed)
        {
            var maskedWho = AgentMask.Shorten(who);
            _hooks.Log(Channels.IsOfficial(msg.Channel)
                ? $"agent 命令被拒（{maskedWho} 无权限；官方通道需加进「官方白名单·私聊」或配置 RBAC）：长度 {payload.Length}"
                : $"agent 命令被拒（{maskedWho} 无权限）：长度 {payload.Length}");
            if (ShouldReplyDenied(conversation.SourceKey))
            {
                await _hooks.SendPlainAsync(conversation, "这个功能只给白名单用户用～");
            }

            return false;
        }

        return true;
    }

    public bool CanRunNatural(BotConversation conversation, ChatMessage trigger, PlatformInboundEnvelope? envelope = null)
    {
        var s = Settings;
        if (!s.EnableNaturalAgent || !s.EnableAgentBridge || !s.EnableServerAgent || !_hasServerAgent)
        {
            return false;
        }

        if (trigger.SenderId is not long senderId)
        {
            return false;
        }

        var context = envelope?.Origin.Driver is { } drv
            ? new PlatformContext(drv.PlatformId, drv.AccountScope, drv.InstanceId ?? string.Empty)
            : PlatformSourceExecution.Current?.Context;
        var convSettings = ResolveConversationSettings(conversation.SourceKey, context);
        if (convSettings is { AllowsNaturalAgent: false })
        {
            return false;
        }

        var subject = ResolveInboundSubject(conversation.SourceKey, senderId, envelope, context);
        var (role, _) = ResolveSubjectRoleWithSource(subject, conversation.SourceKey, senderId, Channels.ChannelOf(conversation.SourceKey));
        var normalizedPlatform = PlatformId.Normalize(Channels.ChannelOf(conversation.SourceKey));
        return EvaluateAgentAdmission(
            normalizedPlatform,
            isOwner: role == WorkspaceRole.BotOwner,
            isAllowedUser: role >= WorkspaceRole.TrustedMember,
            isWebSession: false);
    }

    public static SubjectIdentity ResolveInboundSubject(
        string sourceKey, long senderId, PlatformInboundEnvelope? envelope, PlatformContext? context)
        => envelope is not null
            ? new SubjectIdentity(
                PlatformId.Normalize(envelope.Origin.Driver.PlatformId),
                envelope.Origin.Driver.AccountScope,
                envelope.Origin.Driver.InstanceId ?? string.Empty,
                envelope.Message.Sender.NativeUserId,
                senderId > 0 ? senderId : null)
            : InboundSubjectIdentity.ResolveFromChannel(Channels.ChannelOf(sourceKey), senderId, null, context);

    public AgentRoute ResolveRoute(string want, string? named)
    {
        var serverSwitch = Settings.EnableServerAgent;
        var removed = named is not null
            || want.Equals("host", StringComparison.OrdinalIgnoreCase)
            || want.Equals("外部", StringComparison.OrdinalIgnoreCase)
            || (want.Length > 0
                && !want.Equals("auto", StringComparison.OrdinalIgnoreCase)
                && !want.Equals("server", StringComparison.OrdinalIgnoreCase)
                && !want.Equals("服务器", StringComparison.OrdinalIgnoreCase));
        var useServer = !removed && serverSwitch && _hasServerAgent;
        return new(useServer ? "server" : "none", useServer, serverSwitch, named, removed);
    }

    public bool TryParseAgentCommand(string rawText, out string payload)
    {
        payload = string.Empty;
        if (!Settings.EnableAgentBridge)
        {
            return false;
        }

        var prefix = string.IsNullOrWhiteSpace(Settings.AgentPrefix) ? "//" : Settings.AgentPrefix.Trim();
        var text = (rawText ?? string.Empty).TrimStart();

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

    public static (string Target, string Payload) StripTargetPrefix(string payload)
    {
        var text = payload.TrimStart();
        if (!text.StartsWith('@'))
        {
            return (string.Empty, payload);
        }

        var space = text.IndexOf(' ');
        if (space <= 1)
        {
            return (string.Empty, payload);
        }

        var head = text[1..space].Trim();
        if (head.Length == 0 || head.Length > 32)
        {
            return (string.Empty, payload);
        }

        return (head, text[(space + 1)..].TrimStart());
    }

    public static (bool Continue, string Prompt) StripContinuePrefix(string payload)
    {
        var text = (payload ?? string.Empty).TrimStart();
        foreach (var prefix in new[] { "接着", "继续", "继承" })
        {
            if (!text.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var rest = text[prefix.Length..].TrimStart(' ', '：', ':', '，', ',', '。', '、');
            return (true, rest.Length == 0 ? "接着上文继续（上一件事接着做或接着说）" : rest);
        }

        return (false, payload ?? string.Empty);
    }

    public static string? NaturalSubCommand(string payload)
    {
        var s = payload.Trim().TrimEnd('。', '！', '!', '？', '?', '.', '~', '～', ' ').ToLowerInvariant();
        for (var changed = true; changed;)
        {
            if (CanonicalNaturalSubCommand(s) is { } hit)
            {
                return hit;
            }

            changed = false;
            foreach (var p in NaturalPrefixes)
            {
                if (s.Length > p.Length && s.StartsWith(p, StringComparison.Ordinal))
                {
                    s = s[p.Length..].TrimStart();
                    changed = true;
                }
            }

            foreach (var x in NaturalSuffixes)
            {
                if (s.Length > x.Length && s.EndsWith(x, StringComparison.Ordinal))
                {
                    s = s[..^x.Length].TrimEnd();
                    changed = true;
                }
            }
        }

        return CanonicalNaturalSubCommand(s);
    }

    private string ResolveDeclaredInstanceId(string platformId, string accountScope)
    {
        var declared = Settings.DeclaredPlatformDrivers;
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

    private static string? CanonicalNaturalSubCommand(string s) => s switch
    {
        "stop" or "cancel" or "停止" or "取消" or "中断" or "停下" or "停掉" => "stop",
        "status" or "状态" or "进度" => "status",
        _ => null,
    };
}
