using BotAgent.Services.Plugins;
using BotAgent.Services.Memory;
using BotAgent.Services.Evaluation;
using BotAgent.Engine.Runtime;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Qq;
using BotAgent.Domain.Ops;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Reply;
using BotAgent.Domain.Stickers;
using BotAgent.Services.Agent;
using BotAgent.Services.Conversations;
using BotAgent.Services.Links;
using BotAgent.Services.Music;
using BotAgent.Services.Net;
using BotAgent.Services.OneBot;
using BotAgent.Services.Panel;
using BotAgent.Services.Ports;
using BotAgent.Services.Ops;
using BotAgent.Services.Participation;
using BotAgent.Services.Permissions;
using BotAgent.Services.Poke;
using BotAgent.Services.Platforms;
using BotAgent.Services.Qq;
using BotAgent.Services.Resilience;
using BotAgent.Services.Stickers;
using BotAgent.Services.Voice;
using System.Collections.Concurrent;
using System.Text;

namespace BotAgent.Services.Reply;

public sealed partial class ReplyPipeline
{
    private static readonly HashSet<string> SafeDiagnosticReasonCodes = new(StringComparer.Ordinal)
    {
        "upstream_empty",
        "empty_reply",
        "provider_unavailable",
        "model_timeout",
        "model_malformed_response",
        "schema_mismatch",
        "truncated_output",
        "invalid_json",
        "single_char_noise",
        "unknown_action",
        "action_too_long",
        "model_silent",
        "silent_marker",
        "abstention_notice"
    };

    public static string SanitizeMemoryReasonCode(string? reasonCode)
        => reasonCode is not null && SafeDiagnosticReasonCodes.Contains(reasonCode)
            ? reasonCode
            : "memory-restricted";

    public static bool ShouldSuppressLowSuitability(string? searchText, int inlineToolsExecuted)
        => searchText is null && inlineToolsExecuted == 0;

    public static bool ShouldSuppressLowSuitability(string? searchText, int inlineToolsExecuted, CompletionResult result)
        => ShouldSuppressLowSuitability(searchText, inlineToolsExecuted)
           && !HasExplicitToolOrApprovalIntent(result);

    private static bool HasExplicitToolOrApprovalIntent(CompletionResult result)
        => result.Call is not null
           || !string.IsNullOrWhiteSpace(result.Search)
           || !string.IsNullOrWhiteSpace(result.Read)
           || result.Action is Domain.Reply.ReplyAction.Tool or Domain.Reply.ReplyAction.Ask;

    private async Task<AgentTurnLoop.LoopOutcome?> ExecuteTurnLoopAsync(
        BotConversation conversation,
        TurnInputs turn,
        Domain.Permissions.ChatCapabilitySet caps,
        bool proactive,
        bool naturalAgent,
        IPacedReplyAttempt? pacing,
        CancellationToken ct)
    {
        try
        {
            var maxSteps = MemoryUseScope.HasMemory && !MemoryUseScope.AllowsEgress(Domain.Memory.ToolEgressClass.SameScopeRead)
                ? 1 : turn.Snapshot.MaxAgentSteps;
            return await _turnLoop.RunAsync(
                conversation.SourceKey, turn, caps, proactive, maxSteps,
                result2 => _inlineTools.RunAsync(conversation, turn.Snapshot, caps, result2, turn.PlatformPolicy, ct, turn.ConversationSettings),
                naturalAgent ? NaturalAgentPrompt.Hint : null, ct,
                step => _usage?.RecordUsage(conversation.SourceKey, step.PromptTokens, step.CompletionTokens), pacing);
        }
        catch (ReplyPacingInterruptedException)
        {
            SetThinking(conversation, false);
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !_replyTools.IsCurrent)
        {
            SetThinking(conversation, false);
            return null;
        }
        catch (Exception ex)
        {
            ObserveModelFailure(conversation, turn, ex);
            return null;
        }
    }

    private UnifiedMemoryTurn? BeginMemoryTurn()
    {
        var memoryEnvelope = TurnExecutionContext.Current?.InboundEnvelope;
        if (memoryEnvelope is null && PlatformSourceExecution.Current is { } memorySource)
            _memoryInbound.TryGetValue(memorySource, out memoryEnvelope);
        return _unifiedMemory is null ? null : UnifiedMemoryTurn.Begin(_unifiedMemory, memoryEnvelope);
    }

