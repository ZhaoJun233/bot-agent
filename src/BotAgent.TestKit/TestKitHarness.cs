using System.Text.Json.Nodes;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Plugins;
using BotAgent.Domain.Tools;
using BotAgent.Services.Tools;

namespace BotAgent.TestKit;

/// <summary>
/// Synthetic builders, SPI 2.0 in-memory harness helpers, and outbound <see cref="MessageSegment"/>
/// assertion DSL for plugin and host tests (uses placeholders only).
/// </summary>
public static class TestKitHarness
{
    public static ConversationId SyntheticGroup(
        string groupId = "10001",
        string platformId = PlatformId.Local,
        string accountScope = AccountScope.Default)
        => new(platformId, accountScope, ConversationKind.GroupChat, groupId);

    public static ConversationId SyntheticPrivate(
        string userId = "10002",
        string platformId = PlatformId.Local,
        string accountScope = AccountScope.Default)
        => new(platformId, accountScope, ConversationKind.PrivateChat, userId);

    public static ParticipantId SyntheticParticipant(
        string userId = "10002",
        string platformId = PlatformId.Local,
        string accountScope = AccountScope.Default)
        => new(platformId, accountScope, userId);

    public static InboundMessage SyntheticInboundMessage(
        ConversationId conversation,
        string text,
        DateTimeOffset timestamp,
        string senderId = "10002",
        string senderName = "群友A",
        string messageId = "m-1",
        bool isMentioned = false,
        bool allowsCommands = true,
        IReadOnlyList<MessageSegment>? segments = null)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        return new InboundMessage(
            new MessageRef(conversation, messageId),
            new ParticipantId(conversation.PlatformId, conversation.AccountScope, senderId),
            senderName,
            text,
            timestamp,
            IsMentioned: isMentioned)
        {
            AllowsCommands = allowsCommands,
            Segments = segments ?? [new TextSegment(text)]
        };
    }

    public static CommandInvocation SyntheticCommandInvocation(
        string strippedText,
        DateTimeOffset timestamp,
        string conversationKey = "group:10001",
        string platform = PlatformId.Local,
        string senderId = "10002",
        string senderName = "群友A",
        bool isGroup = true,
        bool isAdmin = false,
        bool asideOnly = false,
        bool allowsCommands = true)
        => new(
            ConversationKey: conversationKey,
            Platform: platform,
            SenderId: senderId,
            SenderName: senderName,
            RawText: strippedText,
            StrippedText: strippedText,
            AsideOnly: asideOnly,
            AllowsCommands: allowsCommands,
            IsGroup: isGroup,
            IsAdmin: isAdmin,
            Timestamp: timestamp);

    /// <summary>Invokes an SPI 2.0 <see cref="ICommandContribution"/> matching <paramref name="invocation"/>.</summary>
    public static CommandDispatchResult InvokeCommand(ICommandContribution contribution, CommandInvocation invocation)
    {
        ArgumentNullException.ThrowIfNull(contribution);
        ArgumentNullException.ThrowIfNull(invocation);
        var descriptors = contribution.DescribeCommands() ?? [];
        foreach (var descriptor in descriptors.OrderBy(d => d.Priority))
        {
            if (descriptor is null || string.IsNullOrWhiteSpace(descriptor.Prefix)) continue;
            if (descriptor.RequiresAllowCommands && !invocation.AllowsCommands) continue;
            if (descriptor.IgnoreAsideOnly && invocation.AsideOnly) continue;
            if (!MatchesPrefix(invocation.StrippedText, descriptor.Prefix.Trim())) continue;
            var outcome = contribution.TryExecute(invocation);
            if (outcome.Handled) return outcome;
        }
        return new CommandDispatchResult(false);
    }

    /// <summary>
    /// Invokes an SPI 2.0 <see cref="IEventHandlerContribution"/> with Fail-Closed text redaction:
    /// <see cref="PluginEventView.MessageText"/> stays <c>null</c> unless <paramref name="allowsMessageText"/> is true.
    /// </summary>
    public static PluginEventOutcome DispatchEvent(
        IEventHandlerContribution contribution,
        PluginEventView rawEvent,
        bool allowsMessageText = false)
    {
        ArgumentNullException.ThrowIfNull(contribution);
        ArgumentNullException.ThrowIfNull(rawEvent);
        var sub = contribution.DescribeSubscription();
        if (sub?.Kinds is null || Array.IndexOf(sub.Kinds, rawEvent.Kind) < 0)
            return new PluginEventOutcome(false);
        var projected = allowsMessageText ? rawEvent : rawEvent with { MessageText = null };
        return contribution.Handle(projected);
    }

    public static void NotifyConversationDeleted(
        IConversationLifecycleContribution contribution,
        string sourceKey)
    {
        ArgumentNullException.ThrowIfNull(contribution);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceKey);
        contribution.OnConversationDeleted(sourceKey);
    }

    public static Task<ToolOutcome> ExecuteToolAsync(
        IToolContribution contribution,
        string sourceKey,
        string toolId,
        JsonObject? arguments = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(contribution);
        return contribution.ExecuteAsync(sourceKey, new ToolCall(toolId, arguments ?? new JsonObject()), ct);
    }

    private static bool MatchesPrefix(string strippedText, string prefix)
    {
        var text = strippedText.TrimStart();
        if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        return text.Length == prefix.Length || char.IsWhiteSpace(text[prefix.Length]);
    }

    /// <summary>Starts fluent assertions on outbound deliveries recorded by <paramref name="adapter"/>.</summary>
    public static OutboundAssertionScope AssertOutbound(this FakePlatformAdapter adapter)
        => new(adapter ?? throw new ArgumentNullException(nameof(adapter)));
}

