using BotAgent.Domain.Conversation;
using BotAgent.Domain.Model;
using BotAgent.Domain.Ops;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Reply;
using BotAgent.Domain.Stickers;

namespace BotAgent.TestKit;

/// <summary>Recorded structured reply-turn invocation captured by <see cref="FakeModelClient"/>.</summary>
public sealed record RecordedCompletionCall(
    IReadOnlyList<ChatMessage> Context,
    string? ProfilesText,
    string? ToolList,
    bool IsPrivateConversation);

/// <summary>Recorded chat invocation captured by <see cref="FakeModelClient"/>.</summary>
public sealed record RecordedChatCall(
    string Model,
    string SystemPrompt,
    IReadOnlyList<(string Role, string Text)> Messages,
    int MaxTokens,
    double Temperature,
    string? ReasoningEffort);

/// <summary>
/// Scriptable in-memory <see cref="IModelClient"/> for deterministic engine/plugin tests without HTTP calls.
/// </summary>
public sealed class FakeModelClient : IModelClient
{
    private readonly Queue<CompletionResult> _completions = new();
    private readonly Queue<string?> _chats = new();
    private readonly List<RecordedCompletionCall> _completionCalls = [];
    private readonly List<RecordedChatCall> _chatCalls = [];
    private readonly object _gate = new();

    public string? BotIdentity { get; set; } = "99999";
    public string? BotPersona { get; set; } = "Synthetic Bot";
    public int SuitabilityThreshold { get; set; } = 60;
    public int MaxContextMessages { get; set; } = 24;
    public TimeSpan ChatTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public CompletionResult DefaultCompletion { get; set; } = new(null, null, null, Action: ReplyAction.Silent, ReasonCode: "fake_default_silent");
    public string? DefaultChatResponse { get; set; } = "fake-ok";

    public IReadOnlyList<RecordedCompletionCall> CompletionCalls
    {
        get { lock (_gate) return _completionCalls.ToArray(); }
    }

    public IReadOnlyList<RecordedChatCall> ChatCalls
    {
        get { lock (_gate) return _chatCalls.ToArray(); }
    }

    public void EnqueueCompletion(CompletionResult result)
    {
        lock (_gate) _completions.Enqueue(result);
    }

    public void EnqueueChat(string? response)
    {
        lock (_gate) _chats.Enqueue(response);
    }

    public Task<CompletionResult> CompleteAsync(
        IReadOnlyList<ChatMessage> context,
        string? profilesText = null,
        CancellationToken ct = default,
        IReadOnlyList<StickerChoice>? stickers = null,
        bool pokeContext = false,
        string? moodText = null,
        string? musicText = null,
        string? linkText = null,
        bool enableListen = false,
        bool enableVoice = false,
        string? recallText = null,
        bool enableWebSearch = false,
        string? searchText = null,
        string? groupRolesText = null,
        string? vibeHint = null,
        bool proactive = false,
        bool enableAsk = false,
        bool enableToolRequest = false,
        string? toolList = null,
        SamplingProfile? sampling = null,
        string? promptCacheScope = null,
        bool isPrivateConversation = false,
        ConversationPromptOverrides? promptOverrides = null)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _completionCalls.Add(new RecordedCompletionCall(context, profilesText, toolList, isPrivateConversation));
            var result = _completions.Count > 0 ? _completions.Dequeue() : DefaultCompletion;
            return Task.FromResult(result);
        }
    }

    public Task<string?> CompleteChatAsync(
        string model,
        string systemPrompt,
        IReadOnlyList<(string Role, string Text)> messages,
        int maxTokens,
        double temperature,
        CancellationToken ct = default,
        string? baseUrlOverride = null,
        string? apiKeyOverride = null)
        => CompleteChatWithReasoningAsync(model, systemPrompt, messages, maxTokens, temperature, null, ct, baseUrlOverride, apiKeyOverride);

    public Task<string?> CompleteChatWithReasoningAsync(
        string model,
        string systemPrompt,
        IReadOnlyList<(string Role, string Text)> messages,
        int maxTokens,
        double temperature,
        string? reasoningEffort,
        CancellationToken ct = default,
        string? baseUrlOverride = null,
        string? apiKeyOverride = null)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _chatCalls.Add(new RecordedChatCall(model, systemPrompt, messages, maxTokens, temperature, reasoningEffort));
            var result = _chats.Count > 0 ? _chats.Dequeue() : DefaultChatResponse;
            return Task.FromResult(result);
        }
    }

    public Task<(byte[] Data, string Mime, string Ext)?> DownloadImageAsync(string url, CancellationToken ct = default, long? messageId = null)
        => Task.FromResult<(byte[] Data, string Mime, string Ext)?>(null);

    public Task<(List<string> Delete, string? Reason)> CurateStickersAsync(string libraryTable, int maxDelete, CancellationToken ct = default)
        => Task.FromResult((new List<string>(), (string?)null));

    public Task<(string? Desc, List<string>? Tags, bool? IsSticker)> DescribeStickerAsync(byte[] image, string mime, CancellationToken ct = default)
        => Task.FromResult<(string?, List<string>?, bool?)>(("synthetic sticker", new List<string> { "synthetic" }, true));

    public Task<string?> SummarizeSessionTitleAsync(string digest, string? previousTitle, CancellationToken ct = default)
        => Task.FromResult<string?>("synthetic-session");

    public Task<string?> SummarizePersonaAsync(string name, string? existingSummary, IReadOnlyList<string> messages, int maxChars, CancellationToken ct = default)
        => Task.FromResult<string?>("synthetic persona");

    public Task<string?> DescribeAudioAsync(byte[] audio, string format, string title, string? artist, CancellationToken ct)
        => Task.FromResult<string?>("synthetic audio");
}
