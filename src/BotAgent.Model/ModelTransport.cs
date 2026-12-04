using BotAgent.Services.Memory;
using System.Net;
using System.Security.Cryptography;
using BotAgent.Model.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Model;
using BotAgent.Domain.Ports;
using BotAgent.Services;
using BotAgent.Model;

namespace BotAgent.Model;

/// <summary>
/// 模型出网的**传输层**（批次 6 从 <c>OpenAiClient.CompleteAsync</c> 搬出来）：
/// 把"这一轮要送什么"组装成请求体（含多模态图片）、发出去、以及上游抽风时的三条兜底重试。
///
/// 为什么单独一层（§13.4）：这些全是"怎么把消息送出去"的工程细节 —— 超时、退让、重试、图片下载与风控拉黑；
/// 而"该说什么"在 <c>PromptBuilder</c>、"说了什么"在 `Domain.Reply.ModelOutputParser`。三段分开之后，
/// 想改重试策略不必再读提示词，想改提示词也不必担心碰坏重试。
///
/// 四条不变量（都是线上踩出来的，别在重构里松掉）：
///   ① **5xx / 429 / 超时各重试一次**，且第二次只给 <c>TimeoutRetrySeconds</c> 秒（第一次已经等过一大截）；
///   ② **空 choices 重试一次**（上游网关抖动的典型表现），两次都空才算"这轮不说话"；
///   ③ **带图两轮都空 → 去掉图片再试一次**，同时把嫌疑图片的消息 id 拉黑（下次不再送，自愈）；
///   ④ **上下文以自己发言结尾时补一条系统口吻的 user 轮**（上游不接受 model-turn 结尾）。
/// </summary>
public class ModelTransport : IModelTransport
{
    /// <summary>超时重试用的小预算（秒）：第一次已经等过一大截了，第二次不该再等满。</summary>
    private const int TimeoutRetrySeconds = 30;

    /// <summary>撤回标记：内容是保留的，但必须让模型一眼看出“这条已经收回去了”。</summary>
    private const string RecallMark = "[已撤回] ";

    /// <summary>历史图片附带的最大时间跨度（相对窗口内最新非系统消息）。</summary>
    internal static readonly TimeSpan ImageAttachMaxAge = TimeSpan.FromMinutes(5);

    /// <summary>历史图片附带的最大尾部消息窗口（仅最后 N 条非系统消息）。</summary>
    internal const int ImageAttachMaxTrailingMessages = 6;

    private readonly Func<ModelOptions> _options;
    private readonly IModelHttpFetcher _chatHttp;
    private readonly IModelHttpFetcher _auxHttp;
    private readonly ImageDownloader _imageDownloader;
    private readonly TimeSpan _chatTimeout;
    private readonly TimeSpan _auxiliaryTimeout;

    public ModelTransport(Func<ModelOptions> options, IModelHttpFetcher chatHttp, IModelHttpFetcher auxHttp,
        ImageDownloader imageDownloader, TimeSpan chatTimeout, TimeSpan? auxiliaryTimeout = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _chatHttp = chatHttp;
        _auxHttp = auxHttp;
        _imageDownloader = imageDownloader;
        _chatTimeout = chatTimeout;
        // The transport owns the default per-call budget; the injected HTTP client may allow a
        // longer ceiling so a provider's explicit 1..300 second override can actually take effect.
        _auxiliaryTimeout = auxiliaryTimeout ?? auxHttp.Timeout;
    }

    /// <summary>配置读取入口（强类型切片）。</summary>
    private ModelOptions _settings => _options();

    /// <summary>拼 /chat/completions 地址（静态：客户端里其它走同一接口的方法也用它）。</summary>
    public static string BuildUrl(string baseUrl)
    {
        var url = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        return url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? url
            : url + "/chat/completions";
    }

    private string Url() => BuildUrl(_settings.BaseUrl);

    internal static bool ShouldAttachImage(ChatMessage msg, int nonSystemIndex, int nonSystemCount, DateTimeOffset anchorTime)
    {
        if (msg.Role != MessageRole.Peer || msg.Recalled || msg.ImageUrls is not { Count: > 0 })
        {
            return false;
        }

        if (nonSystemIndex < nonSystemCount - ImageAttachMaxTrailingMessages)
        {
            return false;
        }

        if (anchorTime != default)
        {
            return msg.Timestamp != default && anchorTime - msg.Timestamp <= ImageAttachMaxAge;
        }

        return true;
    }

