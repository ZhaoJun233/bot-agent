using BotAgent.Domain.Conversation;
using System.Globalization;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;
using BotAgent.Services.OneBot;
using BotAgent.Services.Qq;
using BotAgent.Services.Platforms;

namespace BotAgent.Adapters.Platforms;

/// <summary>
/// 将既有 <see cref="IChatChannelSource"/> 包装为平台中立的 <see cref="IPlatformAdapter"/> 与 <see cref="IPlatformMessenger"/>。
/// </summary>
public sealed class ChannelSourcePlatformAdapter : IPlatformAdapter, IPlatformMessenger, IPlatformInboundChatSource, IPlatformSourceBinding, IDisposable
{
    private readonly IChatChannelSource _source;
    private int _disposed;
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    private readonly PlatformOperationLifetime _operations = new();
    private readonly object _subscriptions = new();
    private bool _attached = true;

    public ChannelSourcePlatformAdapter(
        IChatChannelSource source,
        PlatformContext context,
        PlatformCapabilities capabilities,
        string displayName,
        string tag)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        Context = context ?? throw new ArgumentNullException(nameof(context));
        if (string.IsNullOrWhiteSpace(context.PlatformId) || string.IsNullOrWhiteSpace(context.AccountScope)
            || context.InstanceId is null || (context.InstanceId.Length > 0 && string.IsNullOrWhiteSpace(context.InstanceId)))
            throw new ArgumentException("invalid_platform_context", nameof(context));
        Capabilities = capabilities ?? throw new ArgumentNullException(nameof(capabilities));
        DisplayName = displayName;
        Tag = tag;

