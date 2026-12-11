using BotAgent.Domain.Conversation;
using BotAgent.Domain.Memory;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Qq;
using BotAgent.Services.Memory;
using BotAgent.Services.OneBot;
using BotAgent.Services.Platforms;
using BotAgent.Services.Qq;

namespace BotAgent.Services.Reply;

/// <summary>入站确定性命令在回复管线中所处的生命周期阶段。</summary>
public enum InboundCommandStage
{
    PreAside = 0,
    PreConversation = 1,
    PostConversation = 2,
}

/// <summary>确定性入站命令上下文。</summary>
public readonly record struct InboundCommandContext(
    InboundChatMessage Message,
    string StrippedText,
    bool AsideOnly,
    BotConversation? Conversation = null);

/// <summary>确定性入站命令处理器抽象（非 LLM 工具，按优先级有序匹配与消费）。</summary>
public interface IInboundCommandHandler
{
    int Priority { get; }
    InboundCommandStage Stage => InboundCommandStage.PreConversation;
    bool RequiresAllowCommands => true;
    bool IgnoreAsideOnly => false;
    bool IsReserved(InboundChatMessage message, string strippedText) => false;
    bool TryHandle(InboundCommandContext context);
}

/// <summary>委托式入站命令处理器。</summary>
public sealed class DelegateInboundCommandHandler(
    int priority,
    Func<InboundCommandContext, bool> handle,
    InboundCommandStage stage = InboundCommandStage.PreConversation,
    bool requiresAllowCommands = true,
    bool ignoreAsideOnly = false,
    Func<InboundChatMessage, string, bool>? isReserved = null) : IInboundCommandHandler
{
    private readonly Func<InboundCommandContext, bool> _handle = handle ?? throw new ArgumentNullException(nameof(handle));

    public int Priority { get; } = priority;
    public InboundCommandStage Stage { get; } = stage;
    public bool RequiresAllowCommands { get; } = requiresAllowCommands;
    public bool IgnoreAsideOnly { get; } = ignoreAsideOnly;

    public bool IsReserved(InboundChatMessage message, string strippedText)
        => isReserved?.Invoke(message, strippedText) ?? false;

    public bool TryHandle(InboundCommandContext context) => _handle(context);
}

/// <summary>回复主链可选的记忆、同源溯源与轮次上下文/事件贡献绑定。</summary>
public sealed record ReplyContextBindings(
    IUnifiedMemory? UnifiedMemory = null,
    Func<PlatformSourceLease, long, ParticipantId?>? MemoryParticipant = null,
    Action<string, UnifiedMemoryContext, string>? RecordProfileProvenance = null,
    Action<InboundChatMessage, string>? ObserveCommunityInbound = null,
    IReadOnlyList<ITurnContextContributor>? HostTurnContributors = null,
    BotAgent.Services.Plugins.PluginEventDispatcher? PluginEvents = null,
    Action<ConversationId, string>? SendPluginEventReply = null);

/// <summary>确定性入站命令有序调度器：统一处理优先级排序、保留命令 Fail-Closed 阻断与阶段派发。</summary>
public sealed class InboundCommandDispatcher
{
    private readonly IReadOnlyList<IInboundCommandHandler> _handlers;

    public InboundCommandDispatcher(IEnumerable<IInboundCommandHandler>? handlers = null)
    {
        _handlers = (handlers ?? Array.Empty<IInboundCommandHandler>())
            .Select((handler, index) => (handler, index))
            .OrderBy(item => item.handler.Priority)
            .ThenBy(item => item.index)
            .Select(item => item.handler)
            .ToArray();
    }

    public IReadOnlyList<IInboundCommandHandler> Handlers => _handlers;

    public InboundCommandDispatcher WithHandlers(params IInboundCommandHandler[] extra)
        => extra is { Length: > 0 } ? new InboundCommandDispatcher(_handlers.Concat(extra)) : this;

    public static string StripLeadingAtMentions(string? rawText)
    {
        var text = (rawText ?? string.Empty).TrimStart();
        while (text.StartsWith('@'))
        {
            var space = text.IndexOf(' ');
            if (space <= 1 || space > 20) break;
            var handle = text[1..space];
            if (!handle.All(char.IsDigit) && handle != "全体成员") break;
            text = text[(space + 1)..].TrimStart();
        }
        return text;
    }

    public static bool IsBuiltinReservedCommand(string strippedText, string? envelopeText)
    {
        if (strippedText.StartsWith("//memory", StringComparison.OrdinalIgnoreCase)
            || (envelopeText?.TrimStart().StartsWith("//memory", StringComparison.OrdinalIgnoreCase) == true))
            return true;
        return MatchesReservedPrefix(strippedText, "//kb")
            || MatchesReservedPrefix(strippedText, "//remind")
            || MatchesReservedPrefix(strippedText, "//todo")
            || MatchesReservedPrefix(strippedText, "//identity");
    }

    public static bool MatchesReservedPrefix(string text, string prefix)
        => text.Equals(prefix, StringComparison.OrdinalIgnoreCase)
            || text.StartsWith(prefix + " ", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith(prefix + "\n", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith(prefix + "\r", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith(prefix + "\t", StringComparison.OrdinalIgnoreCase);

    public bool IsReservedCommand(InboundChatMessage message, string strippedText)
    {
        if (IsBuiltinReservedCommand(strippedText, message.Envelope?.Message.Text))
            return true;
        foreach (var handler in _handlers)
        {
            if (handler.IsReserved(message, strippedText)) return true;
        }
        return false;
    }

    public bool IsBlockedReserved(InboundCommandContext context)
        => (context.AsideOnly || !context.Message.AllowsCommands)
            && IsReservedCommand(context.Message, context.StrippedText);

    public bool TryDispatch(InboundCommandStage stage, InboundCommandContext context)
    {
        foreach (var handler in _handlers)
        {
            if (handler.Stage != stage) continue;
            if (handler.RequiresAllowCommands && !context.Message.AllowsCommands) continue;
            if (handler.IgnoreAsideOnly && context.AsideOnly) continue;
            if (handler.TryHandle(context)) return true;
        }
        return false;
    }
}
