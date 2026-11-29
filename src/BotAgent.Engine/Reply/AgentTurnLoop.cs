using BotAgent.Engine.Runtime;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Ops;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Reply;
using BotAgent.Domain.Tools;
using BotAgent.Domain.Permissions;
using BotAgent.Services.Ops;

namespace BotAgent.Services.Reply;

/// <summary>
/// 聊天这一路的**有限步进循环**（general-agent-platform-plan.md 批次 E）。
///
/// 形状（对齐提案的四步，但按本仓库的真实语义）：
///
///   Context Build（在外面做完，见 <c>ReplyTurnContext.BuildAsync</c>）
///     → **Model Step**（本类：把模型调用收在一处）
///     → Harness Dispatch（在外面：闸门 + 动作执行；本类只回调 <c>runInlineTool</c>）
///     → State Commit（在外面：发送 / 记账 / 轨迹）
///
/// 四条不变量（每一批都要钉）：
///   ① **默认 1 步 = 与改造前逐字一致**：步数为 1 时这个方法就是"调一次模型"，没有第二个分支；
///   ② **上限固定 3**：步数来自设置，但在这里被钳到 <see cref="MinSteps" />..<see cref="MaxSteps" />；
///   ③ **不空转**：只有当场做完的工具**真的拿到东西**（回调返回非空文本）才再问一次；
///   ④ **工具照样过闸门**：本类不执行任何工具，`runInlineTool` 由调用方实现（闸门与预算都在那边）。
///
/// 它同时承担"给批次 C 的轨迹记节点"：每多一步记一个 <see cref="TurnNodeKind.Model" /> 节点
/// （<c>count</c> = 第几步），当场执行过工具则记一个 <see cref="TurnNodeKind.ToolExec" />。
/// </summary>
public sealed class AgentTurnLoop
{
    /// <summary>步数下限（1 = 与改造前逐字一致）。</summary>
    public const int MinSteps = 1;

    /// <summary>步数上限（再多没见过有意义的收敛，见 §5.4）。</summary>
    public const int MaxSteps = 3;

    private readonly IModelClient _brain;
    private readonly TurnTraceStore? _traces;
    private readonly ReplyToolAvailability _tools;

    public AgentTurnLoop(IModelClient brain, TurnTraceStore? traces = null, ReplyToolAvailability? tools = null)
    {
        _brain = brain;
        _traces = traces;
        _tools = tools ?? new ReplyToolAvailability();
    }

    /// <summary>一轮循环的产物：最终那次的结果 + 用了几步 + 当场执行过几次工具 + 当场已尝试过但未成功喂回的工具键。</summary>
    public readonly record struct LoopOutcome(
        CompletionResult Result,
        int Steps,
        int InlineTools,
        IReadOnlySet<string>? AttemptedInlineTools = null);

    internal static string? IdentifyInlineToolKey(CompletionResult result)
    {
        if (!string.IsNullOrWhiteSpace(result.Search))
            return "web.search:" + result.Search.Trim();
        if (!string.IsNullOrWhiteSpace(result.Read))
            return "web.read:" + result.Read.Trim();
        if (result.Call is { } call)
            return "call:" + call.ToolId;
        if (BotAgent.Services.Memory.MemoryUseScope.HasMemory && !string.IsNullOrWhiteSpace(result.Listen))
            return "music.listen:" + result.Listen.Trim();
        return null;
    }

    /// <summary>
    /// 跑完一轮（至少一次、最多 <paramref name="maxSteps" /> 次模型调用）。
    /// </summary>
    /// <param name="conversationKey">会话 key（轨迹用）。</param>
    /// <param name="turn">这一轮的输入与提示词素材。</param>
    /// <param name="caps">本轮固定的策略快照（工具清单按它裁剪）。</param>
    /// <param name="proactive">这一轮是不是主动开口（提示词要用）。</param>
    /// <param name="maxSteps">步数上限（设置来的；这里钳到 1..3）。</param>
    /// <param name="runInlineTool">
    /// 当场做掉模型点名的只读工具，返回**喂回给模型的那段文本**；返回 null/空 = 没有可当场做的工具 → 收工。
    /// 实现方负责过闸门与预算（本类不做判定）。
    /// </param>
    public async Task<LoopOutcome> RunAsync(
        string conversationKey,
        TurnInputs turn,
        Domain.Permissions.ChatCapabilitySet caps,
        bool proactive,
        int maxSteps,
        Func<CompletionResult, Task<string?>> runInlineTool,
        string? agentHint = null,
        CancellationToken ct = default,
        Action<CompletionResult>? recordCompletedStep = null,
        IPacedReplyAttempt? pacing = null)
    {
        var textOnly = pacing?.IsSoftDraft == true;
        var steps = textOnly ? MinSteps : Math.Clamp(maxSteps, MinSteps, MaxSteps);
        var feed = turn.SearchText;
        var inline = 0;
        var used = 0;
        var totalPromptTokens = 0;
        var totalCompletionTokens = 0;
        var maxFallbackHops = 0;
        int? totalCachedPromptTokens = null;
        int? totalCacheWriteTokens = null;
        string? declaredIntent = null;
        HashSet<string>? attemptedInlineTools = null;
        CompletionResult result;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!_tools.IsCurrent) throw new OperationCanceledException("reply_source_retired", ct);
            used++;
            var lastTriggerText = turn.Context.LastOrDefault(m => m.Role == MessageRole.Peer)?.Text;
            var sampling = SamplingPolicy.Resolve(
                lastTriggerText,
                !string.IsNullOrWhiteSpace(feed),
                turn.VibeHint,
                declaredIntent,
                turn.Snapshot.ToSamplingConfig());