        _source.MessageReceived += OnMessageReceived;
        _source.Poked += OnPoked;
        _source.MessageRecalled += OnMessageRecalled;
        _source.ConnectionChanged += OnConnectionChanged;
        if (_source is IPlatformEventSource eventSource)
            eventSource.PlatformEventReceived += OnPlatformEvent;
    }

    public PlatformContext Context { get; }
    public IChatChannelSource Source => _source;

    public string DisplayName { get; }

    public string Tag { get; }

    public bool IsConnected => !IsDisposed && _operations.IsActive && _source.IsConnected;

    public PlatformCapabilities Capabilities { get; }

    private string? _lastErrorCode;
    public string? LastErrorCode => _source.LastErrorCode ?? _lastErrorCode;

    public event Action<InboundMessage>? InboundReceived;
    public event Action<InboundChatMessage, InboundMessage>? RichInboundReceived;

    public event Action<bool>? ConnectionChanged;

    public event Action<PlatformEvent>? EventReceived;

    public T? GetCapability<T>() where T : class => (this as T) ?? (_source as T);

    public async Task<DeliveryResult> SendAsync(
        PlatformContext context,
        OutboundMessage message,
        CancellationToken ct = default)
    {
        if (context is null || message is null || message.Target is null)
        {
            return DeliveryResult.Rejected("bad_request");
        }
        using var operation = _operations.TryEnter(ct);
        if (IsDisposed || operation is null) return DeliveryResult.Rejected("source_unavailable");
        ct = operation.Token;
        ct.ThrowIfCancellationRequested();

        var expectedPlatform = PlatformId.Normalize(Context.PlatformId);
        if (!string.Equals(PlatformId.Normalize(context.PlatformId), expectedPlatform, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(PlatformId.Normalize(message.Target.PlatformId), expectedPlatform, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(context.AccountScope, Context.AccountScope, StringComparison.Ordinal)
            || !string.Equals(context.InstanceId, Context.InstanceId, StringComparison.Ordinal)
            || !string.Equals(message.Target.AccountScope, Context.AccountScope, StringComparison.Ordinal))
        {
            _lastErrorCode = "context_mismatch";
            return DeliveryResult.Rejected("context_mismatch");
        }
        if (message.Target.Kind is not (ConversationKind.GroupChat or ConversationKind.PrivateChat)
            || !string.IsNullOrEmpty(message.Target.ThreadId))
            return DeliveryResult.Rejected("unsupported_target");

        if (!TryResolveTargetId(message.Target, out var targetId))
        {
            _lastErrorCode = "invalid_target_id";
            return DeliveryResult.Rejected("invalid_target_id");
        }

        var isGroup = message.Target.Kind == ConversationKind.GroupChat;
        if (isGroup ? !Capabilities.SupportsGroup : !Capabilities.SupportsDirect)
            return DeliveryResult.Rejected("unsupported_target");

        var plan = MessageSegmentDegrader.Plan(message, Capabilities);
        long? replyToId = long.TryParse(plan.ReplyToMessageId, out var parsedReply) && parsedReply > 0 ? parsedReply : null;

        var (mediaError, deliveredMedia) = await DispatchPlannedMediaAsync(isGroup, targetId, plan, replyToId, ct).ConfigureAwait(false);
        if (mediaError is not null)
            return mediaError;

        if (string.IsNullOrWhiteSpace(plan.Text))
        {
            if (deliveredMedia is not null)
                return ApplyDegradation(deliveredMedia, plan.DegradationReasons);
            return plan.IsDegraded
                ? DeliveryResult.Rejected(plan.DegradationReasons[0])
                : DeliveryResult.Rejected("empty_content");
        }

        if (!Capabilities.SupportsText) return DeliveryResult.Rejected("text_unsupported");
        var sendRes = await _source.SendTextAsync(isGroup, targetId, plan.Text, ct, replyToId).ConfigureAwait(false);
        var delivery = sendRes.Delivery ?? (sendRes.Ok
            ? DeliveryResult.Ok(sendRes.MessageId > 0 ? sendRes.MessageId.ToString(CultureInfo.InvariantCulture) : null)
            : DeliveryResult.Transient("send_failed"));
        if (!delivery.IsSuccess)
        {
            _lastErrorCode = delivery.ReasonCode;
            return deliveredMedia is null ? delivery
                : new(DeliveryStatus.PartialSuccess, deliveredMedia.MessageId, delivery.ReasonCode);
        }

        _lastErrorCode = null;
        return ApplyDegradation(delivery, plan.DegradationReasons);
    }

    private bool TryResolveTargetId(ConversationId target, out long targetId)
    {
        if (long.TryParse(target.NativeTargetId, out targetId) && targetId > 0)
            return true;
        if (_source is IOfficialTargetMap official && official.TryGetTargetAlias(target, out targetId) && targetId > 0)
            return true;
        targetId = 0;
        return false;
    }

    private async Task<(DeliveryResult? Terminal, DeliveryResult? Delivered)> DispatchPlannedMediaAsync(
        bool isGroup, long targetId, OutboundSegmentPlan plan, long? replyToId, CancellationToken ct)
    {
        DeliveryResult? deliveredMedia = null;
        if (!string.IsNullOrWhiteSpace(plan.VoiceUrl))
        {
            var voice = await _source.SendVoiceWithReceiptAsync(isGroup, targetId, plan.VoiceUrl!, ct).ConfigureAwait(false);
            var receipt = voice.Delivery ?? (voice.Ok ? DeliveryResult.Ok() : DeliveryResult.Transient("voice_failed"));
            if (!receipt.IsSuccess) { _lastErrorCode = receipt.ReasonCode; return (receipt, null); }
            deliveredMedia = receipt;
        }

        if (plan.ImageData is { Length: > 0 })
        {
            var image = await _source.SendImageWithReceiptAsync(isGroup, targetId, plan.ImageData, ct, replyToId).ConfigureAwait(false);
            var receipt = image.Delivery ?? (image.Ok ? DeliveryResult.Ok() : DeliveryResult.Transient("image_failed"));
            if (!receipt.IsSuccess)
            {
                _lastErrorCode = receipt.ReasonCode;
                return (deliveredMedia is null ? receipt : new(DeliveryStatus.PartialSuccess, deliveredMedia.MessageId, receipt.ReasonCode), null);
            }
            deliveredMedia = receipt;
        }

        if (plan.MusicCard is { } mc)
        {
            var music = await _source.SendMusicWithReceiptAsync(isGroup, targetId, mc.Platform, mc.SongId, mc.Title ?? string.Empty, ct).ConfigureAwait(false);
            var receipt = music.Delivery ?? (music.Ok ? DeliveryResult.Ok() : DeliveryResult.Transient("music_failed"));
            if (!receipt.IsSuccess)
            {
                _lastErrorCode = receipt.ReasonCode;
                return (deliveredMedia is null ? receipt : new(DeliveryStatus.PartialSuccess, deliveredMedia.MessageId, receipt.ReasonCode), null);
            }
            deliveredMedia = receipt;
        }

        return (null, deliveredMedia);
    }

    private static DeliveryResult ApplyDegradation(DeliveryResult receipt, IReadOnlyList<string> reasons)
        => reasons.Count == 0
            ? receipt
            : DeliveryResult.Degraded(receipt.MessageId, string.Join(",", reasons));

    public async Task<(string? Text, string? SenderId)> GetQuotedMessageAsync(
        MessageRef messageRef,
        CancellationToken ct = default)
    {
        using var operation = _operations.TryEnter(ct);
        if (IsDisposed || operation is null || messageRef is null || !Capabilities.SupportsQuote)
        {
            return (null, null);
        }
        ct = operation.Token;

        var expectedPlatform = PlatformId.Normalize(Context.PlatformId);
        if (!string.Equals(PlatformId.Normalize(messageRef.Conversation.PlatformId), expectedPlatform, StringComparison.Ordinal)
            || !string.Equals(messageRef.Conversation.AccountScope, Context.AccountScope, StringComparison.Ordinal))
        {
            return (null, null);
        }

        if (!long.TryParse(messageRef.NativeMessageId, out var msgId) || msgId <= 0)
        {
            return (null, null);
        }

        var (text, senderId) = await _source.GetMessageInfoAsync(msgId, ct).ConfigureAwait(false);
        return (text, senderId > 0 ? senderId.ToString() : null);
    }

    private void OnMessageReceived(InboundChatMessage msg)
    {
        using var operation = _operations.TryEnter(CancellationToken.None);
        if (IsDisposed || operation is null || msg.MessageId <= 0 || msg.UserId <= 0 || (msg.IsGroup && msg.GroupId <= 0)) return;
        if (PlatformId.Normalize(Context.PlatformId) == PlatformId.QqOfficial && msg.IsReliableIdentity != true)
        {
            _lastErrorCode = "identity_unverified";
            return;
        }
        if (_lastErrorCode == "identity_unverified") _lastErrorCode = null;
        var kind = msg.IsGroup ? ConversationKind.GroupChat : ConversationKind.PrivateChat;
        var nativeTarget = (msg.IsGroup ? msg.GroupId : msg.UserId).ToString(CultureInfo.InvariantCulture);
        var convId = new ConversationId(Context.PlatformId, Context.AccountScope, kind, nativeTarget);
        var msgRef = new MessageRef(convId, msg.MessageId.ToString(CultureInfo.InvariantCulture));
        var sender = new ParticipantId(Context.PlatformId, Context.AccountScope, msg.UserId.ToString(CultureInfo.InvariantCulture));
        var inbound = new InboundMessage(
            Ref: msgRef,
            Sender: sender,
            SenderName: msg.SenderName,
            Text: msg.Text,
            Timestamp: msg.Time,
            ReplyToMessageId: msg.ReplyToMessageId?.ToString(CultureInfo.InvariantCulture),
            IsMentioned: msg.MentionedSelf,
            ImageUrls: msg.ImageUrls is null ? null : Array.AsReadOnly(msg.ImageUrls.ToArray()))
        {
            AllowsCommands = msg.AllowsCommands,
            VoiceAttachments = msg.VoiceAttachments is null ? null : Array.AsReadOnly(msg.VoiceAttachments.ToArray()),
            FileAttachments = msg.FileAttachments is null ? null : Array.AsReadOnly(msg.FileAttachments.ToArray()),
            ReplyToPreviewText = msg.ReplyToPreviewText,
            ReplyToSenderId = msg.ReplyToSenderId?.ToString(CultureInfo.InvariantCulture),
            SenderRole = msg.SenderRole,
            SenderTitle = msg.SenderTitle,
            MusicShares = msg.MusicShares is null ? null : Array.AsReadOnly(msg.MusicShares.ToArray()),
            Segments = msg.Segments is null ? null : Array.AsReadOnly(msg.Segments.ToArray()),
        };
        RichInboundReceived?.Invoke(msg, inbound);
        InboundReceived?.Invoke(inbound);
        EventReceived?.Invoke(new MessageReceivedEvent(Context, msg.Time, inbound, msg.IsReliableIdentity ?? true)
        {
            SourceLifetime = msg.SourceLifetime,
            CompatibilityMessage = msg
        });
    }

    private void OnPoked(ChannelPokeEvent poke)
    {
        using var lease = _operations.TryEnter(CancellationToken.None);
        if (IsDisposed || lease is null) return;
        var targetId = poke.IsGroup ? poke.GroupId : poke.UserId;
        if (targetId <= 0 || poke.UserId <= 0 || poke.TargetId <= 0) return;
        var convId = new ConversationId(
            Context.PlatformId,
            Context.AccountScope,
            poke.IsGroup ? ConversationKind.GroupChat : ConversationKind.PrivateChat,
            targetId.ToString(CultureInfo.InvariantCulture));
        var actor = new ParticipantId(Context.PlatformId, Context.AccountScope, poke.UserId.ToString(CultureInfo.InvariantCulture));
        var target = new ParticipantId(Context.PlatformId, Context.AccountScope, poke.TargetId.ToString(CultureInfo.InvariantCulture));
        EventReceived?.Invoke(new PokeNoticeEvent(Context, poke.Time, convId, actor, target, poke.IsSelfPoked)
        {
            SourceLifetime = poke.SourceLifetime
        });
    }

    private void OnMessageRecalled(ChannelRecallEvent recall)
    {
        using var lease = _operations.TryEnter(CancellationToken.None);
        if (IsDisposed || lease is null || recall.MessageId <= 0) return;
        var targetId = recall.IsGroup ? recall.GroupId : recall.UserId;
        if (targetId <= 0) return;
        var convId = new ConversationId(
            Context.PlatformId,
            Context.AccountScope,
            recall.IsGroup ? ConversationKind.GroupChat : ConversationKind.PrivateChat,
            targetId.ToString(CultureInfo.InvariantCulture));
        var op = recall.OperatorId > 0
            ? new ParticipantId(Context.PlatformId, Context.AccountScope, recall.OperatorId.ToString(CultureInfo.InvariantCulture))
            : null;
        var author = recall.UserId > 0
            ? new ParticipantId(Context.PlatformId, Context.AccountScope, recall.UserId.ToString(CultureInfo.InvariantCulture))
            : null;
        EventReceived?.Invoke(new MessageRecalledNoticeEvent(
            Context,
            recall.Time,
            convId,
            recall.MessageId.ToString(CultureInfo.InvariantCulture),
            op,
            author)
        {
            SourceLifetime = recall.SourceLifetime
        });
    }

    private void OnPlatformEvent(PlatformEvent evt)
    {
        using var lease = _operations.TryEnter(CancellationToken.None);
        if (IsDisposed || lease is null || evt is null) return;
        PlatformEvent normalized = evt switch
        {
            FileUploadedNoticeEvent file => file with
            {
                Origin = Context,
                Conversation = file.Conversation with { PlatformId = Context.PlatformId, AccountScope = Context.AccountScope },
                Uploader = file.Uploader with { PlatformId = Context.PlatformId, AccountScope = Context.AccountScope }
            },
            MemberChangedNoticeEvent member => member with
            {
                Origin = Context,
                Conversation = member.Conversation with { PlatformId = Context.PlatformId, AccountScope = Context.AccountScope },
                Member = member.Member with { PlatformId = Context.PlatformId, AccountScope = Context.AccountScope }
            },
            _ => evt with { Origin = Context }
        };
        EventReceived?.Invoke(normalized);
    }

    private void OnConnectionChanged(bool connected)
    {
        using var lease = _operations.TryEnter(CancellationToken.None);
        if (IsDisposed || lease is null) return;
        ConnectionChanged?.Invoke(connected);
        EventReceived?.Invoke(new ConnectionStateEvent(Context, SafeUtcNow(), connected, LastErrorCode));
    }

    private static DateTimeOffset SafeUtcNow()
    {
        try { return Clock.UtcNow; }
        catch (InvalidOperationException) { return DateTimeOffset.UnixEpoch; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        StopAsync().GetAwaiter().GetResult();
        _operations.Dispose();
    }

    public Task StartAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_subscriptions)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            _operations.Start();
            if (!_attached)
            {
                _source.MessageReceived += OnMessageReceived;
                _source.Poked += OnPoked;
                _source.MessageRecalled += OnMessageRecalled;
                _source.ConnectionChanged += OnConnectionChanged;
                if (_source is IPlatformEventSource eventSource)
                    eventSource.PlatformEventReceived += OnPlatformEvent;
                _attached = true;
            }
        }
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        Task stopped;
        lock (_subscriptions)
        {
            if (_attached)
            {
                _source.MessageReceived -= OnMessageReceived;
                _source.Poked -= OnPoked;
                _source.MessageRecalled -= OnMessageRecalled;
                _source.ConnectionChanged -= OnConnectionChanged;
                if (_source is IPlatformEventSource eventSource)
                    eventSource.PlatformEventReceived -= OnPlatformEvent;
                _attached = false;
            }
            stopped = _operations.StopAsync();
        }
        await stopped.ConfigureAwait(false);
    }
}
