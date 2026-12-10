extern alias StorageModule;

using BotAgent.Domain.Configuration;
using System.Collections.Immutable;
using StorageSecrets = StorageModule::BotAgent.Adapters.Persistence.SecretsStore;
using ConfigurationModule = StorageModule::BotAgent.Storage;
using ConfigurationBridge = StorageModule::BotAgent.Storage.ConfigurationStorageBridge;
using BotAgent.Adapters.Persistence;
using BotAgent.Adapters.Panel;
using BotAgent.Adapters.Panel.Zba;
using BotAgent.Adapters.Model;
using BotAgent.Adapters.Platforms;
using BotAgent.Adapters.Platforms.Feishu;
using BotAgent.Domain.Qq;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Model;
using BotAgent.Services.Platforms;
using BotAgent.Services.Resilience;
using BotAgent.Services;
using BotAgent.Services.Agent;
using BotAgent.Services.NapCat;
using BotAgent.Services.Official;
using BotAgent.Services.OneBot;
using BotAgent.Services.Ops;
using BotAgent.Services.Qq;
using BotAgent.Services.Stickers;
using BotAgent.Services.Voice;
using BotAgent.Services.Links;
using BotAgent.Services.Local;
using BotAgent.Services.Music;
using BotAgent.Services.Net;
using BotAgent.Services.Reply;
using BotAgent.Services.Conversations;
using BotAgent.Services.Poke;
using BotAgent.Services.Permissions;
using BotAgent.Services.Participation;
using BotAgent.Services.Panel;
using BotAgent.Services.Settings;
using BotAgent.Services.Plugins;
using BotAgent.Services.Evaluation;
using BotAgent.Services.Mcp;
namespace BotAgent.Host;

internal static partial class CompositionRoot
{
    /// <summary>
    /// 会话被删 → 把它在各台账里的痕迹一起清掉（回复冷却 / 待回复队列 / 参与 / 审批），
    /// 并按老样子记一条日志 + 再通知一次面板。订阅必须在 reply 与 settingsHotReload 都建好之后；
    /// 顺序与以前 BotAgentHost.DeleteConversation 逐字一致（注册表内部那次 ConversationsChanged 仍然先发）。
    /// </summary>
    private static void BindConversationDeletion(ConversationRegistry registry, ReplyPipeline reply,
        SettingsHotReload settingsHotReload, PanelNotifier ui, PluginManager plugins,
        Services.Documents.DocumentHostPortsAdapter? documentPorts = null,
        Services.Knowledge.KnowledgeHostPortsAdapter? knowledgePorts = null,
        Services.Memory.ScopedCommunityMemoryService? communityMemory = null,
        Services.Profiles.AttestedProfileProvenanceRegistry? profileProvenance = null,
        Services.Scheduler.IScheduledJobStore? scheduledJobStore = null,
        BotAgent.Engine.Scheduler.ScheduledJobRunner? scheduledRunner = null,
        Services.Todo.PersonalTodoHostPortsAdapter? todoPorts = null)
    {
        var listeners = new object?[]
            {
                reply,
                settingsHotReload,
                documentPorts,
                todoPorts,
                communityMemory,
                profileProvenance,
            }
            .OfType<IConversationDeletionListener>()
            .ToList();
        if (knowledgePorts is not null)
        {
            listeners.Add(new DelegateConversationDeletionListener(key =>
            {
                // Avoid double ClearScope when active preset.feature.knowledge 2.0.0 handles lifecycle deletion.
                if (!plugins.TryGetContribution<BotAgent.Domain.Plugins.IConversationLifecycleContribution>("preset.feature.knowledge", out _))
                    knowledgePorts.OnConversationDeleted(key);
            }));
        }
        if (scheduledJobStore is not null)
        {
            listeners.Add(new DelegateConversationDeletionListener(key =>
            {
                scheduledJobStore.DisableByScope(key, BotAgent.Adapters.Time.Clock.UtcNow.ToUnixTimeSeconds());
                scheduledRunner?.NotifyScheduleChanged();
            }));
        }
        listeners.Add(new PluginConversationDeletionListener(plugins));
        var dispatcher = new ConversationDeletionDispatcher(listeners, plugins);

        registry.Deleted += conversation =>
        {
            dispatcher.Dispatch(conversation.SourceKey);
            ui.EmitLog($"已删除会话 {conversation.Name}");
            ui.NotifyConversationsChanged();
        };
    }