    private void ObserveModelFailure(BotConversation conversation, TurnInputs turn, Exception ex)
    {
        SetThinking(conversation, false);
        // 连异常类型和第一帧调用堆栈一起记：只记 Message 时，“空引用”这种根本看不出在哪（踩过）
        if (MemoryUseScope.HasMemory) _hooks.Log($"模型请求失败: {ex.GetType().Name}");
        else _hooks.Log($"模型请求失败: {ex.GetType().Name} {ex.Message}" +
                (ex.StackTrace is { Length: > 0 } stack
                    ? "　@ " + stack.Split('\n').FirstOrDefault(l => l.Contains("BotAgentHost"))?.Trim()
                    : string.Empty));
        // P1 观测：模型这一路出事了（超时/连不上/上游 5xx）→ ModelTimeout（**只降级不升级**）。
        // 注意与“模型选择沉默”分开：那是它主动不说话，这是它没能说上话。
        _participation.Observe(conversation.SourceKey, Services.Participation.ParticipationEvent.ModelTimeout);
        _research.KeepNote(conversation.SourceKey, turn.SearchText, "模型请求失败");
    }

    private async Task GenerateReplyAsync(BotConversation conversation, long? triggerMessageId, bool proactive = false, CancellationToken ct = default, IPacedReplyAttempt? pacing = null)
    {
        using var deliveryBinding = BindReplyDelivery(conversation, triggerMessageId, proactive);
        var explicitPolicyRequest = pacing?.IsExplicit ?? (triggerMessageId is long mentionId &&
            conversation.Messages.FirstOrDefault(m => m.QqMessageId == mentionId)?.MentionedBot == true);
        if (_riskBackoff?.IsActive(conversation.SourceKey) == true && !explicitPolicyRequest)
        {
            _traces.Node(conversation.SourceKey, TurnNodeKind.Outbound, "blocked", reasonCode: "protocol_backoff");
            return;
        }

        var policyContext = new BotAgent.Domain.Plugins.ReplyPolicyContext(conversation.SourceKey, proactive, explicitPolicyRequest);
        if (_replyPolicies?.BlockReason(policyContext) is { } blockReason)
        {
            _traces.Node(conversation.SourceKey, TurnNodeKind.Participation, "silent", reasonCode: blockReason);
            return;
        }

        // 配置快照（V3 §5.3）：这一轮从开始到结束一律读它 —— 面板热更新只影响后续处理，
        // 不会让"请求已经在路上"的这一轮中途换开关（能力闸门另有 caps 快照）。
        // 频率门（语音/表情/戳的冷却）仍读实时值：那是限速，不是授权。
        var snapshot = pacing?.Snapshot ?? _settings.Snapshot();
        var textOnly = pacing?.IsSoftDraft == true;
        var platformPolicy = PlatformSourceExecution.Current is { } source
            ? _platformPolicies.Resolve(source.Context)
            : _platformPolicies.ResolveForChannel(Channels.ChannelOf(conversation.SourceKey));
        if (!platformPolicy.Registered || !platformPolicy.Connected || !platformPolicy.Enabled || !platformPolicy.ChatEnabled)
        {
            _traces.Node(conversation.SourceKey, TurnNodeKind.Outbound, "blocked", reasonCode: "platform_chat_disabled");
            return;
        }

        // 始终基于本轮最新平台策略解析会话档案，避免续话等待期间刚停用的平台能力被旧快照放行。
        var convSettings = Services.Platforms.ConversationProfileResolver.Resolve(snapshot, platformPolicy, conversation.SourceKey);
        if (IsGuestSpeaker(conversation, triggerMessageId, platformPolicy.Context, snapshot))
        {
            convSettings = convSettings with
            {
                EffectiveToolTier = Domain.Configuration.ConversationToolTier.ChatOnly
            };
        }
        var caps = _approvals.CapabilitiesFor(snapshot, convSettings);

        using var memoryTurn = BeginMemoryTurn();
        try
        {
            var turn = await _turnContext.BuildAsync(conversation, snapshot, caps, platformPolicy, proactive, pacing, convSettings);
            if (turn is null)
            {
                return;
            }
            (caps, turn) = ApplyMemoryTaintCaps(caps, turn, convSettings, Services.Platforms.ConversationProfileResolver.IsGroupConversationKey(conversation.SourceKey));
            _traces.Node(conversation.SourceKey, TurnNodeKind.Context, "ok", count: turn.Context.Count);

            // 自然对话驱动 agent（默认关）：够资格且会话工具档位允许才在提示词里出现 action=agent 这条路（见 ReplyPipeline.NaturalAgent.cs）。
            var naturalTrigger = NaturalAgentTrigger(conversation, triggerMessageId, proactive,
                snapshot.EnableNaturalAgent && !textOnly && convSettings.AllowsNaturalAgent, pacing?.IsExplicit);
            var naturalAgent = !MemoryUseScope.HasMemory && naturalTrigger is not null;

            if (await ExecuteTurnLoopAsync(conversation, turn, caps, proactive, naturalAgent, pacing, ct) is not { } outcome)
            {
                return;
            }

            await DeliverTurnOutcomeAsync(conversation, turn, triggerMessageId, naturalTrigger, textOnly, outcome, pacing);
        }
        finally
        {
            SetThinking(conversation, false);
        }
    }

