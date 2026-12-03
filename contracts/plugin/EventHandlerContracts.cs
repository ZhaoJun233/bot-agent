namespace BotAgent.Domain.Plugins;

/// <summary>Least-privilege event permission constants controlling redaction in <see cref="PluginEventView"/>.</summary>
public static class PluginEventPermissions
{
    public const string Metadata = "events.metadata";
    public const string MessageText = "events.message-text";
}

/// <summary>Typed platform event kinds observable by plugins via <see cref="IEventHandlerContribution"/>.</summary>
public enum PluginEventKind
{
    MessageReceived = 0,
    PokeNotice = 1,
    MessageRecalledNotice = 2,
    FileUploadedNotice = 3,
    MemberChangedNotice = 4,
    Interaction = 5,
    ConnectionState = 6,
}

/// <summary>Declarative subscription filter and ordering priority for an event handler contribution.</summary>
public sealed record PluginEventSubscription(PluginEventKind[] Kinds, int Priority = 100);

/// <summary>
/// Scoped, Fail-Closed event projection: <see cref="MessageText"/> is null unless the plugin
/// holds an explicit host-authorized permission grant.
/// </summary>
public sealed record PluginEventView(
    PluginEventKind Kind,
    string Platform,
    string AccountId,
    string ConversationKey,
    string? SenderId,
    string? TargetId,
    string? MessageId,
    string? MessageText,
    bool IsGroup,
    bool MentionedBot,
    DateTimeOffset Timestamp);

/// <summary>Structured outcome emitted by <see cref="IEventHandlerContribution.Handle"/>.</summary>
public sealed record PluginEventOutcome(
    bool Handled,
    string? ReplyText = null,
    bool SuppressDefaultReply = false,
    string? AuditCode = null);

/// <summary>SPI 2.0 first-class contribution for deterministic platform event reactions.</summary>
public interface IEventHandlerContribution : IPluginContribution
{
    PluginEventSubscription DescribeSubscription();
    PluginEventOutcome Handle(PluginEventView ev);
}
