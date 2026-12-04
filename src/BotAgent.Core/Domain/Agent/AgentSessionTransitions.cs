namespace BotAgent.Domain.Agent;

/// <summary>Explicit lifecycle state machine for persistent Agent sessions (Active &lt;-&gt; Archived -&gt; Deleted).</summary>
public static class AgentSessionTransitions
{
    public static bool CanTransition(AgentSessionStatus from, AgentSessionStatus to) => (from, to) switch
    {
        (AgentSessionStatus.Active, AgentSessionStatus.Archived) => true,
        (AgentSessionStatus.Active, AgentSessionStatus.Deleted) => true,
        (AgentSessionStatus.Archived, AgentSessionStatus.Active) => true,
        (AgentSessionStatus.Archived, AgentSessionStatus.Deleted) => true,
        _ => false,
    };

    public static void RequireTransition(AgentSessionStatus from, AgentSessionStatus to)
    {
        if (!CanTransition(from, to))
            throw new InvalidOperationException($"invalid_session_transition:{from}->{to}");
    }

    public static void EnsureCanAcceptWork(AgentSessionRecord session)
    {
        ArgumentNullException.ThrowIfNull(session);
        switch (session.Status)
        {
            case AgentSessionStatus.Active:
                return;
            case AgentSessionStatus.Archived:
                throw new InvalidOperationException("session_archived");
            case AgentSessionStatus.Deleted:
                throw new InvalidOperationException("session_deleted");
            default:
                throw new InvalidOperationException("invalid_session_status");
        }
    }
}