    internal static string ResolveVisionHint(bool latestMessageAttachedImage)
        => latestMessageAttachedImage
            ? "\n(最新消息中包含图片，已一并提供，请先看图再结合上下文回复。)"
            : "\n(最近几条上下文的较早消息中包含图片，仅作背景参考；优先围绕最新一条消息回复，除非最新消息在追问或延续该图。)";

    /// <summary>
    /// 把上下文窗口 + 系统提示词组装成请求体。返回的 <c>AttachedImages</c> / <c>AttachedImageIds</c>
    /// 供调用方写诊断日志与拉黑嫌疑图片（上游吞回复时这两个数是关键线索）。
    /// </summary>
    public async Task<BuiltRequest> BuildAsync(
        IReadOnlyList<ChatMessage> window, string systemContent, IReadOnlyCollection<long> quotableIds, CancellationToken ct,
        Domain.Reply.SamplingProfile? sampling = null, string? promptCacheScope = null)
    {
        var messages = new JsonArray();
        messages.Add(new JsonObject { ["role"] = "system", ["content"] = systemContent });

        // 这一轮真送出去的图片张数：上游吞回复时把它写进日志（带图那一轮的风控嫌疑最大）
        var attachedImages = 0;
        // 送去过的图片所属消息 id（两个用途：诊断日志里说清是哪条；疑似触发过滤时拉黑不再送）
        var attachedImageIds = new List<long>();
        var nonSystemMessages = window.Where(m => m.Role != MessageRole.System).ToArray();
        var nonSystemCount = nonSystemMessages.Length;
        var anchorTime = nonSystemCount > 0 ? nonSystemMessages[^1].Timestamp : default;
        var latestMessageAttachedImage = false;

        for (var nonSystemIndex = 0; nonSystemIndex < nonSystemCount; nonSystemIndex++)
        {
            var msg = nonSystemMessages[nonSystemIndex];
            var projected = MessageSegmentProjector.RenderForPrompt(msg);
            var shownText = msg.Recalled ? RecallMark + projected : projected;
            var content = msg.Role == MessageRole.Peer && !string.IsNullOrWhiteSpace(msg.SenderName)
                ? $"{{{msg.SenderName}}}{{{shownText}--{FormatTime(msg.Timestamp)}}}" +
                  (msg.QqMessageId is long qid && quotableIds.Contains(qid) ? $" (#{qid})" : string.Empty)
                : shownText;
            var role = msg.Role == MessageRole.Self ? "assistant" : "user";

            if (ShouldAttachImage(msg, nonSystemIndex, nonSystemCount, anchorTime) &&
                !(msg.QqMessageId is long suspectId && IsSuspectImage(suspectId)))
            {
                var (contentParts, addedCount) = await BuildImageMessagePartsAsync(msg, content, attachedImageIds, ct);
                if (addedCount > 0)
                {
                    attachedImages += addedCount;
                    if (nonSystemIndex == nonSystemCount - 1)
                    {
                        latestMessageAttachedImage = true;
                    }

                    messages.Add(new JsonObject { ["role"] = role, ["content"] = contentParts });
                    continue;
                }
            }

            if (!string.IsNullOrWhiteSpace(content))
            {
                messages.Add(new JsonObject { ["role"] = role, ["content"] = content });
            }
        }

        if (attachedImages > 0)
        {
            systemContent += ResolveVisionHint(latestMessageAttachedImage);
            messages[0] = new JsonObject { ["role"] = "system", ["content"] = systemContent };
        }

        // 上游（Gemini 等）不接受“最后一条是模型自己说的话”的请求：
        //   Requests ending with a model turn are not supported.
        // 而这恰好是机器人的一种正常情形 —— **自己触发的后续发言**：
        //   • 听完歌回来接着聊（模型填了 listen，分析完再请求一次）
        //   • 被戳之后想回一句（戳一戳不是消息，不往上下文里写）
        //   • 静默兜底补的那次请求
        // 这些时候上下文最后一条就是它自己刚说的话，一问就是 400。
        // 修法：补一条系统口吻的 user 轮把它顶成 user —— 顺便告诉模型“这是你自己的后续动作，
        // 不是又有人说话了”，免得它以为群里刚来了新消息、对着自己的话自问自答。
        var lastRole = messages.Count > 0 ? messages[^1]?["role"]?.GetValue<string>() : null;
        if (lastRole != "user")
        {
            messages.Add(new JsonObject
            {
                ["role"] = "user",
                ["content"] = "（系统提示：上面最后一条是你自己刚说的话，之后没有新的群消息 —— " +
                              "本轮是你自己的后续动作触发的。想说就接着说，不想说就把 reply 留空。）"
            });
            FileLog.Write("Agent", "上下文以自己发言结尾 → 补一条系统口吻的 user 轮（上游不接受 model-turn 结尾）");
        }

        var replyModel = _settings.ReplyModel;
        var payload = new JsonObject
        {
            // 聊天回复：快速档开就换轻量模型（ReplyModel 里包了判断；其余后台活儿仍用主模型）
            ["model"] = replyModel,
            ["messages"] = messages,
            ["max_tokens"] = _settings.MaxTokens > 0 ? _settings.MaxTokens : 2048, // 仅防御非法值（旧数据可能为负数），不设上限
        };

        if (SupportsSamplingParameters(replyModel))
        {
            var temp = sampling?.Temperature ?? _settings.DefaultTemperature;
            payload["temperature"] = Math.Clamp(temp, 0.0, 2.0);
            var topP = sampling?.TopP ?? _settings.DefaultTopP;
            if (topP > 0)
            {
                payload["top_p"] = Math.Clamp(topP, 0.01, 1.0);
            }
        }

        // 主模型使用思考深度；快速档及旧自定义配置保留 Token 预算。
        var isFastModel = _settings.FastReply &&
                          !string.IsNullOrWhiteSpace(_settings.FastModel) &&
                          string.Equals(replyModel, _settings.FastModel.Trim(), StringComparison.Ordinal);
        var (thinkingEffort, thinkingTokens) = _settings.ResolveThinkingBudget(isFastModel);
        if (!string.IsNullOrWhiteSpace(thinkingEffort))
        {
            if (thinkingEffort is "none" or "low" or "medium" or "high" or "xhigh")
            {
                payload["reasoning_effort"] = thinkingEffort;
            }
            else if (thinkingTokens <= 0 && thinkingEffort is not ("off" or "disabled"))
            {
                payload["reasoning_effort"] = thinkingEffort;
            }

            if (thinkingTokens > 0)
            {
                payload["max_thinking_tokens"] = thinkingTokens;
            }
        }

        // 提示词缓存的稳定键：只把作用域（会话 key）的 SHA-256 前 128 位写进请求体，原始会话 key 不出模型层；
        // 是否真的发出去由 ModelProtocolAdapter 按「协议 + ModelProtocolOptions.PromptCache」收口。
        if (!string.IsNullOrEmpty(promptCacheScope))
        {
            payload["prompt_cache_key"] = PromptCacheKey(promptCacheScope);
        }

        return new BuiltRequest(payload, attachedImages, attachedImageIds);
    }