    private async Task DeliverTurnOutcomeAsync(
        BotConversation conversation,
        TurnInputs turn,
        long? triggerMessageId,
        ChatMessage? naturalTrigger,
        bool textOnly,
        AgentTurnLoop.LoopOutcome outcome,
        IPacedReplyAttempt? pacing)
    {
        var result = outcome.Result;
        var inlineToolsExecuted = outcome.InlineTools;
        var attemptedInlineTools = outcome.AttemptedInlineTools;

        // Model-supplied metadata may repeat a fact; preserve whitelisted host codes, redact free-text reasons.
        if (MemoryUseScope.HasMemory) result = result with { ReasonCode = SanitizeMemoryReasonCode(result.ReasonCode), ToolId = null };
        var elapsed = (EngineClock.LocalDateTime - turn.Started).TotalMilliseconds;
        Volatile.Write(ref _lastGenerationMs, (long)elapsed);
        SetThinking(conversation, false);

        if (!textOnly && !MemoryUseScope.HasMemory && await TryDispatchNaturalAgentAsync(conversation, naturalTrigger, result, elapsed))
        {
            return;
        }

        var vibe = result.Vibe ?? "中性";
        var baseThreshold = turn.ConversationSettings?.SuitabilityThreshold ?? Math.Clamp(turn.Snapshot.SuitabilityThreshold, 0, 100);

        var directAddress = pacing?.IsExplicit ?? (triggerMessageId is long directTriggerId &&
                            conversation.Messages.FirstOrDefault(m => m.QqMessageId == directTriggerId)?.DirectToBot == true);
        var threshold = VibeRules.VibeAdjustedThreshold(vibe, baseThreshold, out var vibeReason);

        if (!MemoryUseScope.HasMemory && vibe != "中性" && result.VibeNote is { Length: > 0 })
        {
            _hooks.Log($"[Vibe] {conversation.Name}：读到「{vibe}」——{result.VibeNote}" +
                    (vibeReason.Length > 0 ? $"（{vibeReason}）" : string.Empty));
        }

        if (!MemoryUseScope.HasMemory && AllowsFeature(PluginGate.VibesCapability))
            _vibes.Remember(conversation.SourceKey, vibe, result.VibeNote);

        if (result.Suitability is int score && score < threshold)
        {
            if (directAddress && vibe != "吵架")
            {
                _hooks.Log($"自评 {score} < 阈值 {threshold}，但这条是直接跟机器人说话（@ 你/引用了你的话）→ 照样接");
            }
            else if (ShouldSuppressLowSuitability(turn.SearchText, inlineToolsExecuted, result))
            {
                  _hooks.Log($"适合度不足 → 沉默（评分 {score} < 阈值 {threshold}" +
                          (vibe != "中性" ? $"，气氛 {vibe}" : string.Empty) + $"，{elapsed:F0}ms）: {conversation.Name}");
                  _participation.Observe(conversation.SourceKey, Services.Participation.ParticipationEvent.Silent);
                  return;
            }
            else
            {
                _hooks.Log($"适合度不足（{score} < {threshold}）但本轮有待执行工具/资料 → 照样处理");
            }
        }

        var writeOrApprovalIntent = IsWriteOrApprovalToolIntent(turn.Caps, result, out _);
        var allowPresentation = !textOnly && !writeOrApprovalIntent
            && MemoryUseScope.AllowsEgress(Domain.Memory.ToolEgressClass.LocalPresentation);
        var sticker = !allowPresentation ? null : await _actions.QueueTurnActionsForTurnAsync(
            conversation, turn.Snapshot, turn.Caps, turn.PlatformPolicy, result, directAddress, turn.ConversationSettings, attemptedInlineTools);

        var reply = writeOrApprovalIntent ? string.Empty : (result.Reply ?? string.Empty).Trim();

        var voiceText = allowPresentation ? (result.Speak ?? string.Empty).Trim() : string.Empty;
        var voiceParts = SplitVoiceParts(voiceText);

        if (!writeOrApprovalIntent && !MemoryUseScope.HasMemory && _mood.SetText(result.Mood, EngineClock.Now))
        {
            _hooks.Log($"心情变成：{_mood.Describe(EngineClock.Now)}");
        }

        var pokeTarget = ResolvePokeTarget(conversation, turn.Context, triggerMessageId, allowPresentation ? result.PokeTargetId : null);

        if (await TryHandleTurnShortcutsAsync(
                conversation, turn.Snapshot, turn.Caps, result, reply, sticker, pokeTarget, voiceText, triggerMessageId, turn.SearchText, elapsed, allowEffects: !textOnly, conversationSettings: turn.ConversationSettings))
        {
            return;
        }

        var (targetStopped, replyTo) = _quotes.ResolveTarget(conversation, result, turn, triggerMessageId, reply, directAddress, elapsed);
        if (targetStopped)
        {
            return;
        }

        var (isGroup, targetId) = conversation.Target;

        var voiceReport = await _delivery.TryVoiceAsync(
            conversation, turn.Snapshot, turn.Caps, turn.PlatformPolicy, voiceParts, voiceText, isGroup, targetId, result, directAddress, turn.ConversationSettings);

        var report = await _delivery.SendAsync(
            conversation, turn.Context, triggerMessageId, turn.Caps, turn.PlatformPolicy, isGroup, targetId, replyTo,
            reply, voiceText, voiceParts, voiceReport, sticker, pokeTarget, elapsed, result, directAddress);
        pacing?.RecordDelivery(report);
    }

