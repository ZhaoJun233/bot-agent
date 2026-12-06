namespace BotAgent.Domain.Agent;

/// <summary>Strong-typed scope boundary isolating workspace:owner, chat_agent, and subagent sessions.</summary>
public enum AgentScopeKind
{
    WorkspaceOwner = 0,
    ChatAgent = 1,
    Subagent = 2,
}

public static class AgentScopeCodec
{
    public static string ToDbValue(AgentScopeKind kind) => kind switch
    {
        AgentScopeKind.WorkspaceOwner => "workspace_owner",
        AgentScopeKind.ChatAgent => "chat_agent",
        AgentScopeKind.Subagent => "subagent",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "unknown_scope_kind"),
    };

    public static AgentScopeKind ParseDbValue(string value) => value switch
    {
        "workspace_owner" => AgentScopeKind.WorkspaceOwner,
        "chat_agent" => AgentScopeKind.ChatAgent,
        "subagent" => AgentScopeKind.Subagent,
        _ => throw new InvalidOperationException("unknown_scope_kind"),
    };
}

public sealed record AgentAccessContext(
    AgentScopeKind CallerScopeKind,
    string CallerScopeKey,
    bool IsOwner,
    string? CallerSessionId = null);

/// <summary>Fail-Closed access boundary enforcing strict isolation between workspace:owner and chat_agent scopes.</summary>
public static class AgentScopeGuard
{
    public static void EnsureCanAccessSession(AgentAccessContext access, AgentSessionRecord target)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(target);

        if (access.CallerScopeKind == AgentScopeKind.Subagent)
        {
            if (target.ScopeKind == AgentScopeKind.Subagent
                && !string.IsNullOrWhiteSpace(access.CallerSessionId)
                && string.Equals(access.CallerSessionId, target.SessionId, StringComparison.Ordinal)
                && string.Equals(access.CallerScopeKey, target.ScopeKey, StringComparison.Ordinal))
            {
                return;
            }
            throw new UnauthorizedAccessException("cross_scope_access_denied");
        }

        if (target.ScopeKind == AgentScopeKind.ChatAgent && access.CallerScopeKind == AgentScopeKind.WorkspaceOwner)
            throw new UnauthorizedAccessException("workspace_cannot_access_chat_agent");

        if (target.ScopeKind == AgentScopeKind.WorkspaceOwner)
        {
            if (!access.IsOwner || access.CallerScopeKind != AgentScopeKind.WorkspaceOwner)
                throw new UnauthorizedAccessException("cross_scope_access_denied");
            return;
        }

        if (target.ScopeKind == AgentScopeKind.Subagent)
        {
            if (!access.IsOwner || !string.Equals(access.CallerScopeKey, target.ScopeKey, StringComparison.Ordinal))
                throw new UnauthorizedAccessException("cross_scope_access_denied");
            return;
        }

        if (!string.Equals(access.CallerScopeKey, target.ScopeKey, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("cross_scope_access_denied");
    }

    public static void EnsureCanListScope(AgentAccessContext access, AgentScopeKind kind, string scopeKey)
    {
        ArgumentNullException.ThrowIfNull(access);

        if (access.CallerScopeKind == AgentScopeKind.Subagent)
            throw new UnauthorizedAccessException("cross_scope_access_denied");

        if (kind == AgentScopeKind.ChatAgent && access.CallerScopeKind == AgentScopeKind.WorkspaceOwner)
            throw new UnauthorizedAccessException("workspace_cannot_access_chat_agent");

        if (kind == AgentScopeKind.WorkspaceOwner && (!access.IsOwner || access.CallerScopeKind != AgentScopeKind.WorkspaceOwner))
            throw new UnauthorizedAccessException("cross_scope_access_denied");

        if (kind != AgentScopeKind.WorkspaceOwner && !string.Equals(access.CallerScopeKey, scopeKey, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("cross_scope_access_denied");
    }

    public static void EnsureCanSearchRollout(AgentAccessContext access, AgentScopeKind queryScopeKind)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (queryScopeKind != AgentScopeKind.WorkspaceOwner
            || access.CallerScopeKind != AgentScopeKind.WorkspaceOwner
            || !access.IsOwner)
        {
            throw new UnauthorizedAccessException("rollout_search_scope_forbidden");
        }
    }
}