    private async Task<(JsonArray Parts, int AddedCount)> BuildImageMessagePartsAsync(
        ChatMessage msg, string content, List<long> attachedImageIds, CancellationToken ct)
    {
        var contentParts = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = content } };
        var addedCount = 0;
        foreach (var url in msg.ImageUrls!.Take(3)) // 每条消息最多带 3 张图
        {
            var dataUrl = await _imageDownloader.DownloadAsDataUrl(url, ct, msg.QqMessageId);
            if (dataUrl is not null)
            {
                addedCount++;
                if (msg.QqMessageId is long iid && !attachedImageIds.Contains(iid))
                {
                    attachedImageIds.Add(iid);
                }

                contentParts.Add(new JsonObject
                {
                    ["type"] = "image_url",
                    ["image_url"] = new JsonObject { ["url"] = dataUrl }
                });
            }
        }

        return (contentParts, addedCount);
    }

    /// <summary>缓存作用域 → 稳定的 32 位小写十六进制键（带域前缀，避免跨用途撞哈希）。</summary>
    private static string PromptCacheKey(string scope)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("prompt-cache:v1:" + scope)))[..32].ToLowerInvariant();

    /// <summary>
    /// 检测模型是否支持自定义 temperature 与 top_p 超参数（推理模型如 o1/o3/reasoner 不支持自定义采样参数）。
    /// </summary>
    public static bool SupportsSamplingParameters(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return true;
        var m = model.ToLowerInvariant();
        return !m.StartsWith("o1") && !m.StartsWith("o3") && !m.Contains("reasoner");
    }

    /// <summary>
    /// 发一次聊天请求（含三条兜底重试）。返回上游的响应文本，以及"这次是不是去掉图片才拿到的"（供调用方补一条日志）。
    /// </summary>
    /// <param name="payload">请求体（<see cref="BuildAsync" /> 造的）。</param>
    /// <param name="attachedImages">这一轮真送出去的图片张数（写进诊断日志）。</param>
    /// <param name="attachedImageIds">这一轮真的送出去的图片所属消息 id（去掉图片重试成功后要把它们拉黑）。</param>
    public Task<SendOutcome> SendAsync(JsonObject payload, int attachedImages, IReadOnlyList<long> attachedImageIds, CancellationToken ct)
        => SendAsync(payload, attachedImages, attachedImageIds, provider: null, ct);

    public Task<SendOutcome> SendAsync(
        JsonObject payload, int attachedImages, IReadOnlyList<long> attachedImageIds,
        ModelProviderRoute? provider, CancellationToken ct)
        => SendWithBoundaryAsync(payload, attachedImages, attachedImageIds, provider, ct, null);

    public Task<SendOutcome> SendAsync(BuiltRequest request, ModelProviderRoute? provider, CancellationToken ct)
        => SendWithBoundaryAsync(request.Payload, request.AttachedImages, request.AttachedImageIds, provider, ct, request.StableSystemPrefixLength);

    private async Task<SendOutcome> SendWithBoundaryAsync(
        JsonObject payload, int attachedImages, IReadOnlyList<long> attachedImageIds,
        ModelProviderRoute? provider, CancellationToken ct, int? stableSystemPrefixLength)
    {
        try { return await SendCoreAsync(payload, attachedImages, attachedImageIds, provider, ct, stableSystemPrefixLength); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (ModelFault) { throw; }
        catch (Exception ex) { throw new ModelFault(ModelFault.SafeCode(ex)); }
    }

    private async Task<SendOutcome> SendCoreAsync(
        JsonObject payload, int attachedImages, IReadOnlyList<long> attachedImageIds,
        ModelProviderRoute? provider, CancellationToken ct, int? stableSystemPrefixLength)
    {
        ct.ThrowIfCancellationRequested();
        // Request-local copies preserve provider isolation and the caller's original payload.
        var requestPayload = (JsonObject)payload.DeepClone();
        if (provider is not null && !string.IsNullOrWhiteSpace(provider.ModelName))
            requestPayload["model"] = provider.ModelName.Trim();
        var route = provider ?? new ModelProviderRoute("default", _settings.BaseUrl, _settings.Model, _settings.ApiKey);

        string json;
        for (var attempt = 0; ; attempt++)
        {
            using var retryBudget = attempt > 0 ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
            retryBudget?.CancelAfter(TimeSpan.FromSeconds(TimeoutRetrySeconds));
            (HttpStatusCode Status, string Body) reply;
            try
            {
                reply = await SendOnceAsync(_chatHttp, requestPayload, route, retryBudget?.Token ?? ct, _chatTimeout, stableSystemPrefixLength);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (attempt >= 1) throw new ModelFault("model_timeout");
                FileLog.Write("Agent", "模型请求超时 → 2 秒后重试一次（第二次 30 秒封顶）");
                await Clock.Delay(TimeSpan.FromSeconds(2), ct);
                continue;
            }
            catch (HttpRequestException ex) when (ex is not ModelFault)
            {
                if (attempt >= 2) throw new ModelFault("model_network_error", ex.StatusCode);
                FileLog.Write("Agent", $"模型网络异常（{ex.GetType().Name}）→ {(attempt + 1) * 2} 秒后重试");
                await Clock.Delay(TimeSpan.FromSeconds(2 * (attempt + 1)), ct);
                continue;
            }

            if ((int)reply.Status is >= 200 and < 300)
            {
                ModelFault.ValidateEnvelope(reply.Body);
                json = reply.Body;
                break;
            }

            var status = (int)reply.Status;
            var reasoningError = reply.Body.Contains("reason", StringComparison.OrdinalIgnoreCase)
                || reply.Body.Contains("effort", StringComparison.OrdinalIgnoreCase)
                || reply.Body.Contains("thinking", StringComparison.OrdinalIgnoreCase)
                || reply.Body.Contains("budget", StringComparison.OrdinalIgnoreCase);
            if (status is 400 or 422 && reasoningError &&
                (requestPayload.ContainsKey("reasoning_effort") || requestPayload.ContainsKey("max_thinking_tokens")))
            {
                requestPayload.Remove("reasoning_effort");
                requestPayload.Remove("max_thinking_tokens");
                FileLog.Warn("Agent", "model_reasoning_unsupported fallback=default");
                attempt--; // One parameter fallback, in addition to the original bounded transient retry.
                continue;
            }
            if (attempt >= 1 || (status < 500 && status != 429))
                throw new ModelFault(ModelFault.StatusError(reply.Status), reply.Status);
            FileLog.Write("Agent", $"上游 {status} → 2 秒后重试一次");
            await Clock.Delay(TimeSpan.FromSeconds(2), ct);
        }

        if (!ModelJson.HasNonEmptyChoiceContent(json))
        {
            FileLog.Write("Agent", "上游空 choices/content → 2 秒后重试一次");
            await Clock.Delay(TimeSpan.FromSeconds(2), ct);
            var retry = await SendFallbackAsync(requestPayload, route, ct, stableSystemPrefixLength);
            if ((int)retry.Status is >= 200 and < 300)
            {
                ModelFault.ValidateEnvelope(retry.Body);
                json = retry.Body;
            }
            else FileLog.Write("Agent", $"model_empty_retry_failed status={(int)retry.Status}");
        }

        var textOnlyRetry = false;
        if (!ModelJson.HasNonEmptyChoiceContent(json) && attachedImages > 0)
        {
            var plain = await SendFallbackAsync(StripImages(requestPayload), route, ct, stableSystemPrefixLength);
            if ((int)plain.Status is >= 200 and < 300)
            {
                ModelFault.ValidateEnvelope(plain.Body);
                if (ModelJson.HasNonEmptyChoiceContent(plain.Body))
                {
                    json = plain.Body;
                    textOnlyRetry = true;
                    RememberSuspectImages(attachedImageIds);
                    FileLog.Write("Agent", $"疑似图片触发上游过滤：去掉图片再试一次（本轮回复是去掉图片后拿到的，那张图已被拉黑）images={attachedImages}");
                }
            }
        }
        return new SendOutcome(json, textOnlyRetry);
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendOnceAsync(
        IModelHttpFetcher http, JsonObject payload, ModelProviderRoute route, CancellationToken ct,
        TimeSpan? defaultTimeout = null, int? stableSystemPrefixLength = null)
    {
        using var budget = ProviderRequestBudget.Create(route, defaultTimeout ?? http.Timeout, ct);
        using var request = Protocols.ModelProtocolAdapter.CreateRequest(route, payload, stableSystemPrefixLength: stableSystemPrefixLength);
        using var response = await MemoryUseScope.Use(() => http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token));
        var body = await Net.HttpContentBounds.ReadBoundedStringAsync(response.Content, Net.HttpContentBounds.DefaultModelTextLimitBytes, budget.Token);
        budget.Token.ThrowIfCancellationRequested();
        return (response.StatusCode, response.IsSuccessStatusCode ? Protocols.ModelProtocolAdapter.NormalizeResponse(route.Protocol, body) : body);
    }

    private async Task<(HttpStatusCode Status, string Body)> SendFallbackAsync(
        JsonObject payload, ModelProviderRoute route, CancellationToken ct, int? stableSystemPrefixLength)
    {
        try { return await SendOnceAsync(_auxHttp, payload, route, ct, _auxiliaryTimeout, stableSystemPrefixLength); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ModelFault("model_timeout"); }
        catch (HttpRequestException ex) when (ex is not ModelFault) { throw new ModelFault("model_network_error", ex.StatusCode); }
    }
    /// <summary>
    /// 响应里到底有没有 choices。空数组 / 根本没这个字段 = 上游把回复吞了，
    /// **不是**“模型自己决定不说话”—— 两件事在日志里必须分得清，否则主人看不出是网关出事了。
    /// </summary>
    internal static bool HasChoices(string json) => ModelJson.HasChoices(json);

    /// <summary>
    /// 把请求体里所有 image_url 部分抽掉（其他一字不改）—— 上游因图片回零候选时的兜底重试。
    /// 用 JSON 层复制，不重下图片（图已经在内存里，只是不再送给模型）。
    /// </summary>
    internal static JsonObject StripImages(JsonObject payload)
    {
        var clone = (JsonObject)JsonNode.Parse(payload.ToJsonString())!;
        if (clone["messages"] is not JsonArray messages)
        {
            return clone;
        }

        if (messages.Count > 0 && messages[0] is JsonObject sys && sys["role"]?.GetValue<string>() == "system" &&
            sys["content"] is JsonValue sysVal && sysVal.TryGetValue<string>(out var sysText) && sysText is not null)
        {
            foreach (var suffix in new[] { ResolveVisionHint(true), ResolveVisionHint(false) })
            {
                if (sysText.EndsWith(suffix, StringComparison.Ordinal))
                {
                    sys["content"] = sysText[..^suffix.Length];
                    break;
                }
            }
        }

        for (var m = messages.Count - 1; m >= 0; m--)
        {
            if (messages[m] is not JsonObject msgObj || msgObj["content"] is not JsonArray parts)
            {
                continue;
            }

            for (var i = parts.Count - 1; i >= 0; i--)
            {
                if (parts[i] is JsonObject part && part["type"]?.GetValue<string>() == "image_url")
                {
                    parts.RemoveAt(i);
                }
            }

            if (parts.All(p => p is JsonObject pObj && pObj["type"]?.GetValue<string>() == "text"))
            {
                var collapsed = string.Concat(parts.Select(p => p?["text"]?.GetValue<string>() ?? string.Empty));
                if (!string.IsNullOrWhiteSpace(collapsed))
                {
                    msgObj["content"] = collapsed;
                }
                else if (m < messages.Count - 1 || (m > 0 && messages[m - 1]?["role"]?.GetValue<string>() == "user"))
                {
                    messages.RemoveAt(m);
                }
                else
                {
                    msgObj["content"] = "[图片]";
                }
            }
        }

        return clone;
    }

    /// <summary>
    /// 记下“疑似害得上游吞回复”的图片消息：后续上下文里不再重复送它们的图。
    /// 有上限（200 条，超了掐最早的），只是个避雷名单，不做持久化 —— 重启就忘了，
    /// 免得一次误判永久屏蔽某张图。
    /// </summary>
    private void RememberSuspectImages(IReadOnlyList<long> messageIds)
    {
        lock (_imageFilterSuspects)
        {
            foreach (var id in messageIds)
            {
                if (_imageFilterSuspects.Add(id))
                {
                    _imageFilterSuspectOrder.Add(id);
                }
            }

            while (_imageFilterSuspectOrder.Count > 200)
            {
                _imageFilterSuspects.Remove(_imageFilterSuspectOrder[0]);
                _imageFilterSuspectOrder.RemoveAt(0);
            }
        }
    }

    /// <summary>这张图是不是被拉黑了（拉黑了就不送，省得整个窗口又被上游掸掉）。</summary>
    private bool IsSuspectImage(long messageId)
    {
        lock (_imageFilterSuspects)
        {
            return _imageFilterSuspects.Contains(messageId);
        }
    }

    private readonly HashSet<long> _imageFilterSuspects = new();
    private readonly List<long> _imageFilterSuspectOrder = new();


    /// <summary>时间短格式：当天 HH:mm，跨天 MM-dd HH:mm。</summary>
    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    /// <summary>
    /// 历史消息的时间渲染：**永远**是绝对形式 MM-dd HH:mm（#135）。
    ///
    /// 原来「当天 HH:mm、跨天 MM-dd HH:mm」：跨午夜时**每一条今天的消息**都会换一种写法，
    /// 模型输入里整段历史前缀就变了，上游缓存当天积累的命中全部作废。历史内容的渲染
    /// 必须只取决于消息本身，不能取决于「现在几点」。
    ///
    /// 代价是历史行里不再隐含「这是今天」：这条信息由 [现在的时间] 那一段承担
    /// （它本来就是唯一的时间基准，见 docs/architecture/temporal-awareness.md）。
    /// </summary>
    private static string FormatTime(DateTimeOffset time) => ChatHistoryTime.Render(time);
}