    /// <summary>
    /// ⑥ 装配阶段六：回复主链、调度、配置热更新扇出与宿主（#110 第 2 步拆出）。
    ///
    /// 回复链要用到前面所有用例；建好之后才把"戳一戳请求一轮回复"这条边接上。
    /// 热更新扇出排在回复链与调度之后（它要重建两者的注意力），宿主排在最后（它持有全部组件）。
    /// </summary>
    private static void AssembleReply(Assembly a)
    {
        var pluginEvents = new PluginEventDispatcher(
            a.Plugins,
            allowsMessageText: _ => false,
            log: a.Ui.EmitLog,
            allowsMetadata: id => a.PluginRuntime.HasDeclaredPermission(id, BotAgent.Domain.Plugins.PluginEventPermissions.Metadata));

        // 回复主链（要用到上面所有用例）→ 建好之后把"戳一戳请求一轮回复"这条边接上
        a.Reply = new ReplyPipeline(a.Box, a.Source, a.Brain, a.Profiles, a.Registry, a.Ui, a.Whitelist, a.Approvals,
            a.Participation, a.Poke, a.Vibes, a.Roles, a.OwnLedger, a.AgentCmds, a.Plain, a.Stickers, a.Voice, a.Music,
            a.Research, a.Links, a.Mood,
            new ReplyHooks(
                Log: a.Ui.EmitLog,
                SelfId: () => a.Identity.SelfId,
                IsDisposed: () => a.Lifetime.IsDisposed),
            a.Traces, a.RiskBackoff,
            usage: a.Usage,
            platformPolicies: a.PlatformPolicies,
            inboundDedup: a.InboundDedup,
            plugins: a.PluginGate,
            background: a.Background,
            replyPolicies: new PluginReplyPolicies(a.Plugins),
            inboundDocuments: a.DocumentPorts,
            accessRoles: a.AccessRoles,
            commandDispatcher: new InboundCommandDispatcher(
            [
                new DelegateInboundCommandHandler(200, ctx => a.MemoryCommands.TryHandle(ctx.Message)),
                new DelegateInboundCommandHandler(210, ctx => a.KnowledgeCommands.TryHandle(ctx.Message)),
                new DelegateInboundCommandHandler(220, ctx => a.SchedulerCommands.TryHandle(ctx.Message)),
                new DelegateInboundCommandHandler(230, ctx => a.TodoCommands.TryHandle(ctx.Message)),
                new DelegateInboundCommandHandler(240, ctx => a.IdentityCommands.TryHandle(ctx.Message)),
                new PluginCommandBridge(
                    a.Plugins,
                    (msg, text) => _ = SendPluginOutboundReplyAsync(
                        a.EventBus, a.PlatformPolicies, msg, PlatformSourceExecution.Current, text, a.Ui.EmitLog),
                    a.Ui.EmitLog),
            ]),
            contextBindings: new ReplyContextBindings(
                UnifiedMemory: a.UnifiedMemory,
                MemoryParticipant: MemoryParticipant,
                RecordProfileProvenance: a.ProfileProvenance.Record,
                ObserveCommunityInbound: (m, sk) =>
                {
                    a.KnowledgePorts.ObserveSourceContext(m, sk);
                    a.TodoPorts.ObserveSourceContext(m, sk);
                    a.CommunityMemory.ObserveInbound(m, sk);
                },
                HostTurnContributors: [a.CommunityMemory],
                PluginEvents: pluginEvents,
                SendPluginEventReply: (conversationId, text) => _ = SendPluginOutboundReplyByIdAsync(
                    a.EventBus, a.PlatformPolicies, conversationId, PlatformSourceExecution.Current, text, a.Ui.EmitLog)));
        a.Poke.RequestReply = conversation => a.Reply.RequestReply(conversation, null);
        if (a.UnifiedMemory is not null)
        {
            a.UnifiedMemory.Invalidated += _ =>
            {
                foreach (var conv in a.Registry.Snapshot())
                    a.Reply.ClearToolNotes(conv.SourceKey);
            };
        }

        // 后台巡检（静默兜底 / 画像巡检 / 表情包巡检 / 账号在线探测）
        a.Scheduler = new BotScheduler(a.Box, a.Source, a.Profiles, a.Brain, a.Reply, a.Stickers, a.Ui,
            new BotSchedulerHooks(Log: a.Ui.EmitLog, IsDisposed: () => a.Lifetime.IsDisposed),
            a.PluginGate.Allows, unifiedMemory: a.UnifiedMemory, plugins: a.Plugins,
            allowAttestedSummary: () => ReadDeclaredBool(a.PluginRuntime.TryReadEffectiveValues("preset.feature.profiles"), "allowAttestedSummary"),
            profileProvenance: a.ProfileProvenance);
        a.PluginServices.RegisterForPlugin<BotAgent.Services.Profiles.IProfilesHostPorts>("preset.feature.profiles", a.Scheduler.CreateProfilesHostPorts());

        // 配置热更新的扇出（面板保存设置 / 一键部署记住产物地址）：顺序在它内部，见 SettingsHotReload
        a.HotReload = new SettingsHotReload(a.Box, a.SettingsStore, a.Approvals, a.Participation, a.Whitelist,
            a.AgentCmds, a.Brain, a.Reply, a.Scheduler, a.Registry, a.Ui);

        // 会话被删 → 把它在各台账里的痕迹一起清掉，见 BindConversationDeletion
        BindConversationDeletion(a.Registry, a.Reply, a.HotReload, a.Ui, a.Plugins,
            a.DocumentPorts, a.KnowledgePorts, a.CommunityMemory, a.ProfileProvenance,
            a.ScheduledJobStore, a.ScheduledJobs, a.TodoPorts);

        // 图片地址过期（QQ 的 rkey 有时效）时的重签通道：下载器 → 协议端 get_msg
        // （**只在这里接一次** —— 它与配置无关，不再是"每次保存设置都重接一遍"）
        a.Brain.RefreshImageUrls = (messageId, ct) => a.Source.RefreshImageUrlsAsync(messageId, ct);

        a.Agent = new BotAgentHost(a.EventBus, a.Brain, a.Ui, a.Registry, a.Reply, a.Scheduler, a.Poke, a.Stickers,
            a.Identity, a.Lifetime);

        // 启动自述（"AI=开/关、两份名单、模型、表情包库…"）：它读的就是上面这些件
        a.BootReport = new BootReport(a.Box, a.Whitelist, a.Stickers);
    }

