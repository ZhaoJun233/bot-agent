using BotAgent.Engine.Runtime;
using BotAgent.Domain.Conversation;
using BotAgent.Services;
using BotAgent.Domain.Messaging;
using BotAgent.Services.Music;
using BotAgent.Services.OneBot;

[assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(BotAgent.Services.Net.IWebSearch))]
[assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(BotAgent.Services.Net.IResearchUseCase))]
[assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(BotAgent.Services.Links.ILinkPreviewer))]

namespace BotAgent.Services.Panel
{
    /// <summary>Panel-facing notifications emitted by Engine; the Host owns the transport.</summary>
    public interface IPanelNotifier
    {
        void EmitLog(string message);
        void SetThinking(BotConversation conversation, bool thinking);
        void NotifyMessageAdded(string sourceKey, ChatMessage message);
        void NotifyConversationsChanged();
        void NotifyStateChanged();
    }
}

namespace BotAgent.Services.Agent
{
    /// <summary>Explicit-command backend; Engine owns parsing/routing, the Host owns the runner.</summary>
    public interface IAgentCommandService
    {
        bool TryParseCommand(string rawText, out string payload);
        Task RunCommandSafeAsync(BotConversation conversation, InboundChatMessage message, string payload);

        /// <summary>
        /// 自然对话驱动 agent：这个人在这个会话里能不能“说句话就让 agent 干活”
        /// （面板开关 + agent 总开关 + AgentAllowedUsers 白名单）。默认 false = 不支持。
        /// </summary>
        bool CanRunNatural(BotConversation conversation, long senderId) => false;

        /// <summary>按入站消息（含跨平台原生身份）判定能否触发自然对话 Agent。</summary>
        bool CanRunNatural(BotConversation conversation, ChatMessage trigger, BotAgent.Domain.Messaging.PlatformInboundEnvelope? envelope = null)
            => trigger.SenderId is long senderId && CanRunNatural(conversation, senderId);

        /// <summary>
        /// 把模型从自然对话里理解出的任务交给服务器 agent（ack = 模型想先说的那句接话）。
        /// 异常只记日志，不带崩回复流程。
        /// </summary>
        Task RunNaturalSafeAsync(BotConversation conversation, ChatMessage trigger, string task, string? ack)
            => Task.CompletedTask;

        Task RunNaturalSafeAsync(BotConversation conversation, ChatMessage trigger,
            BotAgent.Domain.Messaging.PlatformInboundEnvelope? envelope, string task, string? ack)
            => RunNaturalSafeAsync(conversation, trigger, task, ack);
    }
}

namespace BotAgent.Services.Voice
{
    /// <summary>Voice synthesis capability; transport/secrets stay in the Host adapter.</summary>
    public interface IVoiceSynthesis
    {
        string? BuildSpeakUrl(string text, string? voiceOverride = null, int? speedOverride = null,
            string? emotionOverride = null, int? pitchOverride = null, int? volOverride = null);

        Task<(byte[]? Data, string? Error)> SynthesizeAsync(string text, string? voiceOverride,
            int? speedOverride, CancellationToken ct);
    }
}

namespace BotAgent.Services.Music
{
    /// <summary>Music catalog capability; network playback stays in the Host adapter.</summary>
    public interface IMusicCatalog
    {
        Task<string?> DescribeByNameAsync(string keyword, string senderName, CancellationToken ct);
        Task<string?> ResolveSongIdByNameAsync(string keyword, CancellationToken ct);
        Task<MusicShare?> SearchAsync(string keyword, CancellationToken ct);
        Task<string?> DescribeAsync(MusicShare share, string senderName, CancellationToken ct);
    }
}

namespace BotAgent.Services.Voice
{
    /// <summary>Voice pacing/decision &amp; STT use case owned by the Host.</summary>
    public interface IVoiceUseCase
    {
        int SuggestIntervalSeconds { get; }
        int MaxSttDurationSeconds => 60;
        string? ClientVoiceName { get; }
        bool IsSttEnabled => false;
        bool Allow(string sourceKey, out string reason);
        List<string> BuildSpeakUrls(IReadOnlyList<string> parts, string? emotion, double? speed, int? pitch);
        void MarkSent(string sourceKey);
        Task<(string? Transcript, string ReasonCode)> TranscribeAsync(byte[] audioData, string fileName, CancellationToken ct = default)
            => Task.FromResult<(string?, string)>((null, "stt_unavailable"));
        Task<(string? Transcript, string ReasonCode)> TranscribeFromUrlAsync(string audioUrl, string fileName, CancellationToken ct = default)
            => Task.FromResult<(string?, string)>((null, "stt_unavailable"));
    }
}

namespace BotAgent.Services.Documents
{
    /// <summary>Inbound document staging and bounded auto-preview port owned by the Host.</summary>
    public interface IInboundDocumentProcessor
    {
        bool IsAutoExtractEnabled => false;
        Task<string?> ProcessInboundAsync(
            string sourceKey,
            InboundFileAttachment attachment,
            byte[]? resolvedData,
            string? resolvedUrl,
            CancellationToken ct = default);
    }
}

namespace BotAgent.Services.Music
{
    /// <summary>Music orchestration use case owned by the Host until the capability migration lands.</summary>
    public interface IMusicUseCase
    {
        bool IsReady { get; }
        Task<string?> DescribeShareAsync(MusicShare share, string sender);
        Task<string?> DescribeShareAsync(MusicShare share, string sender, CancellationToken ct) => DescribeShareAsync(share, sender);
        void AddNote(string sourceKey, string note);
        string? TakeNote(string sourceKey);
        bool TryBeginListen(string sourceKey, int cooldownSeconds, out string reason);
        Task<string?> ListenAsync(string sourceKey, string song, string requester, CancellationToken ct = default);
        Task<bool> ShareAsync(string song, bool isGroup, long targetId, CancellationToken ct = default);
        async Task<BotAgent.Services.Qq.SendResult> ShareWithReceiptAsync(string song, bool isGroup, long targetId, CancellationToken ct = default)
            => new(await ShareAsync(song, isGroup, targetId, ct).ConfigureAwait(false));
    }
}
