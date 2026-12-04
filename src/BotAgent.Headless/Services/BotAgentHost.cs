using System.Globalization;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;
using BotAgent.Services.Conversations;
using BotAgent.Services.Ops;
using BotAgent.Services.Panel;
using BotAgent.Services.Poke;
using BotAgent.Services.Qq;
using BotAgent.Services.Reply;
using BotAgent.Services.Stickers;

namespace BotAgent.Services;

/// <summary>
/// 机器人主控（headless 版 Agent 循环）：
/// **只管"一次回复这件事"的宿主那一侧** —— 订阅 <see cref="IPlatformEventBus" /> 事件总线、
/// 将入站消息/文件/撤回与戳一戳分发至用例层、经能力端口确认自账号身份，以及代发（面板输入框那一路）。
/// </summary>
public sealed class BotAgentHost : IDisposable
{
    private readonly IPlatformEventBus _eventBus;
    private readonly IModelClient _brain;
    private readonly PanelNotifier _ui;
    private readonly ConversationRegistry _registry;
    private readonly ReplyPipeline _reply;
    private readonly BotScheduler _scheduler;
    private readonly PokeUseCase _poke;
    private readonly StickerService _stickers;
    private readonly BotIdentity _identity;
    private readonly BotLifetime _lifetime;

    public BotAgentHost(
        IPlatformEventBus eventBus,
        IModelClient brain,
        PanelNotifier ui,
        ConversationRegistry registry,
        ReplyPipeline reply,
        BotScheduler scheduler,
        PokeUseCase poke,
        StickerService stickers,
        BotIdentity identity,
        BotLifetime lifetime)
    {
        _eventBus = eventBus;
        _brain = brain;
        _ui = ui;
        _registry = registry;
        _reply = reply;
        _scheduler = scheduler;
        _poke = poke;
        _stickers = stickers;
        _identity = identity;
        _lifetime = lifetime;
    }

    public void Start()
    {
        _eventBus.EventReceived += OnPlatformEvent;
        RestoreConversations();
        _scheduler.Start();
    }

    public void Dispose()
    {
        if (!_lifetime.MarkDisposed()) return;
        _eventBus.EventReceived -= OnPlatformEvent;
        _scheduler.Stop();
        _reply.Shutdown();
        _stickers.Dispose();
    }

    /// <summary>以机器人身份向会话发送一条消息（面板输入框那一路，统一经出站装饰器链）。</summary>
    public async Task<bool> SendAsBotAsync(string sourceKey, string text)
    {
        text = text.Trim();
        if (text.Length == 0) return false;
        var conversation = _registry.Find(sourceKey);
        if (conversation is null || !_registry.AllowsKey(sourceKey)
            || !ConversationIdCodec.TryParse(sourceKey, out var conversationId))
            return false;
        var messenger = _eventBus.ResolveMessenger(conversationId);
        if (messenger is null || !(_eventBus.Registry.GetAdapter(messenger.Context)?.IsConnected ?? false))
            return false;
        var result = await messenger.SendAsync(
            messenger.Context,
            new OutboundMessage(conversationId, text) { SourceKey = sourceKey, DirectAddress = true, AuditTag = "panel" });
        if (result.IsSuccess)
        {
            long? msgId = long.TryParse(result.MessageId, CultureInfo.InvariantCulture, out var parsed) && parsed > 0 ? parsed : null;
            conversation.Append(new ChatMessage { Role = MessageRole.Self, Text = text, Timestamp = Clock.Now, QqMessageId = msgId });
            _registry.Touch(conversation);
            _ui.NotifyMessageAdded(conversation.SourceKey, conversation.Messages[^1]);
            _registry.Save();
        }
        return result.IsSuccess;
    }

    private void OnPlatformEvent(PlatformEvent evt)
    {
        try
        {
            switch (evt)
            {
                case MessageReceivedEvent:
                case FileUploadedNoticeEvent:
                case MessageRecalledNoticeEvent:
                    _reply.HandlePlatformEvent(evt);
                    break;
                case PokeNoticeEvent poke:
                    _poke.OnPokeNotice(poke);
                    break;
                case ConnectionStateEvent conn:
                    OnConnectionChanged(conn);
                    break;
            }
        }
        catch (Exception ex)
        {
            EmitLog("处理平台事件异常: " + ex.Message);
        }
    }

    private void OnConnectionChanged(ConnectionStateEvent evt)
    {
        EmitLog(evt.IsConnected ? $"{evt.Origin.PlatformId} 已连接（协议端在线）" : $"{evt.Origin.PlatformId} 连接断开，等待重连…");
        if (!evt.IsConnected) _scheduler.ResetAccountState();
        _ui.NotifyStateChanged();
        if (evt.IsConnected) _ = RefreshSelfIdAsync(evt.Origin);
    }

    /// <summary>连接后经能力端口向对应平台确认登录号，用于 @ 识别与身份注入（零具体网关强转）。</summary>
    private async Task RefreshSelfIdAsync(PlatformContext origin)
    {
        try
        {
            var adapter = _eventBus.Registry.GetAdapter(origin);
            var identityProvider = adapter is not null
                ? adapter.GetCapability<IPlatformSelfIdentityProvider>()
                : _eventBus.Registry.GetCapability<IPlatformSelfIdentityProvider>();
            if (identityProvider is null) return;

            await Clock.Delay(1500);
            var id = await identityProvider.GetSelfIdAsync();
            if (id is > 0)
            {
                _identity.Set(id.Value);
                identityProvider.SelfIdHint = id.Value;
                _brain.BotIdentity = id.Value.ToString(CultureInfo.InvariantCulture);
                EmitLog($"登录账号确认：QQ {id.Value}");
            }

            await _scheduler.CheckAccountOnlineAsync();
        }
        catch (Exception ex)
        {
            EmitLog("获取登录账号失败: " + ex.Message);
        }
    }

    private void RestoreConversations()
    {
        _registry.Restore();
        foreach (var conversation in _registry.Snapshot())
        {
            _reply.MarkHistoryPending(conversation.SourceKey);
        }
    }

    private void EmitLog(string message) => _ui.EmitLog(message);
}