    private long? ResolvePokeTarget(
        BotConversation conversation,
        IReadOnlyList<ChatMessage> context,
        long? triggerMessageId,
        long? pokeTargetId)
    {
        if (pokeTargetId is null or < 0) return null;
        if (pokeTargetId > 0) return pokeTargetId;

        if (triggerMessageId is long tid && tid > 0)
        {
            var trig = context.LastOrDefault(m => m.QqMessageId == tid && m.Role == MessageRole.Peer && m.SenderId is > 0)
                ?? conversation.Messages.LastOrDefault(m => m.QqMessageId == tid && m.Role == MessageRole.Peer && m.SenderId is > 0);
            if (trig?.SenderId is > 0) return trig.SenderId.Value;
        }

        for (var i = context.Count - 1; i >= 0; i--)
        {
            var m = context[i];
            if (m.Role == MessageRole.Peer && !m.Recalled && m.DirectToBot && m.SenderId is > 0 && _poke.IsRecentPoker(conversation.SourceKey, m.SenderId.Value))
                return m.SenderId.Value;
        }
        for (var i = context.Count - 1; i >= 0; i--)
        {
            var m = context[i];
            if (m.Role == MessageRole.Peer && !m.Recalled && m.SenderId is > 0 && _poke.IsRecentPoker(conversation.SourceKey, m.SenderId.Value))
                return m.SenderId.Value;
        }
        for (var i = context.Count - 1; i >= 0; i--)
        {
            var m = context[i];
            if (m.Role == MessageRole.Peer && !m.Recalled && m.SenderId is > 0)
                return m.SenderId.Value;
        }
        for (var i = conversation.Messages.Count - 1; i >= 0; i--)
        {
            var m = conversation.Messages[i];
            if (m.Role == MessageRole.Peer && !m.Recalled && m.SenderId is > 0 && _poke.IsRecentPoker(conversation.SourceKey, m.SenderId.Value))
                return m.SenderId.Value;
        }
        return null;
    }

