using BotAgent.Domain.Conversation;
using BotAgent.Engine.Runtime;
using BotAgent.Domain.Permissions;
using BotAgent.Domain.Qq;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Reply;
using BotAgent.Domain.Stickers;
using BotAgent.Services.Conversations;
using BotAgent.Services.Plugins;
using BotAgent.Services.Ports;
using BotAgent.Services.Qq;

namespace BotAgent.Services.Reply;

internal sealed partial class ReplyDelivery
{
    private async Task<CadenceSendReport> SendTextAfterVoiceAsync(BotConversation conversation,
        bool isGroup, long targetId, string? text, long? replyTo, bool directAddress, bool voiceSent)
    {
        if (text is null) return CadenceSendReport.None;
        if (!AllowsByDeliveryContributors(conversation.SourceKey, "text", out var deniedReason))
        {
            _hooks.Log($"[SPI2] 文字交付被插件拒绝（{deniedReason}）");
            return new CadenceSendReport(Array.Empty<string>(), "plugin_delivery_denied");
        }
        try
        {
            return await _plain.SendWithCadenceAsync(conversation.SourceKey, isGroup, targetId, text, replyTo, directAddress);
        }
        catch (Exception) when (voiceSent && ReplyCommitBoundary.IsActive)
        {
            return new CadenceSendReport(Array.Empty<string>(), "commit_interrupted");
        }
    }

    private async Task<(SendResult Image, bool PokeSent)> SendExtrasAsync(BotConversation conversation,
        IReadOnlyList<ChatMessage> context, ChatCapabilitySet caps, EffectivePlatformPolicy platformPolicy,
        bool isGroup, long targetId, long? replyTo, StickerRecord? sticker, long? pokeTarget, bool chatSent)
    {
        var image = new SendResult(false);
        var pokeSent = false;
        try
        {
            if (sticker is not null)
            {
                if (!AllowsByDeliveryContributors(conversation.SourceKey, "sticker", out var stickerDeniedReason))
                {
                    _hooks.Log($"[SPI2] 表情包交付被插件拒绝（{stickerDeniedReason}）");
                }
                else
                {
                    using var validation = ReplyCommitBoundary.EnterValidation(() =>
                        ValidateModality(conversation, null, platformPolicy, "image", PluginGate.StickersCapability, "sticker.send"));
                    image = await SendStickerAsync(isGroup, targetId, sticker, replyTo, conversation.SourceKey);
                    if (ReplyDeliveryResults.Confirmed(image)) _stickers.Store.MarkUsed(sticker.Id);
                }
            }
            pokeSent = !ReplyDeliveryResults.StopsFurtherSending(image.Delivery) && pokeTarget is long pokeUserId &&
                await TryPokeAsync(conversation, context, caps, platformPolicy, isGroup, targetId, pokeUserId);
        }
        catch (Exception) when ((chatSent || ReplyDeliveryResults.Confirmed(image)) && ReplyCommitBoundary.IsActive)
        {
            // Preserve earlier acknowledgements without treating an interrupted reply as complete.
        }
        return (image, pokeSent);
    }

    private bool AllowsByDeliveryContributors(string sourceKey, string mediaKind, out string reason)
    {
        reason = string.Empty;
        if (_turnDeliveryContributors is null) return true;
        IReadOnlyList<ITurnDeliveryContributor> contributors;
        try { contributors = _turnDeliveryContributors(); }
        catch (Exception error)
        {
            _hooks.Log($"[SPI2] 收集交付贡献者失败 media={mediaKind}: {error.Message}");
            return true;
        }
        foreach (var contributor in contributors)
        {
            if (contributor is null) continue;
            try
            {
                if (!contributor.AllowsDelivery(sourceKey, mediaKind, EngineClock.Now, out var r))
                {
                    reason = string.IsNullOrWhiteSpace(r) ? "plugin_delivery_denied" : r;
                    return false;
                }
            }
            catch (Exception error)
            {
                _hooks.Log($"[SPI2] delivery contributor error media={mediaKind}: {error.Message}");
            }
        }
        return true;
    }

    /// <summary>Keep modality-specific live checks active through transport preparation.</summary>
    private void ValidateModality(BotConversation conversation, AppSettings? fallbackSettings,
        EffectivePlatformPolicy fallbackPolicy, string feature, string pluginFeature, string toolId)
    {
        var live = _settingsBox?.Current ?? fallbackSettings;
        var policy = _platformPolicies?.Resolve(PlatformSourceExecution.Current?.Context ?? fallbackPolicy.Context) ?? fallbackPolicy;
        bool featureAllowed;
        Services.Platforms.EffectiveConversationSettings? conv = null;
        if (live is not null)
        {
            conv = Services.Platforms.ConversationProfileResolver.Resolve(live, policy, conversation.SourceKey);
            featureAllowed = feature switch
            {
                "voice" => conv.FeatureEnabled("voice"),
                "image" => conv.FeatureEnabled("stickers") && conv.FeatureEnabled("image"),
                "poke" => conv.FeatureEnabled("poke"),
                _ => false,
            };
        }
        else
        {
            featureAllowed = policy.Feature(feature, globallyEnabled: true).Enabled;
        }
        var liveCaps = live is not null && conv is not null ? _approvals.CapabilitiesFor(live, conv) : _approvals.Capabilities;
        if (_hooks.IsDisposed() || _riskBackoff?.IsActive(conversation.SourceKey) == true
            || !featureAllowed || !_allowsFeature(pluginFeature)
            || !liveCaps.Check(toolId, conversation.SourceKey).Allow)
            throw new OperationCanceledException("reply_modality_disabled");
    }

}
