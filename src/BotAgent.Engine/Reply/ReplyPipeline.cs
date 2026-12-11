using BotAgent.Services.Plugins;
using BotAgent.Services.Evaluation;
using BotAgent.Engine.Runtime;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Messaging;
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
using BotAgent.Services.Memory;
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
using System.Globalization;
using System.Text;

namespace BotAgent.Services.Reply;

/// <summary>
/// 回复主链（用例层）：**入站 → 排队 → 串行取上下文 → 调模型 → 按决策执行动作 → 发送与记账**。
/// 以前这一整条链路都长在 <c>BotAgentHost</c> 上（那个类同时还是面板 facade、健康巡检、配置热更新的宿主）。
///
/// 四条不变量（重构时别弄丢；每条都有对应的 harness 场景在兜底）：
///   ① **每会话 FIFO**：同一会话严格按触发顺序处理（否则回复会错位、引用会认错人）；不同会话并发。
///   ② **静默短路在发送之前**：模型选择沉默就一个字节都不发（连“我正在想”都不给群体看）。
///   ③ **引用只挂第一条**：分句/文字+图时，QQ 的“回复”引用只给第一条消息。
///   ④ **语音/文字去重**：同一轮里语音已经说过的内容不再用文字重复一遍。
///
/// 宿主能力（日志、自己的 QQ 号、处置状态）从 <see cref="ReplyHooks" /> 注入 —— 方向是「用例 → 宿主」。
/// </summary>
public sealed partial class ReplyPipeline : IConversationDeletionListener
{
    private readonly ISettingsBox _box;
    private readonly IChatChannelSource _source;
    private readonly IModelClient _brain;
    private readonly IProfileRepository _profiles;
    private readonly ConversationRegistry _registry;
    private readonly IPanelNotifier _ui;
    private readonly WhitelistGate _whitelist;
    private readonly ApprovalUseCase _approvals;
    private readonly ParticipationUseCase _participation;
    private readonly PokeUseCase _poke;
    private readonly VibeTracker _vibes;
    private readonly MemberRoleUseCase _roles;
    private readonly OwnMessageLedger _ownLedger;
    /// <summary>投递：语音/文字去重、引用挂载、分句发送与记账（图/戳一并在这里发）。</summary>
    private readonly ReplyDelivery _delivery;

    /// <summary>决策动作：当场结算（表情包/戳目标）与后台登记（查资料/读页面/听歌/分享）。</summary>
    private readonly ReplyTurnActions _actions;

    /// <summary>入站最前面的几道闸（平台/通道/白名单/自回显/去重/审批/旁白）。</summary>
    private readonly ReplyInboundGates _inboundGates;
    /// <summary>媒体类入站（表情包/音乐/链接/首群补历史）的后台登记与产出。</summary>
    private readonly ReplyInboundMedia _inboundMedia;
    /// <summary>轮次上下文构建（这一轮模型能看见什么）。</summary>
    private readonly ReplyTurnContext _turnContext;
    /// <summary>引用识别与回复目标裁决（本轮在回谁 / 引的是哪条）。</summary>
    private readonly ReplyQuoteContext _quotes;
    private readonly IAgentCommandService _agentCmds;
    /// <summary>发消息（分句/节奏/记账）：聊天、agent 回话、审批回执都走它。</summary>
    private readonly IChatMessageSender _plain;

    private readonly StickerService _stickers;
    private readonly IVoiceUseCase _voice;
    private readonly IMusicUseCase _music;
    private readonly IResearchUseCase _research;
    private readonly ILinkPreviewer? _links;
    private readonly IMoodRepository _mood;
    private readonly ReplyHooks _hooks;
    /// <summary>决策轨迹（批次 C）：一轮一条，只有形状 —— 见 <see cref="TurnTraceStore" /> 的注释。</summary>
    private readonly TurnTraceStore _traces;
    private readonly IProtocolRiskBackoff? _riskBackoff;
    private readonly ITokenUsageRecorder? _usage;
    private readonly PluginReplyPolicies? _replyPolicies;
    private readonly IPlatformPolicyResolver _platformPolicies;
    private readonly IWebhookDedupStore? _inboundDedup;
    private readonly PluginGate? _plugins;
    private readonly BackgroundEvaluatorQueue? _background;
    /// <summary>有限步进循环（批次 E）：默认 1 步 = 与改造前逐字一致。</summary>
    private readonly AgentTurnLoop _turnLoop;
    /// <summary>当场做掉只读工具（批次 E）：判定与冷却与“留给下一轮”那条路完全一致。</summary>
    private readonly InlineTurnTools _inlineTools;
    private readonly ReplyToolAvailability _replyTools;
    private readonly PluginToolNotes _toolNotes;
    private readonly IUnifiedMemory? _unifiedMemory;
    private readonly InboundCommandDispatcher _commandDispatcher;
    private readonly Action<string, BotAgent.Domain.Memory.UnifiedMemoryContext, string>? _recordProfileProvenance;
    private readonly Action<InboundChatMessage, string>? _observeCommunityInbound;
    private readonly BotAgent.Domain.Ports.IAccessRoleResolver? _accessRoles;
    private readonly PluginEventDispatcher? _pluginEvents;
    private readonly Action<ConversationId, string>? _sendPluginEventReply;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<PlatformSourceLease, BotAgent.Domain.Messaging.PlatformInboundEnvelope> _memoryInbound = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ChatMessage, BotAgent.Domain.Messaging.PlatformInboundEnvelope> _messageEnvelopes = new();

    partial void ResolveTurnInboundEnvelope(PlatformSourceLease source, ref BotAgent.Domain.Messaging.PlatformInboundEnvelope? envelope)
        => _memoryInbound.TryGetValue(source, out envelope);

