namespace BotAgent.Domain.Permissions;

/// <summary>
/// Tool permission categories determining Fail-Closed gating and approval eligibility.
/// High-risk categories (<see cref="OtherConversationRead"/>, <see cref="SettingsWrite"/>,
/// <see cref="FileOrShell"/>, <see cref="RemoteAgent"/>) are always denied to chat approvals.
/// </summary>
public enum ToolCategory
{
    /// <summary>Read current conversation context (subject to redaction and scope limits).</summary>
    ConversationRead = 0,

    /// <summary>Read-only public web access with SSRF protection and call budgets.</summary>
    WebRead = 1,

    /// <summary>Cross-conversation read: denied to chat and approvals.</summary>
    OtherConversationRead = 2,

    /// <summary>Emit extra outbound messages into the current conversation (voice, stickers, poke, music share).</summary>
    SendMessage = 3,

    /// <summary>Mutate host settings, persona, or whitelists: admin control plane only.</summary>
    SettingsWrite = 4,

    /// <summary>Filesystem or shell access: restricted to explicit server admin channels.</summary>
    FileOrShell = 5,

    /// <summary>Remote agent or bridge operations: restricted to explicit server allowlists.</summary>
    RemoteAgent = 6,

    /// <summary>Scoped knowledge-base writes (<c>kb.save</c> / <c>kb.forget</c>): requires explicit approval in chat.</summary>
    KnowledgeWrite = 7,

    /// <summary>Scoped reminder writes (<c>reminder.create</c> / <c>pause</c> / <c>delete</c>): requires explicit approval in chat.</summary>
    SchedulerWrite = 8,

    /// <summary>Scoped personal-todo writes (<c>todo.add</c> / <c>complete</c> / <c>delete</c>): requires explicit approval in chat.</summary>
    TodoWrite = 9,
}