    private static Task SendPluginOutboundReplyAsync(
        IPlatformEventBus eventBus,
        IPlatformPolicyResolver platformPolicies,
        InboundChatMessage msg,
        PlatformSourceLease? lease,
        string reply,
        Action<string> log)
    {
        if (string.IsNullOrWhiteSpace(reply)) return Task.CompletedTask;
        BotAgent.Domain.Messaging.ConversationId? conversationId = msg.Envelope is { } env
            ? env.Message.Ref.Conversation
            : BotAgent.Domain.Messaging.ConversationIdCodec.TryParse(
                Channels.Key(msg.Channel, msg.IsGroup, msg.IsGroup ? msg.GroupId : msg.UserId), out var parsed)
                ? parsed
                : null;
        if (conversationId is null)
        {
            log("[SPI2] command reply skipped: invalid_conversation_scope");
            return Task.CompletedTask;
        }
        return SendPluginOutboundReplyByIdAsync(eventBus, platformPolicies, conversationId, lease, reply, log);
    }

    private static async Task SendPluginOutboundReplyByIdAsync(
        IPlatformEventBus eventBus,
        IPlatformPolicyResolver platformPolicies,
        BotAgent.Domain.Messaging.ConversationId conversationId,
        PlatformSourceLease? lease,
        string reply,
        Action<string> log)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(reply)) return;
            if (lease is not null && !lease.IsCurrent) return;
            using var scope = PlatformSourceExecution.Enter(lease);
            var messenger = eventBus.ResolveMessenger(conversationId);
            if (messenger is null)
            {
                log("[SPI2] outbound reply skipped: messenger_unavailable");
                return;
            }
            if (platformPolicies.Resolve(messenger.Context).Feature("text", globallyEnabled: true) is { Enabled: false } blocked)
            {
                log($"[SPI2] outbound reply blocked: {blocked.ReasonCode}");
                return;
            }
            var sourceKey = BotAgent.Domain.Messaging.ConversationIdCodec.Encode(conversationId);
            var result = await messenger.SendAsync(
                messenger.Context,
                new BotAgent.Domain.Messaging.OutboundMessage(conversationId, reply)
                {
                    SourceKey = sourceKey,
                    DirectAddress = true,
                    AuditTag = "plugin-spi2",
                }).ConfigureAwait(false);
            if (!result.IsSuccess)
                log($"[SPI2] outbound reply rejected: {result.ReasonCode ?? "delivery_failed"}");
        }
        catch (Exception error)
        {
            log($"[SPI2] outbound reply failed: {error.Message}");
        }
    }
}