    public ReplyPipeline(
        ISettingsBox box,
        IChatChannelSource source,
        IModelClient brain,
        IProfileRepository profiles,
        ConversationRegistry registry,
        IPanelNotifier ui,
        WhitelistGate whitelist,
        ApprovalUseCase approvals,
        ParticipationUseCase participation,
        PokeUseCase poke,
        VibeTracker vibes,
        MemberRoleUseCase roles,
        OwnMessageLedger ownLedger,
        IAgentCommandService agentCmds,
        IChatMessageSender plain,
        StickerService stickers,
        IVoiceUseCase voice,
        IMusicUseCase music,
        IResearchUseCase research,
        ILinkPreviewer? links,
        IMoodRepository mood,
        ReplyHooks hooks,
        TurnTraceStore traces,
        IProtocolRiskBackoff? riskBackoff = null,
        ITokenUsageRecorder? usage = null,
        IPlatformPolicyResolver? platformPolicies = null,
        IWebhookDedupStore? inboundDedup = null,
        PluginGate? plugins = null,
        BackgroundEvaluatorQueue? background = null,
        PluginReplyPolicies? replyPolicies = null,
        Services.Documents.IInboundDocumentProcessor? inboundDocuments = null,
        BotAgent.Domain.Ports.IAccessRoleResolver? accessRoles = null,
        InboundCommandDispatcher? commandDispatcher = null,
        ReplyContextBindings? contextBindings = null)
    {
        _box = box;
        _source = source;
        _brain = brain;
        _profiles = profiles;
        _registry = registry;
        _ui = ui;
        _whitelist = whitelist;
        _approvals = approvals;
        _participation = participation;
        _poke = poke;
        _vibes = vibes;
        _roles = roles;
        _ownLedger = ownLedger;
        _agentCmds = agentCmds;
        _plain = plain;
        _stickers = stickers;
        _voice = voice;
        _music = music;
        _research = research;
        _links = links;
        _mood = mood;
        _hooks = hooks;
        _traces = traces;
        _riskBackoff = riskBackoff;
        _usage = usage;
        _replyPolicies = replyPolicies;
        _platformPolicies = platformPolicies ?? PlatformPolicyResolver.ForSettings(box);
        _inboundDedup = inboundDedup;
        _plugins = plugins;
        _background = background;
        _unifiedMemory = contextBindings?.UnifiedMemory;
        _recordProfileProvenance = contextBindings?.RecordProfileProvenance;
        _observeCommunityInbound = contextBindings?.ObserveCommunityInbound;
        _pluginEvents = contextBindings?.PluginEvents;
        _sendPluginEventReply = contextBindings?.SendPluginEventReply;
        _accessRoles = accessRoles;
        _commandDispatcher = (commandDispatcher ?? new InboundCommandDispatcher()).WithHandlers(
            new DelegateInboundCommandHandler(
                100,
                ctx => _approvals is not null
                    && (_box.Current.EnableApprovals || _approvals.HasPendingRuntimeTaskApproval(ctx.Message))
                    && _approvals.HandleCommand(ctx.Message),
                stage: InboundCommandStage.PreAside,
                requiresAllowCommands: true,
                ignoreAsideOnly: false),
            new DelegateInboundCommandHandler(
                300,
                ctx =>
                {
                    if (ctx.Conversation is null || _agentCmds is null || !_agentCmds.TryParseCommand(ctx.Message.Text, out var agentPayload))
                        return false;
                    _ = _agentCmds.RunCommandSafeAsync(ctx.Conversation, ctx.Message, agentPayload);
                    return true;
                },
                stage: InboundCommandStage.PostConversation,
                requiresAllowCommands: true,
                ignoreAsideOnly: true));
        var extraContributors = contextBindings?.HostTurnContributors ?? Array.Empty<ITurnContextContributor>();
        _quotes = new ReplyQuoteContext(ownLedger, () => box.Current.NormalizedUin, research, hooks.Log);
        _inboundGates = new ReplyInboundGates(
            box, source, _platformPolicies, whitelist, participation, inboundDedup, _commandDispatcher, hooks,
            (key, message) => LogThrottled(key, message));
        _inboundMedia = new ReplyInboundMedia(
            box, hooks, _platformPolicies, AllowsFeature, stickers, music, links, QueueBackground,
            CaptureDeferredReply, EnsureGroupContext, source, voice, inboundDocuments,
            (key, m) => _ui.NotifyMessageAdded(key, m), () => _registry.Save());
        _toolNotes = new PluginToolNotes();
        _replyTools = new ReplyToolAvailability(
            plugins,
            _platformPolicies,
            hooks.IsDisposed,
            () => research?.IsReady == true,
            () => approvals?.Capabilities.Catalog ?? BotAgent.Services.Tools.ChatToolCatalog.Builtin);
        _turnContext = new ReplyTurnContext(
            profiles, vibes, stickers, roles, poke, mood, music, research, _inboundMedia, hooks,
            AllowsFeature, (conversation, thinking) => SetThinking(conversation, thinking), contextBindings?.MemoryParticipant,
            profilesPolicy: () => _plugins?.GetContribution<BotAgent.Services.Profiles.IProfilesPolicyContribution>("preset.feature.profiles"),
            conversationPolicy: () => _plugins?.GetContribution<IConversationContribution>("system.conversation"),
            turnContextContributors: () => _plugins?.GetContributions<ITurnContextContributor>() ?? Array.Empty<ITurnContextContributor>(),
            toolNotes: _toolNotes,
            replyTools: _replyTools,
            hostTurnContributors: extraContributors);
        _delivery = new ReplyDelivery(
            hooks, registry, ui, plain, source, stickers, voice, poke, mood, approvals, participation, traces, riskBackoff, AllowsFeature,
            settingsBox: box, platformPolicies: _platformPolicies,
            turnDeliveryContributors: () => _plugins?.GetContributions<ITurnDeliveryContributor>() ?? Array.Empty<ITurnDeliveryContributor>());
        _actions = new ReplyTurnActions(
            box, hooks, _replyTools, research, music, stickers, vibes, approvals, participation, _platformPolicies,
            _delivery, riskBackoff, AllowsFeature, QueueBackground, RequestAcceptedTaskReply, _toolNotes);
        _turnLoop = new AgentTurnLoop(brain, traces, _replyTools);
        _inlineTools = new InlineTurnTools(research, approvals, participation, hooks.Log, plugins, _platformPolicies, hooks.IsDisposed, music, traces);

        _replyGate = new ResizableReplyGate(
            Math.Clamp(box.Current.MaxConcurrentReplies, 1, 16));
    }