/// <summary>Fluent assertion DSL over outbound messages and <see cref="MessageSegment"/> payloads.</summary>
public sealed class OutboundAssertionScope
{
    private readonly FakePlatformAdapter _adapter;

    internal OutboundAssertionScope(FakePlatformAdapter adapter) => _adapter = adapter;

    public OutboundAssertionScope HasCount(int expected)
    {
        var actual = _adapter.SentMessages.Count;
        if (actual != expected)
            throw new InvalidOperationException($"Expected {expected} outbound message(s), but observed {actual}.");
        return this;
    }

    public RecordedOutbound Last()
    {
        var list = _adapter.SentMessages;
        if (list.Count == 0) throw new InvalidOperationException("No outbound messages recorded.");
        return list[^1];
    }

    public OutboundAssertionScope LastTextContains(string snippet, StringComparison comparison = StringComparison.Ordinal)
    {
        var last = Last().Message;
        if (!last.Text.Contains(snippet, comparison))
            throw new InvalidOperationException($"Last outbound text '{last.Text}' did not contain '{snippet}'.");
        return this;
    }

    public OutboundAssertionScope LastTargetIs(ConversationId expected)
    {
        var actual = Last().Message.Target;
        if (actual != expected)
            throw new InvalidOperationException($"Expected target '{expected}', got '{actual}'.");
        return this;
    }

    public OutboundAssertionScope LastReplyTo(string expectedMessageId)
    {
        var actual = Last().Message.ReplyToMessageId;
        if (!string.Equals(actual, expectedMessageId, StringComparison.Ordinal))
            throw new InvalidOperationException($"Expected ReplyToMessageId '{expectedMessageId}', got '{actual ?? "<null>"}'.");
        return this;
    }

    public OutboundAssertionScope LastHasSegment<TSegment>(Func<TSegment, bool>? predicate = null)
        where TSegment : MessageSegment
    {
        var segments = Last().Message.Segments ?? Array.Empty<MessageSegment>();
        var match = segments.OfType<TSegment>().Any(s => predicate is null || predicate(s));
        if (!match)
            throw new InvalidOperationException($"Last outbound message did not contain matching {typeof(TSegment).Name}.");
        return this;
    }

    public OutboundAssertionScope LastHasNoSegment<TSegment>() where TSegment : MessageSegment
    {
        var segments = Last().Message.Segments ?? Array.Empty<MessageSegment>();
        if (segments.OfType<TSegment>().Any())
            throw new InvalidOperationException($"Last outbound message unexpectedly contained {typeof(TSegment).Name}.");
        return this;
    }

    public OutboundAssertionScope LastSegmentTypesEqual(params Type[] expectedTypes)
    {
        var segments = Last().Message.Segments ?? Array.Empty<MessageSegment>();
        var actualTypes = segments.Select(s => s.GetType()).ToArray();
        if (!actualTypes.SequenceEqual(expectedTypes))
        {
            var expectedDesc = string.Join(",", expectedTypes.Select(t => t.Name));
            var actualDesc = string.Join(",", actualTypes.Select(t => t.Name));
            throw new InvalidOperationException($"Expected segments [{expectedDesc}], got [{actualDesc}].");
        }
        return this;
    }
}