    private static bool IsWriteOrApprovalToolIntent(
        Domain.Permissions.ChatCapabilitySet caps,
        CompletionResult result,
        out string? requestedToolId)
    {
        requestedToolId = !string.IsNullOrWhiteSpace(result.ToolId)
            ? result.ToolId.Trim()
            : result.Call?.ToolId;
        if (result.Action == Domain.Reply.ReplyAction.Tool)
            return true;
        if (result.Call is not { } pendingCall)
            return false;
        if (string.Equals(pendingCall.ToolId, Domain.Permissions.ApprovalFlow.FixedToolId, StringComparison.Ordinal))
            return true;
        var spec = caps.Catalog.Find(pendingCall.ToolId);
        return spec is null || !spec.ReadOnly || caps.Policy.RequiresApproval(spec);
    }

    private static (BotAgent.Domain.Permissions.ChatCapabilitySet Caps, TurnInputs Turn) ApplyMemoryTaintCaps(
        BotAgent.Domain.Permissions.ChatCapabilitySet caps,
        TurnInputs turn,
        Services.Platforms.EffectiveConversationSettings convSettings,
        bool isGroup)
    {
        if (!MemoryUseScope.HasMemory) return (caps, turn);
        if (!MemoryUseScope.AllowsEgress(Domain.Memory.ToolEgressClass.LocalPresentation))
        {
            var emptyCaps = BotAgent.Domain.Permissions.ChatCapabilitySet.FromSwitches(false, false, false, false, false, null);
            return (emptyCaps, turn with { Caps = emptyCaps, StickerChoices = new() });
        }
        var allowInlineRead = turn.Snapshot.MaxAgentSteps > 1;
        var allowSameScope = allowInlineRead && MemoryUseScope.AllowsEgress(Domain.Memory.ToolEgressClass.SameScopeRead);
        var allowExternalRead = allowInlineRead && MemoryUseScope.AllowsEgress(Domain.Memory.ToolEgressClass.ExternalReadEgress);
        var narrowed = BotAgent.Domain.Permissions.ChatCapabilitySet.FromSwitches(
            enableWebSearch: allowExternalRead && convSettings.FeatureEnabled("websearch") && convSettings.AllowsReadOnlyTools,
            enableMusic: (allowExternalRead || MemoryUseScope.MaxTier == Domain.Memory.MemorySensitivityTier.SameScopeProfile)
                && convSettings.FeatureEnabled("music"),
            enableVoice: convSettings.FeatureEnabled("voice"),
            enableStickers: convSettings.FeatureEnabled("stickers"),
            enablePoke: convSettings.FeatureEnabled("poke"),
            scenario: turn.Snapshot.ScenarioPreset,
            policyVersion: caps.Policy.PolicyVersion,
            approvalsEnabled: false,
            questionsEnabled: false,
            catalog: caps.Catalog,
            enableDocuments: allowSameScope && convSettings.FeatureEnabled("documents") && convSettings.AllowsReadOnlyTools && caps.Catalog.FindBinding("doc.read") is { IsReady: true },
            enableDigest: allowSameScope && convSettings.FeatureEnabled("digest") && convSettings.AllowsReadOnlyTools && caps.Catalog.FindBinding("chat.digest") is { IsReady: true },
            enableKnowledge: allowSameScope && convSettings.FeatureEnabled("knowledge") && convSettings.AllowsReadOnlyTools && caps.Catalog.FindBinding("kb.search") is { IsReady: true },
            enableExternalMcpRead: allowExternalRead && convSettings.AllowsReadOnlyTools,
            enableScheduler: allowSameScope && convSettings.FeatureEnabled("scheduler") && convSettings.AllowsReadOnlyTools && caps.Catalog.FindBinding("reminder.list") is { IsReady: true },
            enablePersonalTodo: !isGroup && allowSameScope && convSettings.FeatureEnabled("personal_todo") && convSettings.AllowsReadOnlyTools && caps.Catalog.FindBinding("todo.list") is { IsReady: true });
        return (narrowed, turn with { Caps = narrowed });
    }

