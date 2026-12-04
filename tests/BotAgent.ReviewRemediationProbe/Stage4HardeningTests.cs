using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using BotAgent.Adapters.Net;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Model;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Reply;
using BotAgent.Domain.Stickers;
using BotAgent.Model;
using BotAgent.Model.Net;
using BotAgent.Services;
using BotAgent.Services.Net;
using BotAgent.Services.Resilience;
using BotAgent.Services.Voice;

namespace BotAgent.ReviewRemediationProbe;

internal static class Stage4HardeningTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        await RunVoiceCircuitTestsAsync(check);
        await RunAuxArrayContentTestsAsync(check);
        await Stage4Batch4BTests.RunAsync(check);
    }

    private static async Task RunVoiceCircuitTestsAsync(Action<bool, string> check)
    {
        var logs = new List<string>();
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var breaker = new ToolCircuitBreaker(
            "tts-stage4",
            timeoutThreshold: 3,
            cooldown: TimeSpan.FromMinutes(5),
            hardTimeout: TimeSpan.FromSeconds(5),
            clock: () => now);

        const string canary = "SYNTHETIC_TTS_CANARY_9876";
        var validWav = new byte[44];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(validWav, 0);

        // 1. Repeated HTTP 400 business rejections must NOT trip circuit breaker or leak upstream error body.
        var http400 = new SyntheticVoiceHttp(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent($"{{\"error\":\"{canary}\"}}", Encoding.UTF8, "application/json")
        });
        var voice400 = new VoiceService(
            http400,
            () => new AppSettings { TtsServiceUrl = "http://127.0.0.1:5000" },
            new EmptySecretsRepo(),
            logs.Add,
            breaker);

        for (var i = 0; i < 6; i++)
        {
            var r = await voice400.SynthesizeAsync("你好", null, null, CancellationToken.None);
            check(r.Data is null && r.Error is not null && r.Error.Contains("HTTP 400")
                && !r.Error.Contains(canary, StringComparison.Ordinal),
                $"stage4 voice 400 #{i + 1}: returns sanitized error without leaking canary");
        }

        check(breaker.Snapshot().State == ToolCircuitState.Closed && breaker.Snapshot().ConsecutiveTimeouts == 0,
            "stage4 voice 400: repeated business rejections keep ToolCircuitBreaker closed with 0 faults");
        check(logs.All(l => !l.Contains(canary, StringComparison.Ordinal)),
            "stage4 voice 400: logs never contain upstream canary");

        // 2. HTTP 500/429/network exceptions trip ToolCircuitBreaker after threshold and short-circuit HTTP.
        var mode = 0;
        var transientHttp = new SyntheticVoiceHttp(_ =>
        {
            var step = Interlocked.Increment(ref mode);
            return step switch
            {
                1 => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent(canary) },
                2 => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent(canary) },
                3 => throw new HttpRequestException("synthetic-network-down"),
                _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(validWav) }
            };
        });
        var voiceTransient = new VoiceService(
            transientHttp,
            () => new AppSettings { TtsServiceUrl = "http://127.0.0.1:5000" },
            new EmptySecretsRepo(),
            logs.Add,
            breaker);

        var r1 = await voiceTransient.SynthesizeAsync("测试一", null, null, CancellationToken.None);
        var r2 = await voiceTransient.SynthesizeAsync("测试二", null, null, CancellationToken.None);
        var r3 = await voiceTransient.SynthesizeAsync("测试三", null, null, CancellationToken.None);
        check(r1.Data is null && r1.Error is not null && r1.Error.Contains("HTTP 500") && !r1.Error.Contains(canary),
            "stage4 voice 500: returns sanitized HTTP 500 error while recording transient fault");
        check(r2.Data is null && r2.Error is not null && r2.Error.Contains("HTTP 429") && !r2.Error.Contains(canary),
            "stage4 voice 429: returns sanitized HTTP 429 error while recording transient fault");
        check(r3.Data is null && r3.Error is not null && r3.Error.Contains("HttpRequestException"),
            "stage4 voice network error: returns sanitized exception type while tripping breaker");
        check(breaker.Snapshot().State == ToolCircuitState.Open,
            "stage4 voice transient: 500 + 429 + network error opens ToolCircuitBreaker");

        var callsBeforeShortCircuit = transientHttp.Calls;
        var r4 = await voiceTransient.SynthesizeAsync("测试四", null, null, CancellationToken.None);
        check(r4.Data is null && r4.Error == "tool_circuit_open" && transientHttp.Calls == callsBeforeShortCircuit,
            "stage4 voice open circuit: short-circuits without invoking HTTP");

        // 3. After cooldown, HTTP 200 wav recovers circuit back to Closed.
        now = now.AddMinutes(6);
        var r5 = await voiceTransient.SynthesizeAsync("恢复测试", null, null, CancellationToken.None);
        check(r5.Data is { Length: 44 } && r5.Error is null && breaker.Snapshot().State == ToolCircuitState.Closed,
            "stage4 voice recovery: half-open probe with valid wav closes circuit");

        // 4. Caller-initiated cancellation propagates OperationCanceledException without tripping circuit.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var canceled = false;
        try
        {
            await voiceTransient.SynthesizeAsync("取消测试", null, null, cts.Token);
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        check(canceled && breaker.Snapshot().State == ToolCircuitState.Closed && breaker.Snapshot().ConsecutiveTimeouts == 0,
            "stage4 voice cancellation: caller cancellation propagates and does not pollute circuit breaker");
    }

    private static async Task RunAuxArrayContentTestsAsync(Action<bool, string> check)
    {
        var replyQueue = new Queue<string>(
        [
            // DescribeStickerAsync
            """{"choices":[{"message":{"content":[{"type":"thought","text":"let me inspect"},{"type":"text","text":"{\"sticker\":true,\"desc\":\"狗头大笑\",\"tags\":[\"大笑\",\"狗头\"]}"}]}}]}""",
            // CurateStickersAsync
            """{"choices":[{"message":{"content":[{"thought":true,"text":"thinking"},{"type":"text","text":"{\"delete\":[\"abcd1234\"],\"reason\":\"重复\"}"}]}}]}""",
            // SummarizeSessionTitleAsync
            """{"choices":[{"message":{"content":[{"type":"reasoning","text":"drafting"},{"type":"text","text":"{\"title\":\"协议加固回归测试\"}"}]}}]}""",
            // SummarizePersonaAsync
            """{"choices":[{"message":{"content":[{"type":"thinking","text":"notes"},{"type":"text","text":"喜欢写测试的工程型群友A"}]}}]}""",
            // DescribeAudioAsync
            """{"choices":[{"message":{"content":[{"type":"thought","text":"listening"},{"type":"text","text":"轻快钢琴旋律伴随清澈女声"}]}}]}"""
        ]);

        var auxHttp = new SyntheticModelHttp(() =>
        {
            var body = replyQueue.Dequeue();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        });

        var options = new ModelOptions
        {
            BaseUrl = "https://example.com/v1",
            ApiKey = "synthetic-key",
            Model = "synthetic-model",
            MusicUnderstandModel = "synthetic-audio-model",
            MusicSendAudioToModel = true
        };
        var client = new OpenAiClient(
            () => options,
            auxHttp,
            auxHttp,
            new NoopImageDownloader(),
            new NoopModelTransport());

        var sticker = await client.DescribeStickerAsync([1, 2, 3, 4], "image/png", CancellationToken.None);
        check(sticker.IsSticker == true && sticker.Desc == "狗头大笑" && sticker.Tags is { Count: 2 },
            "stage4 aux DescribeStickerAsync: parses multi-block array content and skips thought block");

        var curated = await client.CurateStickersAsync("#abcd1234 重复图", maxDelete: 2, CancellationToken.None);
        check(curated.Delete.SequenceEqual(["abcd1234"]) && curated.Reason == "重复",
            "stage4 aux CurateStickersAsync: parses multi-block array content and skips thought block");

        var title = await client.SummarizeSessionTitleAsync("测试协议加固与熔断器", null, CancellationToken.None);
        check(title == "协议加固回归测试",
            "stage4 aux SummarizeSessionTitleAsync: parses multi-block array content and skips reasoning block");

        var persona = await client.SummarizePersonaAsync("群友A", null, ["今天修了协议边界测试"], 80, CancellationToken.None);
        check(persona == "喜欢写测试的工程型群友A",
            "stage4 aux SummarizePersonaAsync: parses multi-block array content and skips thinking block");

        var audioDesc = await client.DescribeAudioAsync([1, 2, 3, 4], "mp3", "测试曲", "歌手A", CancellationToken.None);
        check(audioDesc == "轻快钢琴旋律伴随清澈女声",
            "stage4 aux DescribeAudioAsync: parses multi-block array content and skips thought block");
    }

    private sealed class SyntheticVoiceHttp(Func<HttpRequestMessage, HttpResponseMessage> handler) : IHttpFetcher
    {
        public int Calls;
        public TimeSpan Timeout => TimeSpan.FromSeconds(5);

        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, HttpCompletionOption completionOption, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Calls);
            return Task.FromResult(handler(request));
        }

        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct = default)
            => SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);

        public Task<HttpResponseMessage> GetAsync(string url, HttpCompletionOption completionOption, CancellationToken ct)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            return SendAsync(req, completionOption, ct);
        }

        public Task<HttpResponseMessage> GetAsync(string url, CancellationToken ct = default)
            => GetAsync(url, HttpCompletionOption.ResponseContentRead, ct);

        public Task<HttpResponseMessage> GetAsync(Uri url, HttpCompletionOption completionOption, CancellationToken ct = default)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            return SendAsync(req, completionOption, ct);
        }

        public Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken ct = default)
            => GetAsync(url, HttpCompletionOption.ResponseContentRead, ct);

        public Task<HttpResponseMessage> PostAsync(string url, HttpContent content, CancellationToken ct = default)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
            return SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
        }
    }

    private sealed class SyntheticModelHttp(Func<HttpResponseMessage> next) : IModelHttpFetcher
    {
        public TimeSpan Timeout => TimeSpan.FromSeconds(10);

        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, HttpCompletionOption completionOption, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(next());
        }

        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct = default)
            => SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);

        public Task<HttpResponseMessage> GetAsync(string url, HttpCompletionOption completionOption, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(next());
        }

        public Task<HttpResponseMessage> GetAsync(string url, CancellationToken ct = default)
            => GetAsync(url, HttpCompletionOption.ResponseContentRead, ct);

        public Task<HttpResponseMessage> GetAsync(Uri url, HttpCompletionOption completionOption, CancellationToken ct = default)
            => GetAsync(url.AbsoluteUri, completionOption, ct);

        public Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken ct = default)
            => GetAsync(url.AbsoluteUri, HttpCompletionOption.ResponseContentRead, ct);

        public Task<HttpResponseMessage> PostAsync(string url, HttpContent content, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(next());
        }
    }

    private sealed class EmptySecretsRepo : ISecretsRepository
    {
        public string? LoadApiKey() => null;
        public bool SaveApiKey(string? apiKey) => true;
        public string? LoadAgentServerKey() => null;
        public bool SaveAgentServerKey(string? apiKey) => true;
        public string? LoadNeteaseCookie() => null;
        public bool SaveNeteaseCookie(string? cookie) => true;
        public string? LoadTtsKey() => null;
        public bool SaveTtsKey(string? key) => true;
        public string? LoadOfficialSecret() => null;
        public bool SaveOfficialSecret(string? secret) => true;
        public string? LoadFeishuSecret() => null;
        public bool SaveFeishuSecret(string? secret) => true;
        public string? LoadFeishuEncryptKey() => null;
        public bool SaveFeishuEncryptKey(string? key) => true;
        public string? Load(string name) => null;
        public bool Save(string name, string? value) => true;
    }

    private sealed class NoopImageDownloader : IImageDownloader
    {
        public Func<long, CancellationToken, Task<IReadOnlyList<string>>>? RefreshUrls { get; set; }
        public int CacheHits => 0;
        public int RefreshedCount => 0;
        public Task<(byte[] Data, string Mime, string Ext)?> DownloadBytesAsync(string url, CancellationToken ct, long? messageId = null)
            => Task.FromResult<(byte[], string, string)?>(null);
    }

    private sealed class NoopModelTransport : IModelTransport
    {
        public Task<BuiltRequest> BuildAsync(
            IReadOnlyList<ChatMessage> window, string systemContent, IReadOnlyCollection<long> quotableIds,
            CancellationToken ct, SamplingProfile? sampling = null, string? promptCacheScope = null)
            => Task.FromResult(new BuiltRequest(new JsonObject(), 0, []));

        public Task<SendOutcome> SendAsync(JsonObject payload, int attachedImages, IReadOnlyList<long> attachedImageIds, CancellationToken ct)
            => Task.FromResult(new SendOutcome(string.Empty, false));
    }
}