    private AppSettings _settings => _box.Current;

    /// <summary>Plugin gate: disabled preset plugin blocks new capability work; no gate = legacy behavior.</summary>
    private bool AllowsFeature(string capability) => _plugins?.Allows(capability) ?? true;

    private bool AllowsTool(string toolId) => _plugins?.AllowsTool(toolId) ?? true;

    /// <summary>Observability for wiring tests: is this preset capability currently enabled?</summary>
    public bool IsCapabilityEnabled(string capability) => AllowsFeature(capability);

    /// <summary>Observability for wiring tests: is this tool currently allowed by the plugin gate?</summary>
    public bool IsToolEnabled(string toolId) => AllowsTool(toolId);

    /// <summary>
    /// Queue non-reply work on the bounded evaluator. No queue = refuse to start unbounded
    /// background work (production wires one in CompositionRoot; tests that do not need
    /// background paths simply never reach here).
    ///
    /// 队列 worker 的执行上下文与入队方不同（<see cref="TurnExecutionContext" /> 为 AsyncLocal）：
    /// 入队时显式捕获轮次上下文、在作业里恢复。少了这一步，发送会走通道路由的默认源回退，
    /// 等于绕过“来源已退休”的拒绝（协议端实例换代后仍往旧源/默认源发）。
    /// </summary>
    private bool QueueBackground(string jobId, string dedupKey, Func<CancellationToken, Task> work)
    {
        if (_background is null)
        {
            _hooks.Log("[Queue] 后台队列未接线，任务未执行: " + jobId);
            return false;
        }

        var capturedTurn = TurnExecutionContext.Capture();
        var source = capturedTurn?.SourceLease;
        if (_hooks.IsDisposed() || source is { IsCurrent: false }) return false;
        if (_source is IPlatformSourceRouter router
            && (source is null || !ReferenceEquals(source.Owner, router)))
        {
            _hooks.Log("[Queue] 缺少可信来源租约或来源不匹配，任务未执行: " + jobId);
            return false;
        }

        if (!_background.TryEnqueue(jobId, dedupKey, async ct =>
            {
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, source?.Lifetime ?? default);
                using var turnScope = TurnExecutionContext.Enter(TurnExecutionContext.ForBackground(capturedTurn, lifetime.Token));
                if (!BotAgent.Services.Memory.MemoryUseScope.CanUse) return;
                if (_hooks.IsDisposed() || source is { IsCurrent: false } || ct.IsCancellationRequested) return;
                await work(lifetime.Token);
            }))
        {
            _hooks.Log("[Queue] 后台任务被拒绝或合并: " + jobId);
            return false;
        }