    private static List<string> SplitVoiceParts(string voiceText)
    {
        var voiceParts = voiceText
            .Split(new[] { '|', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Take(3)
            .ToList();
        if (voiceParts.Count == 0 && voiceText.Length > 0) voiceParts.Add(voiceText);
        return voiceParts;
    }


    /// <summary>
    /// 第 4 步里**不需要真的发东西**的那几条出口：开待批单（action=tool）、开待答问题（action=ask）、
    /// 以及“这一轮就是不说话”（空回复 / 上游空响应 / 自评低已经在上一步拦过）。
    /// 返回 true = 本轮到此为止。三条出口都**只借助既有链路**：服务端不执行任何工具、不授予任何权限。
    /// </summary>
    private async Task<bool> TryHandleTurnShortcutsAsync(
        BotConversation conversation,
        AppSettings snapshot,
        Domain.Permissions.ChatCapabilitySet caps,
        CompletionResult result,
        string reply,
        StickerRecord? sticker,
        long? pokeTarget,
        string voiceText,
        long? triggerMessageId,
        string? searchText,
        double elapsed,
        bool allowEffects = true,
        Services.Platforms.EffectiveConversationSettings? conversationSettings = null)
    {
        if (IsWriteOrApprovalToolIntent(caps, result, out var requestedToolId))
        {
            if (await TryHandleToolApprovalShortcutAsync(
                    conversation, snapshot, caps, result, requestedToolId, triggerMessageId, searchText, allowEffects, conversationSettings))
            {
                return true;
            }
        }

        // P2 提问路径（V3 §8.1 的 action=ask，**默认关**）：模型想问就问，但**提问不是权限** ——
        // 服务端只是把问题包一层自己的文案（一次性编号 + 有效期）发到当前会话；
        // 谁答一声都算答完，回答也只是一条普通消息，不触发任何动作。
        if (allowEffects && !MemoryUseScope.HasMemory && snapshot.EnableQuestions
            && (conversationSettings?.AllowsAsk ?? true)
            && result.Action == Domain.Reply.ReplyAction.Ask
            && reply.Length == 0 && sticker is null && pokeTarget is null && voiceText.Length == 0)
        {
            await ReplyCommitBoundary.BeforeEffectAsync();
            if (await _approvals.OpenQuestionForAsk(conversation, result.QuestionText, triggerMessageId, caps))
            {
                _research.KeepNote(conversation.SourceKey, searchText, "等待回答");
                return true;
            }
        }

        if (reply.Length == 0 && sticker is null && pokeTarget is null && voiceText.Length == 0)
        {
            // “上游把回复吞了”（200 但没 choices，已重试一次）与“模型自己决定不说话”不是一回事：
            // 以前两种都写成“模型选择沉默”，主人根本看不出是网关出事了（22:09 那条就是这样）。
            var why = result.UpstreamEmpty
                ? "上游空响应"
                : result.Suitability is int s2 ? $"自评 {s2}" : "空回复";
            _hooks.Log(result.UpstreamEmpty
                ? $"本轮没拿到模型输出（上游连续两次空响应，{elapsed:F0}ms，已重试）: {conversation.Name}"
                : $"模型选择沉默（{why}，{elapsed:F0}ms）: {conversation.Name}");
            // P2（结构化运行记录，V3 §12.2）：静默也要能一眼看出是哪一类 ——
            // 「模型自己决定不说」和「控制字段非法/空回复被降级」在排查时是两回事。
            // 只写结构化字段（不写正文、不写提示词）。
            _hooks.Log($"[决策] outcome=suppressed action={result.Action} reason={result.ReasonCode ?? "unknown"}"
                    + (result.Malformed ? " malformed=true（按安全默认降级）" : string.Empty)
                    + $": {conversation.Name}");
            // P1 观测：这一轮它**自己决定不说**（或被安全降级成不说）→ Silent。
            // V3 §7.3 那一列写着「连续静默 → active/exiting 退场」，所以这条不喂进去，状态机就永远
            // 看不到“它刚选择了沉默”这个事实 —— 之前的 Silent 只在“服务端拦下”（总开关关/不在白名单）。
            _participation.Observe(conversation.SourceKey, Services.Participation.ParticipationEvent.Silent);
            _research.KeepNote(conversation.SourceKey, searchText, why);
            return true;
        }
        return false;
    }

    private async Task<bool> TryHandleToolApprovalShortcutAsync(
        BotConversation conversation,
        AppSettings snapshot,
        Domain.Permissions.ChatCapabilitySet caps,
        CompletionResult result,
        string? requestedToolId,
        long? triggerMessageId,
        string? searchText,
        bool allowEffects,
        Services.Platforms.EffectiveConversationSettings? conversationSettings)
    {
        // P3 审批触发点（V3 §9.4，**默认关**）：模型说“我想调工具”或点名写/需批工具时，
        // 服务端**绝不上手执行**、也不允许模型同时发出伪造确认 reply/媒体；
        // 仅在审批门控放行时开待批单，否则记录 Gate:denied 并安全静默。
        var canApproveTurn = allowEffects && !MemoryUseScope.HasMemory && snapshot.EnableApprovals
            && (conversationSettings?.AllowsToolRequest ?? true);
        if (!canApproveTurn)
        {
            var denyReason = !snapshot.EnableApprovals ? "approval_disabled" : "write_tool_denied";
            _traces.Node(conversation.SourceKey, TurnNodeKind.Gate, "denied", toolId: requestedToolId, reasonCode: denyReason);
            return false;
        }

        if (string.Equals(requestedToolId, Domain.Permissions.ApprovalFlow.FixedToolId, StringComparison.Ordinal))
        {
            const string fixedToolId = Domain.Permissions.ApprovalFlow.FixedToolId;
            if (_replyTools.Allows(snapshot, conversationSettings?.EffectivePolicy, fixedToolId, caps.Catalog, conversationSettings))
            {
                await ReplyCommitBoundary.BeforeEffectAsync();
                if (await _approvals.OpenApprovalForTool(conversation, fixedToolId, triggerMessageId, caps))
                {
                    _research.KeepNote(conversation.SourceKey, searchText, "等待审批");
                    return true;
                }
            }
            _traces.Node(conversation.SourceKey, TurnNodeKind.Gate, "denied", toolId: requestedToolId, reasonCode: "write_tool_denied");
            return false;
        }

        if (!string.IsNullOrWhiteSpace(requestedToolId)
            && _replyTools.Allows(snapshot, conversationSettings?.EffectivePolicy, requestedToolId, caps.Catalog, conversationSettings))
        {
            await ReplyCommitBoundary.BeforeEffectAsync();
            var argMap = new Dictionary<string, System.Text.Json.Nodes.JsonNode?>(StringComparer.Ordinal);
            if (result.Call is { Arguments.Count: > 0 } call
                && string.Equals(call.ToolId, requestedToolId, StringComparison.Ordinal))
            {
                foreach (var pair in call.Arguments)
                    argMap[pair.Key] = System.Text.Json.Nodes.JsonValue.Create(pair.Value);
            }

            if (await _approvals.OpenApprovalForRealToolAsync(
                    conversation, requestedToolId, argMap, triggerMessageId, caps))
            {
                _research.KeepNote(conversation.SourceKey, searchText, "等待审批");
                return true;
            }
            return false;
        }

        if (result.Action == Domain.Reply.ReplyAction.Tool)
        {
            await ReplyCommitBoundary.BeforeEffectAsync();
            await _approvals.OpenApprovalForTool(conversation, requestedToolId, triggerMessageId, caps);
        }
        _traces.Node(conversation.SourceKey, TurnNodeKind.Gate, "denied", toolId: requestedToolId, reasonCode: "write_tool_denied");
        return false;
    }

    private bool IsGuestSpeaker(
        BotConversation conversation,
        long? triggerMessageId,
        PlatformContext platformContext,
        AppSettings snapshot)
    {
        if (_accessRoles is null) return false;
        var trigger = triggerMessageId is long id
            ? conversation.Messages.FirstOrDefault(m => m.QqMessageId == id)
            : conversation.Messages.LastOrDefault(m => m.Role == MessageRole.Peer && !m.Recalled);
        if (trigger?.SenderId is not long uid) return false;

        BotAgent.Domain.Ports.SubjectIdentity subject;
        if (_messageEnvelopes.TryGetValue(trigger, out var envelope))
        {
            var d = envelope.Origin.Driver;
            subject = new BotAgent.Domain.Ports.SubjectIdentity(
                Domain.Platforms.PlatformId.Normalize(d.PlatformId),
                d.AccountScope,
                d.InstanceId ?? string.Empty,
                envelope.Message.Sender.NativeUserId,
                uid > 0 ? uid : null);
        }
        else
        {
            subject = BotAgent.Domain.Ports.InboundSubjectIdentity.ResolveFromChannel(
                conversation.Channel, uid, null, platformContext);
        }

        var role = _accessRoles.ResolveRole(subject, conversation.SourceKey, snapshot.AgentAllowedUsers, false);
        return role == Domain.Permissions.WorkspaceRole.Guest;
    }
}
