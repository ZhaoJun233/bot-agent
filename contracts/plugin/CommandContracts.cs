namespace BotAgent.Domain.Plugins;

/// <summary>Declarative metadata for a deterministic command handled without LLM involvement.</summary>
public sealed record CommandDescriptor(
    string Prefix,
    int Priority = 100,
    bool RequiresAllowCommands = true,
    bool IgnoreAsideOnly = false,
    bool Reserved = true,
    string? Summary = null);

/// <summary>Credential-free inbound command context passed across the plugin boundary.</summary>
public sealed record CommandInvocation(
    string ConversationKey,
    string Platform,
    string SenderId,
    string SenderName,
    string RawText,
    string StrippedText,
    bool AsideOnly,
    bool AllowsCommands,
    bool IsGroup,
    bool IsAdmin,
    DateTimeOffset Timestamp);

/// <summary>Deterministic command outcome; <see cref="Handled"/> true stops further command dispatch.</summary>
public sealed record CommandDispatchResult(
    bool Handled,
    string? ReplyText = null,
    string? AuditCode = null);

/// <summary>
/// SPI 2.0 first-class contribution allowing any plugin to handle deterministic prefix commands
/// ahead of LLM reply generation.
/// </summary>
public interface ICommandContribution : IPluginContribution
{
    CommandDescriptor[] DescribeCommands();
    CommandDispatchResult TryExecute(CommandInvocation invocation);
}
