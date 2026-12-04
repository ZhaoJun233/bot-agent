namespace BotAgent.Domain.Agent;

/// <summary>Q8 locked retention quotas and bloat-prevention limits for persistent Agent SQLite tables.</summary>
public static class AgentRetentionPolicy
{
    public const int MaxToolOutputBytes = 32_768;
    public const int AttemptRetentionDays = 14;
    public const int MaxAttemptsPerSession = 500;
    public const int ChatRolloutRetentionDays = 30;
    public const int MaxChatRolloutEntries = 2000;
    public const long WorkspaceSoftLimitBytes = 256L * 1024 * 1024;
    public const int MaxRolloutPageLimit = 200;

    public static bool IsWorkspaceSoftLimitExceeded(long workspaceTotalBytes)
        => workspaceTotalBytes >= WorkspaceSoftLimitBytes;
}
