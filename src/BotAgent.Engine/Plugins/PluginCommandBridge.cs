using System.Globalization;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Plugins;
using BotAgent.Domain.Qq;
using BotAgent.Engine.Runtime;
using BotAgent.Services.OneBot;
using BotAgent.Services.Reply;

namespace BotAgent.Services.Plugins;

/// <summary>
/// Bridges plugin-declared <see cref="ICommandContribution"/> handlers into the deterministic
/// <see cref="InboundCommandDispatcher"/> pipeline with per-plugin exception isolation.
/// </summary>
public sealed class PluginCommandBridge(
    PluginManager plugins,
    Action<InboundChatMessage, string>? sendReply = null,
    Action<string>? log = null) : IInboundCommandHandler
{
    private readonly PluginManager _plugins = plugins ?? throw new ArgumentNullException(nameof(plugins));

    public int Priority => 250;
    public InboundCommandStage Stage => InboundCommandStage.PreConversation;
    public bool RequiresAllowCommands => true;
    public bool IgnoreAsideOnly => true;

    internal static bool IsAllowedPluginPrefix(string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix)) return false;
        var trimmed = prefix.Trim();
        if (trimmed.Length < 2 || trimmed.Length > 32) return false;
        if (trimmed.StartsWith("//", StringComparison.Ordinal)) return false;
        if (trimmed[0] is not ('/' or '!' or '#')) return false;
        return !trimmed.Any(char.IsWhiteSpace);
    }

    public bool IsReserved(InboundChatMessage message, string strippedText)
    {
        if (string.IsNullOrWhiteSpace(strippedText)) return false;
        foreach (var (_, contribution, descriptor) in CollectCommands())
        {
            _ = contribution;
            if (descriptor.Reserved
                && InboundCommandDispatcher.MatchesReservedPrefix(strippedText, descriptor.Prefix))
                return true;
        }
        return false;
    }

    public bool TryHandle(InboundCommandContext context)
    {
        if (string.IsNullOrWhiteSpace(context.StrippedText)) return false;
        var msg = context.Message;
        CommandInvocation? invocation = null;

        foreach (var (pluginId, contribution, descriptor) in CollectCommands())
        {
            if (descriptor.RequiresAllowCommands && !msg.AllowsCommands) continue;
            if (descriptor.IgnoreAsideOnly && context.AsideOnly) continue;
            if (!InboundCommandDispatcher.MatchesReservedPrefix(context.StrippedText, descriptor.Prefix)) continue;
            invocation ??= BuildInvocation(context);

            try
            {
                var result = contribution.TryExecute(invocation);
                if (!result.Handled) continue;
                if (!string.IsNullOrWhiteSpace(result.ReplyText))
                    sendReply?.Invoke(msg, result.ReplyText.Trim());
                return true;
            }
            catch (Exception error)
            {
                log?.Invoke($"[SPI2] command error plugin={pluginId} prefix={descriptor.Prefix}: {error.Message}");
            }
        }

        return false;
    }

    private List<(string PluginId, ICommandContribution Contribution, CommandDescriptor Descriptor)> CollectCommands()
    {
        var items = new List<(string PluginId, ICommandContribution Contribution, CommandDescriptor Descriptor)>();
        foreach (var (pluginId, contribution) in _plugins.GetNamedContributions<ICommandContribution>())
        {
            try
            {
                var descriptors = contribution.DescribeCommands();
                if (descriptors is null) continue;
                foreach (var descriptor in descriptors)
                {
                    if (descriptor is null || !IsAllowedPluginPrefix(descriptor.Prefix)) continue;
                    items.Add((pluginId, contribution, descriptor with { Prefix = descriptor.Prefix!.Trim() }));
                }
            }
            catch (Exception error)
            {
                log?.Invoke($"[SPI2] describe commands failed plugin={pluginId}: {error.Message}");
            }
        }

        return items
            .OrderBy(x => x.Descriptor.Priority)
            .ThenBy(x => x.PluginId, StringComparer.Ordinal)
            .ThenBy(x => x.Descriptor.Prefix, StringComparer.Ordinal)
            .ToList();
    }

    private static CommandInvocation BuildInvocation(InboundCommandContext context)
    {
        var msg = context.Message;
        var conversationKey = msg.Envelope is { } env
            ? ConversationIdCodec.Encode(env.Message.Ref.Conversation)
            : Channels.Key(msg.Channel, msg.IsGroup, msg.IsGroup ? msg.GroupId : msg.UserId);
        var isAdmin = string.Equals(msg.SenderRole, "owner", StringComparison.OrdinalIgnoreCase)
            || string.Equals(msg.SenderRole, "admin", StringComparison.OrdinalIgnoreCase);

        return new CommandInvocation(
            ConversationKey: conversationKey,
            Platform: Channels.Tag(msg.Channel),
            SenderId: msg.UserId.ToString(CultureInfo.InvariantCulture),
            SenderName: msg.SenderName,
            RawText: context.StrippedText,
            StrippedText: context.StrippedText,
            AsideOnly: context.AsideOnly,
            AllowsCommands: msg.AllowsCommands,
            IsGroup: msg.IsGroup,
            IsAdmin: isAdmin,
            Timestamp: msg.Time != default ? msg.Time : EngineClock.Now);
    }
}