            var conv = turn.ConversationSettings;
            result = await _brain.CompleteAsync(
                turn.Context,
                turn.Profiles.Count > 0 ? string.Join("\n\n", turn.Profiles) : null,
                ct: ct,
                stickers: !textOnly && turn.StickerChoices.Count > 0 && _tools.Allows(turn.Snapshot, turn.PlatformPolicy, "sticker.send", pinnedTools: caps.Catalog, conversation: conv)
                    && caps.Policy.AllowedTools.Contains("sticker.send") ? turn.StickerChoices : null,
                pokeContext: !textOnly && turn.PokeContext && _tools.Allows(turn.Snapshot, turn.PlatformPolicy, "poke.send", pinnedTools: caps.Catalog, conversation: conv)
                    && caps.Policy.AllowedTools.Contains("poke.send"),
                moodText: turn.MoodText,
                musicText: turn.MusicText,
                linkText: turn.LinkText,
                recallText: turn.RecallText,
                enableWebSearch: !textOnly && _tools.Allows(turn.Snapshot, turn.PlatformPolicy, "web.search", pinnedTools: caps.Catalog, conversation: conv) && caps.Policy.AllowedTools.Contains("web.search"),
                searchText: feed,
                groupRolesText: turn.GroupRoles,
                vibeHint: turn.VibeHint,
                proactive: proactive,
                enableListen: !textOnly && _tools.Allows(turn.Snapshot, turn.PlatformPolicy, "music.listen", pinnedTools: caps.Catalog, conversation: conv) && caps.Policy.AllowedTools.Contains("music.listen"),
                enableVoice: !textOnly && _tools.Allows(turn.Snapshot, turn.PlatformPolicy, "voice.speak", pinnedTools: caps.Catalog, conversation: conv) && caps.Policy.AllowedTools.Contains("voice.speak"),
                enableAsk: !textOnly && _tools.Allows(turn.Snapshot, turn.PlatformPolicy, ApprovalFlow.QuestionToolId, pinnedTools: caps.Catalog, conversation: conv) && caps.Policy.AllowedTools.Contains(ApprovalFlow.QuestionToolId),
                enableToolRequest: !textOnly && _tools.Allows(turn.Snapshot, turn.PlatformPolicy, ApprovalFlow.FixedToolId, pinnedTools: caps.Catalog, conversation: conv) && caps.Policy.AllowedTools.Contains(ApprovalFlow.FixedToolId),
                // 自然对话驱动 agent：只有本轮够资格（开关开 + 白名单 + 在跟机器人说话）才会带上这段说明
                toolList: textOnly ? string.Empty : string.Concat(_tools.Render(turn.Snapshot, turn.PlatformPolicy, caps, conv), agentHint),
                sampling: sampling,
                // 缓存作用域 = 本会话 key（只以哈希进请求体，是否真正发出由协议与开关决定）
                promptCacheScope: conversationKey, isPrivateConversation: turn.IsPrivateConversation,
                promptOverrides: conv?.PromptOverrides);

            // Charge each known completion before later tool/model/cancellation exits; aggregate remains reporting-only.
            recordCompletedStep?.Invoke(result);
            totalPromptTokens += result.PromptTokens;
            totalCompletionTokens += result.CompletionTokens;
            maxFallbackHops = Math.Max(maxFallbackHops, result.FallbackHops);
            // 缓存用量在步进循环里可能只有部分步上报（甚至都不报）：已知的累加，未知的保持 null —— 不拿 0 顶替（#98）。
            if (result.CachedPromptTokens is { } cachedStep)
            {
                totalCachedPromptTokens = (totalCachedPromptTokens ?? 0) + Math.Max(0, cachedStep);
            }

            if (result.CacheWriteTokens is { } writtenStep)
            {
                totalCacheWriteTokens = (totalCacheWriteTokens ?? 0) + Math.Max(0, writtenStep);
            }

            _traces?.RecordTokens(
                conversationKey,
                result.PromptTokens,
                result.CompletionTokens,
                result.FallbackHops,
                result.CachedPromptTokens,
                result.CacheWriteTokens);

            _traces?.Node(conversationKey, TurnNodeKind.Model, "ok", reasonCode: sampling.Intent.ToString().ToLowerInvariant(), count: used);

            if (!string.IsNullOrWhiteSpace(result.Intent))
            {
                declaredIntent = result.Intent;
            }

            ct.ThrowIfCancellationRequested();
            if (!_tools.IsCurrent) throw new OperationCanceledException("reply_source_retired", ct);
            if (pacing is not null) await pacing.ValidateDraftAsync();
            if (used >= steps)
            {
                break;
            }

            var candidateInlineKey = IdentifyInlineToolKey(result);
            var note = await runInlineTool(result);
            ct.ThrowIfCancellationRequested();
            if (!_tools.IsCurrent) throw new OperationCanceledException("reply_source_retired", ct);
            if (string.IsNullOrWhiteSpace(note))
            {
                if (candidateInlineKey is not null)
                {
                    (attemptedInlineTools ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(candidateInlineKey);
                }

                // 没有“当场能做完”的工具 → 立刻收工（不空转、不为了凑步数再问一次）
                break;
            }

            inline++;
            _traces?.Node(conversationKey, TurnNodeKind.ToolExec, "ok", reasonCode: "inline", count: inline);
            feed = string.IsNullOrWhiteSpace(feed) ? note : feed + "\n\n" + note;
        }

        var aggregatedResult = result with
        {
            PromptTokens = totalPromptTokens,
            CachedPromptTokens = totalCachedPromptTokens,
            CacheWriteTokens = totalCacheWriteTokens,
            CompletionTokens = totalCompletionTokens,
            FallbackHops = maxFallbackHops
        };
        return new LoopOutcome(aggregatedResult, used, inline, attemptedInlineTools);
    }
}