        return true;
    }

    /// <summary>切换「AI 正在思考」并把状态推给面板（实现在 <see cref="IPanelNotifier.SetThinking" />）。</summary>
    private void SetThinking(BotConversation conversation, bool thinking) => _ui.SetThinking(conversation, thinking);

    private const int MaxHistoryRequestedEntries = 512;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _historyRequested = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _inFlight = new();
    private readonly ResizableReplyGate _replyGate;
    private long _lastGenerationMs;
    /// <summary>日志节流：同一来源的“忽略”类日志最多每分钟一条（否则忙群里会刷爆）。</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _noisyLogAt = new();
    /// <summary>平台中立事件统一入口（强类型 <see cref="PlatformEvent" />，不构造假消息）。</summary>
    public void HandlePlatformEvent(PlatformEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        switch (evt)
        {
            case MessageReceivedEvent msgEvent:
                HandleInbound(msgEvent.CompatibilityMessage ?? ToCompatibilityMessage(msgEvent));
                break;
            case FileUploadedNoticeEvent fileEvent:
                HandleFileUploaded(fileEvent);
                break;
            case MessageRecalledNoticeEvent recallEvent:
                HandleMessageRecalled(recallEvent);
                break;
        }
    }

    private static InboundChatMessage ToCompatibilityMessage(MessageReceivedEvent evt)
    {
        var inbound = evt.Message;
        var conv = inbound.Ref.Conversation;
        var isGroup = conv.Kind == ConversationKind.GroupChat;
        long.TryParse(inbound.Ref.NativeMessageId, CultureInfo.InvariantCulture, out var messageId);
        long.TryParse(inbound.Sender.NativeUserId, CultureInfo.InvariantCulture, out var userId);
        long.TryParse(conv.NativeTargetId, CultureInfo.InvariantCulture, out var targetId);
        long? replyToId = long.TryParse(inbound.ReplyToMessageId, CultureInfo.InvariantCulture, out var rid) ? rid : null;
        long? replySenderId = long.TryParse(inbound.ReplyToSenderId, CultureInfo.InvariantCulture, out var rsid) ? rsid : null;
        var channel = conv.PlatformId switch
        {
            PlatformId.QqOfficial => Channels.Official,
            PlatformId.Feishu => Channels.Feishu,
            PlatformId.Local => Channels.Local,
            _ => Channels.Private
        };
        var lease = PlatformSourceExecution.Current;
        var envelope = lease is not null && lease.IsCurrent && lease.Origin.Trigger == inbound.Ref
            ? new PlatformInboundEnvelope(lease.Origin, inbound, evt.IsReliableIdentity)
            : null;
        return new InboundChatMessage(
            messageId,
            isGroup,
            userId,
            isGroup ? targetId : 0,
            inbound.SenderName,
            inbound.Text,
            inbound.Timestamp,
            inbound.IsMentioned,
            inbound.ImageUrls,
            inbound.MusicShares,
            inbound.SenderRole,
            inbound.SenderTitle,
            replyToId,
            inbound.ReplyToPreviewText,
            replySenderId,
            channel)
        {
            Envelope = envelope,
            IsReliableIdentity = evt.IsReliableIdentity,
            SourceLifetime = evt.SourceLifetime,
            AllowsCommands = inbound.AllowsCommands,
            VoiceAttachments = inbound.VoiceAttachments,
            FileAttachments = inbound.FileAttachments,
            Segments = inbound.Segments,
        };
    }

    private void HandleFileUploaded(FileUploadedNoticeEvent evt)
    {
        if (!_inboundGates.InspectFileUpload(evt)) return;
        var conversation = _registry.GetOrCreateByConversation(evt.Conversation, evt.UploaderName);
        if (conversation is null) return;
        long.TryParse(evt.Uploader.NativeUserId, CultureInfo.InvariantCulture, out var uploaderId);
        long.TryParse(evt.NativeMessageId, CultureInfo.InvariantCulture, out var messageId);
        var filePlugin = DispatchPluginEvent(evt, evt.Conversation);
        var suppressFileReply = evt.SuppressAutoReply || filePlugin.SuppressDefaultReply;
        var appended = new ChatMessage
        {
            Role = MessageRole.Peer,
            SenderName = evt.Conversation.Kind == ConversationKind.GroupChat ? evt.UploaderName : null,
            SenderId = uploaderId,
            Text = $"[文件:{evt.File.FileName}]",
            Timestamp = evt.Timestamp,
            QqMessageId = messageId,
            DirectToBot = !suppressFileReply,
            MentionedBot = !suppressFileReply,
            AllowsCommands = false,
            Segments = [new FileSegment(evt.File.FileName, evt.File.DownloadUrl, evt.File.PlatformFileId, evt.File.SizeBytes)],
        };
        conversation.Append(appended);
        conversation.HasPendingReply = !suppressFileReply;
        _registry.Touch(conversation);
        _ui.NotifyMessageAdded(conversation.SourceKey, appended);
        _registry.Save();
        if (!filePlugin.SuppressDefaultReply)
            _inboundMedia.RegisterFileUploadNotice(conversation, evt, appended);
    }

    public void HandleInbound(InboundChatMessage msg)
    {
        RefreshPacingPolicy();
        var pre = _inboundGates.Inspect(msg with { Text = MessageMarkers.EscapeExternalControlTags(msg.Text) });
        if (pre is null)
        {
            return;   // 被总开关 / 白名单 / 自回显 / 审批命令挡下（或已消费）
        }

        var asideOnly = pre.AsideOnly;
        msg = pre.Message;

        // Reserved explicit controls never enter chat history, profile extraction or Agent parsing.
        var commandContext = new InboundCommandContext(
            msg,
            InboundCommandDispatcher.StripLeadingAtMentions(msg.Text),
            asideOnly);
        if (_commandDispatcher.IsBlockedReserved(commandContext))
            return;
        if (_commandDispatcher.TryDispatch(InboundCommandStage.PreConversation, commandContext))
            return;
        if (PlatformSourceExecution.Current is { } memorySource && msg.Envelope is { } envelope
            && UnifiedMemoryTurn.AttestedContext(envelope) is not null)
            _memoryInbound.GetValue(memorySource, _ => envelope);

        var conversation = _registry.GetOrCreate(msg);
        if (conversation is null)
        {
            _hooks.Log($"入站消息关联会话失败，放弃后续处理（channel={msg.Channel}）");
            return;
        }

        // 本机 Agent 命令（// 开头）：**不进人设路线** —— 它不是一个“插个嘴”，是一个真任务；
        // 也不该被适合度阈值/群冷却/复读守卫那些限流卡住（它们都是为“聊天”设计的）。handoff-4 §31
        if (_commandDispatcher.TryDispatch(InboundCommandStage.PostConversation, commandContext with { Conversation = conversation }))
            return;
        if (DispatchPluginInboundEvent(msg, conversation))
            return;

        // 引用回复：把“在回哪条”标进正文。
        // 以前 reply 段被直接丢掉 → 模型只看到一句“我也是，哈哈”，不知道在回什么，
        // 也认不出“他在回机器人自己上一句”（管理员反馈：识别不了引用回复消息 —— handoff-4 §27）。
        // 2026-09-19：引自己那句的判定不再只看内存表（重启就清空）—— 见 ReplyQuoteContext.Resolve 的 IsSelf。
        var quotedIsSelf = false;
        var quotedResolved = true;
        var messageSegments = msg.Segments;
        if (msg.ReplyToMessageId is not null || msg.ReplyToPreviewText is { Length: > 0 })
        {
            var (quotedName, quotedText, hit, isSelf) = _quotes.Resolve(conversation, msg);
            quotedIsSelf = isSelf;
            quotedResolved = hit;
            var replySeg = new ReplyRefSegment(
                msg.ReplyToMessageId?.ToString(CultureInfo.InvariantCulture),
                string.IsNullOrEmpty(quotedName) ? null : quotedName,
                string.IsNullOrEmpty(quotedText) ? null : quotedText,
                msg.ReplyToSenderId?.ToString(CultureInfo.InvariantCulture),
                isSelf,
                hit);
            messageSegments = BuildReplySegments(messageSegments, replySeg, msg.Text);
            var annot = ReplyAnnotations.BuildReplyAnnotation(quotedName, quotedText);
            if (annot.Length > 0 && !msg.Text.StartsWith(annot, StringComparison.Ordinal))
            {
                // 正文可能是一个空格（只点“回复”不写字）：先 Trim，不然会拼出个尾巴空格
                var body = msg.Text.Trim();
                msg = msg with { Text = body.Length > 0 ? annot + " " + body : annot };
            }

            _hooks.Log($"引用回复：{msg.SenderName} 引用了" +
                    (hit ? $" {quotedName} 的「{TextRules.Shorten(quotedText, 24)}」" : " 一条我这边已看不到的消息（先标“更早的一条”，同时去协议端补原文）"));
        }

        var appended = new ChatMessage
        {
            Role = MessageRole.Peer,
            SenderName = msg.IsGroup ? msg.SenderName : null,
            SenderId = msg.UserId,
            Text = msg.Text,
            Timestamp = msg.Time,
            QqMessageId = msg.MessageId,
            ImageUrls = msg.ImageUrls,
            // 被点名 = @ 了机器人自己，或引用了机器人发的那条（引了自己的话也是“在跟你说话”）
            DirectToBot = !msg.IsGroup || msg.MentionedSelf || quotedIsSelf,
            // 协议风控退避只认可明确 @；普通引用仍可参与正常对话，但不能绕过退避。
            MentionedBot = msg.MentionedSelf,
            AllowsCommands = msg.AllowsCommands,
            Segments = messageSegments,
        };
        if (msg.Envelope is { } rawEnvelope) _messageEnvelopes.AddOrUpdate(appended, rawEnvelope);
        conversation.Append(appended);

        if (!asideOnly)
            _participation.Observe(conversation.SourceKey,
                Services.Participation.ParticipationEvents.ClassifyInbound(msg.IsGroup, appended.DirectToBot));
        conversation.HasPendingReply = !asideOnly;
        _registry.Touch(conversation);
        _ui.NotifyMessageAdded(conversation.SourceKey, appended);
        _registry.Save();

        // 提问路径：有人应了一声就把那条待答问题标记为已答（一次性）。
        // **放在闸门之前**：「有人答了」是一个**事实**，与「机器人要不要回话」是两件事 ——
        // 闸门只该决定后者；否则一条已经有人答过的问题会一直挂在台账上（等它自然过期）。
        // 旁白除外：旁白不是“回答”，不能拿来消费提问。
        if (_settings.EnableQuestions && !asideOnly)
        {
            _approvals.MarkQuestionAnswered(conversation, msg);
        }

        // 引用的原文本地一条都对不上（重启前的旧消息 / 早被清出上下文）→ 后台去协议端按 id 查一次，
        // 查到就把真实原文补写进这条消息。为什么是“事后补”而不是发之前查：网关是在接收循环里
        // 同步调我们的（GetAwaiter().GetResult()），在这里等协议端回包会死锁到超时。
        //
        if (!quotedResolved && msg.ReplyToMessageId is long unresolvedId)
        {
            EnrichQuotedFromProtocolAsync(conversation, appended, unresolvedId, msg.IsGroup, retriggerIfSelf: !appended.DirectToBot);
        }

        // 人物档案（帮助模型认识群友/好友）
        var botUin = _settings.NormalizedUin;
        var isSelfSender = !string.IsNullOrWhiteSpace(botUin) && msg.UserId.ToString() == botUin;
        if (!isSelfSender)
        {
            AppendAttestedProfile(msg, conversation.Name, appended.Seq, conversation.SourceKey);
            if (!asideOnly)
                _observeCommunityInbound?.Invoke(msg, conversation.SourceKey);

            // 群成员身份（群主/管理员/群头衔）：先记下消息事件里带的 role（零成本），
            // 缺头衔或太久没更新时再后台去问协议端（ get_group_member_info 才能拿到自定义头衔）。
            if (msg.IsGroup && AllowsFeature(PluginGate.ProfilesCapability))
            {
                _roles.Remember(msg, conversation.SourceKey);
            }
        }

        _hooks.Log(
            $"收到 {(msg.IsGroup ? $"群{msg.GroupId}" : "私聊")} {msg.SenderName}({msg.UserId}): " +
            $"{(msg.Text.Length > 80 ? msg.Text[..80] + "…" : msg.Text)}" +
            (msg.ImageUrls is { Count: > 0 } ? $" [+{msg.ImageUrls.Count}图]" : string.Empty));

        // 媒体类入站（表情包入库 / 音乐分享 / 语音 STT / 文档解析 / 链接预览）+ 首次群消息补历史：都不阻塞接收线程
        var musicShares = _inboundMedia.RegisterWithHold(conversation, msg, appended, out var holdImmediateReply);

        if (!asideOnly && !holdImmediateReply && musicShares is not { Count: > 0 })
        {
            // 新的“人”发言 = 一次新的运行窗口：单次运行的工具体预算从 0 起算（V3 §9.2）。
            // 机器人自己发的消息不算（否则它每说一句就把自己这一轮的预算洗白了）。
            if (!isSelfSender)
            {
                _approvals.ResetBudget(conversation.SourceKey);
            }

            // Admission, continuation and completion cooldown are owned by the coordinator.
            RequestReply(conversation, msg.MessageId > 0 ? msg.MessageId : null, directInWindow: appended.DirectToBot);
        }
    }

    /// <summary>每个会话最近一次“有人撤回消息”的时间（冷却：连着撤几条时不要每条都评论）。</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _lastRecallAt = new();
    /// <summary>同会话两次“评论撤回”的最小间隔（秒）。</summary>
    private const int RecallCommentCooldownSeconds = 90;
    /// <summary>
    /// 有人撤回了一条消息。
    ///
    /// 为什么不能不管：撤回后群友已经看不到那条了，但机器人手里还有 ——
    /// 不管的话它下一轮会去接一句“群里已经不存在的消息”，或者把撤回的内容
    /// 当成公共信息接着聊（对方会觉得“我明明擦掉了”）。
    /// 做三件事：
    ///   ① 在上下文里把那条标成 <c>[已撤回] 原内容</c>（内容保留，但一眼能看出被收回去了）；
    ///   ② 给模型一次开口的机会（“撤回了啥”是人类最常见的反应），带冷却；
    ///   ③ 提示词里明确：“可以记得，但不要引用/复述/当众开玩笑”。
    /// </summary>
    public void OnMessageRecalled(ChannelRecallEvent recall)
    {
        var platform = recall.Channel switch
        {
            Channels.Official => PlatformId.QqOfficial,
            Channels.Feishu => PlatformId.Feishu,
            Channels.Local => PlatformId.Local,
            _ => PlatformId.QqPrivate
        };
        var scope = recall.Origin?.Driver.AccountScope ?? AccountScope.Legacy;
        var origin = recall.Origin?.Driver is { } driver
            ? new PlatformContext(driver.PlatformId, driver.AccountScope, driver.InstanceId)
            : new PlatformContext(platform, scope);
        var target = recall.IsGroup ? recall.GroupId : recall.UserId;
        var conv = new ConversationId(platform, scope, recall.IsGroup ? ConversationKind.GroupChat : ConversationKind.PrivateChat,
            target.ToString(CultureInfo.InvariantCulture));
        var op = recall.OperatorId > 0 ? new ParticipantId(platform, scope, recall.OperatorId.ToString(CultureInfo.InvariantCulture)) : null;
        var author = recall.UserId > 0 ? new ParticipantId(platform, scope, recall.UserId.ToString(CultureInfo.InvariantCulture)) : null;
        HandleMessageRecalled(new MessageRecalledNoticeEvent(
            origin,
            recall.Time,
            conv,
            recall.MessageId.ToString(CultureInfo.InvariantCulture),
            op,
            author)
        { SourceLifetime = recall.SourceLifetime });
    }

    private void HandleMessageRecalled(MessageRecalledNoticeEvent evt)
    {
        try
        {
            var conversation = _registry.GetOrCreateByConversation(evt.Conversation);
            if (conversation is null)
            {
                return;
            }

            long.TryParse(evt.NativeMessageId, CultureInfo.InvariantCulture, out var recallMessageId);
            long.TryParse(evt.MessageAuthor?.NativeUserId, CultureInfo.InvariantCulture, out var authorId);
            long.TryParse(evt.Operator?.NativeUserId, CultureInfo.InvariantCulture, out var operatorId);

            var key = conversation.SourceKey;
            var recallSuppressed = _registry.AllowsKey(key) && DispatchPluginEvent(evt, evt.Conversation).SuppressDefaultReply;
            var target = conversation.Messages.FirstOrDefault(m => m.QqMessageId == recallMessageId);
            if (target is null)
            {
                _hooks.Log($"[Recall] {conversation.Name}：有一条消息被撤回（id={evt.NativeMessageId}），但它不在当前上下文里");
                return;
            }

            if (target.Recalled)
            {
                return; // 重复事件：已经标过了，也不再评论
            }

            conversation.MarkRecalled(target);
            _registry.Save();
            if (recallSuppressed) return;

            var sender = target.SenderName ?? ResolveDisplayName(conversation, authorId);
            var byOther = operatorId > 0 && operatorId != authorId
                ? $"（由 {ResolveDisplayName(conversation, operatorId)} 撤回）"
                : string.Empty;
            _hooks.Log($"[Recall] {conversation.Name}：{sender} 撤回了一条消息{byOther} —— 原内容（已标进上下文）：{TextRules.Shorten(target.Text, 40)}");

            var now = EngineClock.Now;
            if (_lastRecallAt.TryGetValue(key, out var last) &&
                now - last < TimeSpan.FromSeconds(RecallCommentCooldownSeconds))
            {
                _hooks.Log($"[Recall] 这次不评论（同会话 {RecallCommentCooldownSeconds}s 内已经评论过一次）");
                return;
            }

            _lastRecallAt[key] = now;

            var corrected = conversation.Messages.Any(m =>
                m.Role == MessageRole.Peer &&
                m.SenderId == target.SenderId &&
                m.Seq > target.Seq &&
                !m.Recalled);
            if (corrected)
            {
                _hooks.Log("[Recall] 看起来是手误更正（同一个人随后又发了消息）→ 不给模型开口机会，只标记");
                _registry.Save();
                return;
            }

            _turnContext.RememberRecall(key, $"（刚有人撤回了一条消息：{sender}。上下文里那条已标成 [已撤回]。）");
            _registry.Touch(conversation);

            RequestNoticeReply(conversation);
        }
        catch (Exception ex)
        {
            _hooks.Log("[Recall] 处理撤回事件出错: " + ex.Message);
        }
    }
    /// <summary>从历史消息里找一个人的显示名（昵称/群名片）；找不到就写“成员 <qq>”。</summary>
    public string ResolveDisplayName(BotConversation conversation, long userId)
        => DisplayNames.Of(conversation, userId, _hooks.SelfId());
    /// <summary>会话首次出现时：异步补全真实群名 + 拉取近期历史消息。</summary>
    private void EnsureGroupContext(BotConversation conversation, long groupId)
    {
        if (!_historyRequested.TryAdd(conversation.SourceKey, 0))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var name = await _source.GetGroupNameAsync(groupId);
                if (!string.IsNullOrWhiteSpace(name) && name != conversation.Name)
                {
                    conversation.Name = name!;
                    _registry.Save();
                }
            }
            catch (Exception ex)
            {
                _hooks.Log("[History] 获取群名失败: " + ex.Message);
            }

            if (conversation.HistoryLoaded || _source is not IPlatformHistorySource gateway || !gateway.IsConnected)
            {
                return;
            }

            // 会话已经满了：插入到顶部的旧消息会立刻被裁掉，白调一次协议端接口
            if (conversation.MessageCount >= _settings.MaxMessagesPerConversation)
            {
                conversation.HistoryLoaded = true;
                _hooks.Log($"[History] 群 {groupId} 本地已有 {conversation.MessageCount} 条（达上限），跳过历史补录");
                return;
            }

            try
            {
                var history = await gateway.GetGroupMsgHistoryAsync(groupId, 20);
                if (history.Count == 0)
                {
                    return;
                }

                var restored = new List<ChatMessage>(history.Count);

                // 协议端返回的是**最新在前**，而 MergeHistoryAtTop 要求正序（旧→新）。
                // 不反转的话，补录消息在会话里的先后会颠倒，我的序号分配也会与时间相反。
                for (var i = history.Count - 1; i >= 0; i--)
                {
                    var m = history[i];
                    if (string.IsNullOrWhiteSpace(m.Text))
                    {
                        continue;
                    }

                    restored.Add(new ChatMessage
                    {
                        Role = MessageRole.Peer,
                        SenderName = m.IsGroup ? m.SenderName : null,
                        SenderId = m.UserId,
                        Text = MessageMarkers.EscapeExternalControlTags(m.Text),
                        Timestamp = m.Time,
                        QqMessageId = m.MessageId,
                        ImageUrls = m.ImageUrls
                    });
                }

                var inserted = conversation.MergeHistoryAtTop(restored);
                conversation.HistoryLoaded = true;
                if (inserted > 0)
                {
                    // 历史也写入人物档案
                    var botUin = _settings.NormalizedUin;
                    foreach (var m in restored)
                    {
                        // Never relabel shared protocol history as source-attested profile input.
                        if (_unifiedMemory is not null || m.SenderId is not long uid ||
                            (!string.IsNullOrWhiteSpace(botUin) && uid.ToString() == botUin))
                        {
                            continue;
                        }

                        _profiles.Append(uid.ToString(), m.SenderName ?? string.Empty, m.Text, m.Timestamp, conversation.Name, groupId, m.Seq);
                    }

                    _registry.Save();
                    _hooks.Log($"[History] 群 {groupId} 补入 {inserted} 条历史消息");
                }
            }
            catch (Exception ex)
            {
                _hooks.Log("[History] 拉取群历史失败: " + ex.Message);
            }
        });
    }
    /// <summary>节流日志：同一 key 在窗口内只输出一次（避免忙群里刷爆日志与面板）。</summary>
    public void LogThrottled(string key, string message, int windowSeconds = 60)
    {
        var now = EngineClock.TickCount;

        if (_noisyLogAt.TryGetValue(key, out var last) && now - last < windowSeconds * 1000L)
        {
            return;
        }

        _noisyLogAt[key] = now;

        // 白名单外的来源可能很多：键数量做兵底
        if (_noisyLogAt.Count > 2000)
        {
            _noisyLogAt.Clear();
        }

        _hooks.Log(message);
    }
    /// <summary>巡检已有机会；重复观察不能重新抽签或绕过发送后冷却。</summary>
    public void IdleFallbackTick()
    {
        RefreshPacingPolicy();
        if (_hooks.IsDisposed() || !_settings.AiModeEnabled)
        {
            return;
        }

        // 审批台账周期清理（V3 §9.4：台账要有界，10 分钟节流也在用例里）
        var now = EngineClock.Now;
        _approvals.PruneIfDue(now);
        PruneIdleState(now);

        foreach (var conversation in _registry.Snapshot())
        {
            if (!conversation.HasPendingReply)
            {
                continue;
            }

            conversation.HasPendingReply = false;
            RequestReply(conversation, null);
        }

        TryProactiveSpeak();
    }

    private void PruneIdleState(DateTimeOffset now)
    {
        var recallCutoff = now - TimeSpan.FromSeconds(RecallCommentCooldownSeconds * 2);
        foreach (var pair in _lastRecallAt)
        {
            if (pair.Value <= recallCutoff)
            {
                _lastRecallAt.TryRemove(pair);
            }
        }

        _turnContext.PruneExpiredRecalls(EngineClock.TickCount);
        PrunePacingState(now.UtcDateTime);

        if (_historyRequested.Count > MaxHistoryRequestedEntries)
        {
            var liveKeys = new HashSet<string>(_registry.Snapshot().Select(c => c.SourceKey), StringComparer.Ordinal);
            foreach (var key in _historyRequested.Keys)
            {
                if (!liveKeys.Contains(key))
                {
                    _historyRequested.TryRemove(key, out _);
                }
            }
        }
    }
    private bool DispatchPluginInboundEvent(InboundChatMessage msg, BotConversation conversation)
    {
        if (_pluginEvents is null) return false;
        MessageReceivedEvent ev;
        if (msg.Envelope is { } env)
        {
            var driver = env.Origin.Driver;
            ev = new MessageReceivedEvent(
                new PlatformContext(driver.PlatformId, driver.AccountScope, driver.InstanceId),
                env.Message.Timestamp,
                env.Message,
                env.IsReliableIdentity);
        }
        else if (ConversationIdCodec.TryParse(conversation.SourceKey, out var parsedId))
        {
            var inbound = new InboundMessage(
                new MessageRef(parsedId, msg.MessageId.ToString(CultureInfo.InvariantCulture)),
                new ParticipantId(parsedId.PlatformId, parsedId.AccountScope, msg.UserId.ToString(CultureInfo.InvariantCulture)),
                msg.SenderName,
                msg.Text,
                msg.Time,
                IsMentioned: msg.MentionedSelf);
            ev = new MessageReceivedEvent(new PlatformContext(parsedId.PlatformId, parsedId.AccountScope), msg.Time, inbound);
        }
        else
        {
            return false;
        }
        return DispatchPluginEvent(ev, ev.Message.Ref.Conversation).SuppressDefaultReply;
    }

    private PluginEventDispatchResult DispatchPluginEvent(PlatformEvent evt, ConversationId conversationId)
    {
        if (_pluginEvents is null) return new PluginEventDispatchResult(false, false, Array.Empty<string>());
        var result = _pluginEvents.Dispatch(evt);
        foreach (var reply in result.Replies)
        {
            if (!string.IsNullOrWhiteSpace(reply))
                _sendPluginEventReply?.Invoke(conversationId, reply);
        }
        return result;
    }

    private void AppendAttestedProfile(InboundChatMessage message, string conversationName, long seq, string sourceKey)
    {
        var context = UnifiedMemoryTurn.AttestedContext(message.Envelope);
        var key = _unifiedMemory is null ? message.UserId.ToString()
            : context?.Actor is { } actor
                ? BotAgent.Domain.Memory.LegacyProfileScopeKey.TryCreate(context.Driver, actor, context.Conversation) : null;
        if (key is null) return;
        if (_unifiedMemory is not null && context is not null)
            _recordProfileProvenance?.Invoke(key, context, sourceKey);
        _profiles.Append(key, message.SenderName, message.Text, message.Time,
            message.IsGroup ? conversationName : null, message.IsGroup ? message.GroupId : 0, seq);
    }

    /// <summary>
    /// 引用原文的兜底：本地查不到时去协议端问一次（OneBot get_msg），查到就把真实原文补写进那条消息。
    /// 走有界后台队列：每条未解析引用都可能触发一次协议端查询，确认引用的是机器人时还会补一次回复请求，
    /// 所以必须有容量、超时、取消与停机收口，不能再是 fire-and-forget。
    /// </summary>
    /// <param name="retriggerIfSelf">
    /// 如果补查证明它引用机器人自己的话，将原机会提升为明确请求，不新建普通插话机会。
    /// </param>
    private void EnrichQuotedFromProtocolAsync(
        BotConversation conversation, ChatMessage appended, long quotedId, bool isGroup, bool retriggerIfSelf = false)
    {
        var epoch = CaptureReplyEpoch(conversation);
        var jobId = "quote-enrich:" + conversation.SourceKey + ":" + appended.QqMessageId + ":" + quotedId;
        QueueBackground(jobId, jobId, async ct =>
        {
            try
            {
                var (text, senderId) = await _source.GetMessageInfoAsync(quotedId, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                if (string.IsNullOrWhiteSpace(text))
                {
                    _hooks.Log($"引用原文兜底：协议端取不到 #{quotedId} 的原文（保持“更早的消息”）");
                    return;
                }

                var botUin = _settings.NormalizedUin;
                var isSelf = !string.IsNullOrWhiteSpace(botUin) && senderId > 0 && senderId.ToString() == botUin;
                bool rewritten;
                lock (_quoteEnrichLock)
                {
                    // 期间可能已经被补过（或被裁剪），只认“还是那句更早的消息”的情况。
                    // 注意文字要与 BuildReplyAnnotation 的兜底原文完全一致：以前写成“更早的一条”，
                    // 顺序反了永远不匹配 —— 补写静默失效（2026-09-19 踩过）。
                    if (appended.Text is null || !appended.Text.Contains("已经看不到原文"))
                    {
                        return;
                    }

                    var body = appended.Text;
                    var close = body.IndexOf(']');
                    if (close >= 0 && body.StartsWith("[回复", StringComparison.Ordinal))
                    {
                        body = body[(close + 1)..].Trim();
                    }

                    var annot = ReplyAnnotations.BuildReplyAnnotation(isSelf ? "你" : "某人", text);
                    var resolvedSegments = ResolveReplySegment(appended.Segments, isSelf ? "你" : "某人", text, isSelf);
                    rewritten = conversation.RewriteMessage(
                        appended,
                        body.Length > 0 ? annot + " " + body : annot,
                        resolvedSegments);
                }

                if (!rewritten)
                {
                    _hooks.Log($"引用原文兜底：取到了 #{quotedId} 的原文，但那条已经被裁出窗口（跳过）");
                    return;                      // 那条已经被裁出窗口了，没什么可补的
                }

                _ui.NotifyMessageAdded(conversation.SourceKey, appended);
                _registry.Save();
                _hooks.Log($"引用原文兜底：从协议端取到 #{quotedId} 的原文（{(isSelf ? "我发的" : "别人发的")}「{TextRules.Shorten(text, 24)}」）");

                if (!isSelf || !retriggerIfSelf)
                {
                    return;
                }

                if (!IsReplyEpochCurrent(conversation, epoch)) return;
                appended.DirectToBot = true;
                _participation.Observe(conversation.SourceKey,
                    Services.Participation.ParticipationEvents.ClassifyInbound(isGroup, directToBot: true));
                RequestReplyInEpoch(conversation, appended.QqMessageId, false, true, epoch);
            }
            catch (OperationCanceledException)
            {
                // 停机/超时取消：不是失败，也不该补写引用。
            }
            catch (Exception ex)
            {
                _hooks.Log("引用原文兜底失败（不影响聊天）：" + ex.Message);
            }
        });
    }

    private readonly object _quoteEnrichLock = new();

    private static IReadOnlyList<MessageSegment> BuildReplySegments(
        IReadOnlyList<MessageSegment>? existing,
        ReplyRefSegment replySegment,
        string? rawText)
    {
        var list = new List<MessageSegment> { replySegment };
        if (existing is { Count: > 0 })
        {
            foreach (var seg in existing)
            {
                if (seg is ReplyRefSegment) continue;
                if (seg is TextSegment t && !t.IsAside && string.IsNullOrWhiteSpace(t.Text)) continue;
                list.Add(seg);
            }
        }
        else if (!string.IsNullOrWhiteSpace(rawText))
        {
            list.Add(new TextSegment(rawText.Trim()));
        }

        return list.AsReadOnly();
    }

    private static IReadOnlyList<MessageSegment>? ResolveReplySegment(
        IReadOnlyList<MessageSegment>? existing,
        string senderName,
        string quotedText,
        bool isSelf)
    {
        if (existing is not { Count: > 0 }) return existing;
        var updated = new List<MessageSegment>(existing.Count);
        var replaced = false;
        foreach (var seg in existing)
        {
            if (!replaced && seg is ReplyRefSegment r)
            {
                updated.Add(r with
                {
                    QuotedSenderName = senderName,
                    QuotedPreviewText = quotedText,
                    IsSelf = isSelf,
                    IsResolved = true
                });
                replaced = true;
            }
            else
            {
                updated.Add(seg);
            }
        }

        return updated.AsReadOnly();
    }
}

/// <summary>
/// 回复主链要用到的宿主能力（由 BotAgentHost 提供实现）。
/// 全是回调而不是接口实现，是为了让宿主那边**一个方法都不新增**：接线只写在构造函数的参数里。
/// </summary>
/// <param name="Log">普通运行日志（写文件 + 推面板）。</param>
/// <param name="SelfId">登录的 QQ 号（0 = 未知）。</param>
/// <param name="IsDisposed">宿主是否已经在收摊（兜底轮询要看它，收摊中不再补请求）。</param>
public readonly record struct ReplyHooks(
    Action<string> Log,
    Func<long> SelfId,
    Func<bool> IsDisposed);
