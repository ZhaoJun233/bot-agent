using System.Net;
using System.Reflection;
using BotAgent.Adapters.Net;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Music;
using BotAgent.Domain.Ports;
using BotAgent.Services.Agent;
using BotAgent.Services.Music;
using BotAgent.Services.Qq;

internal static class MusicReceiptChecks
{
    private static void Require(bool value, string reason) { if (!value) throw new InvalidOperationException(reason); }
    private static MusicUseCase UseCase(IChatChannelSource source, List<string> logs)
    {
        var http = DispatchProxy.Create<IHttpFetcher, SearchHttp>();
        var catalog = new NeteaseMusicClient(http, () => null, () => "https://example.com", logs.Add);
        var music = new MusicService(null!, catalog, null!, null!, () => new(), "", null!, logs.Add);
        var useCase = new MusicUseCase(music, source, logs.Add);
        useCase.BindDirect(new SyntheticMusicContribution(useCase.CreateHostPorts()));
        return useCase;
    }

    private sealed class SyntheticMusicContribution(IMusicHostPorts ports) : IMusicRuntimeContribution
    {
        public string? LastTestHeader => null;
        public Task<string?> TestByNameAsync(string song, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<string?> DescribeShareAsync(string platform, string? songId, string? title, string? artist,
            string? pageUrl, string? directAudioUrl, string sender, CancellationToken ct) => Task.FromResult<string?>(null);
        public bool TryBeginListen(string sourceKey, int cooldownSeconds, DateTimeOffset now, out string reason)
        { reason = ""; return true; }
        public void AddNote(string sourceKey, string note) { }
        public bool HasNote(string sourceKey) => false;
        public string? TakeNote(string sourceKey) => null;
        public bool TryRecordShare(string sourceKey, string songId, TimeSpan dedupWindow, DateTimeOffset now) => true;
        public void ClearConversation(string sourceKey) { }
        public Task<string?> ListenAsync(string sourceKey, string song, string requester, CancellationToken ct)
            => Task.FromResult<string?>(null);
        public async Task<MusicSendOutcome> ShareWithReceiptAsync(string song, bool isGroup, long targetId, CancellationToken ct)
        {
            var songId = await ports.ResolveSongIdByNameAsync(song, ct);
            if (songId is null) return new(false, false, false, null, null, null);
            var card = await ports.SendMusicAsync(isGroup, targetId, songId, song, ct);
            if (card.HasDeliveryReceipt || card.Ok)
            {
                var confirmed = card.Ok && (!card.HasDeliveryReceipt || card.DeliverySucceeded);
                return card with { Ok = confirmed };
            }
            var link = await ports.SendTextAsync(isGroup, targetId, $"https://music.163.com/song?id={songId}", ct);
            return link with { Ok = link.Ok && (!link.HasDeliveryReceipt || link.DeliverySucceeded) };
        }
    }
    public static async Task RunAsync(Func<string, Func<Task>, Task> test)
    {
        await test("music page alone never becomes an audio request", async () =>
        {
            var paths = await DescribePathsAsync(null);
            Require(paths.Count == 0, "page used as audio");
        });
        await test("music card downloads only the direct audio link", async () =>
        {
            var paths = await DescribePathsAsync("https://example.com/audio");
            Require(paths.SequenceEqual(new[] { "/audio" }), "wrong audio route");
        });
        await test("music use case preserves every structured result without fallback", async () =>
        {
            foreach (var result in new[] { DeliveryResult.Unknown("synthetic_unknown"), DeliveryResult.Throttled(7),
                DeliveryResult.Rejected("synthetic_denied"), DeliveryResult.Degraded("10002", "music"), DeliveryResult.Ok("10002") })
            {
                var source = DispatchProxy.Create<IChatChannelSource, MusicSource>(); var fake = (MusicSource)(object)source;
                fake.Result = new(result.IsSuccess, result.IsSuccess ? 10002 : 0) { Delivery = result, DeliveredText = result.IsSuccess ? "synthetic-confirmed" : null };
                var sent = await ((IMusicUseCase)UseCase(source, new())).ShareWithReceiptAsync("synthetic-song", true, 10001);
                Require(sent == fake.Result && fake.MusicCalls == 1 && fake.LegacyCalls == 0 && fake.TextCalls == 0, "structured music receipt collapsed or retried");
            }
        });
        await test("music use case rejects contradictory bool success with unknown receipt", async () =>
        {
            var source = DispatchProxy.Create<IChatChannelSource, MusicSource>(); var fake = (MusicSource)(object)source;
            fake.Result = new(true) { Delivery = DeliveryResult.Unknown("synthetic_unknown") };
            var sent = await ((IMusicUseCase)UseCase(source, new())).ShareWithReceiptAsync("synthetic-song", false, 10001);
            Require(!sent.Ok && sent.Delivery?.Status == DeliveryStatus.Unknown && fake.TextCalls == 0, "unknown music claimed success");
        });
        await test("music legacy boolean failure retains one link fallback and its receipt", async () =>
        {
            var source = DispatchProxy.Create<IChatChannelSource, MusicSource>(); var fake = (MusicSource)(object)source;
            fake.Result = new(false); fake.TextResult = new(false) { Delivery = DeliveryResult.Unknown("synthetic_link_unknown") };
            var sent = await ((IMusicUseCase)UseCase(source, new())).ShareWithReceiptAsync("synthetic-song", true, 10001);
            Require(sent == fake.TextResult && fake.TextCalls == 1 && fake.LastText == "https://music.163.com/song?id=10001", "legacy fallback changed or lost receipt");
        });
        await test("music receipt log contains no song or transmitted text", async () =>
        {
            var source = DispatchProxy.Create<IChatChannelSource, MusicSource>(); var fake = (MusicSource)(object)source;
            fake.Result = new(true) { Delivery = DeliveryResult.Degraded("10002", "music"), DeliveredText = "synthetic-transmitted" };
            var logs = new List<string>();
            var sent = await ((IMusicUseCase)UseCase(source, logs)).ShareWithReceiptAsync("synthetic-private-song", true, 10001);
            Require(sent.Ok && logs.All(line => !line.Contains("synthetic-private-song") && !line.Contains("synthetic-transmitted")), "music receipt log leaks body");
        });
    }
    private static async Task<List<string>> DescribePathsAsync(string? directAudioUrl)
    {
        var catalogHttp = DispatchProxy.Create<IHttpFetcher, AudioHttp>();
        var http = DispatchProxy.Create<IHttpFetcher, AudioHttp>();
        var catalog = new NeteaseMusicClient(catalogHttp, () => null, () => "https://example.com", _ => { });
        var resolver = new MusicAudioResolver(http, () => [], () => 128, () => 1024, _ => { });
        var brain = new OpenAiClient(new(new()), http, http, DispatchProxy.Create<IImageDownloader, MusicSource>(),
            DispatchProxy.Create<IModelTransport, MusicSource>());
        var service = new MusicService(new Songs(), catalog, resolver, brain, () => new(), "",
            DispatchProxy.Create<IAudioCache, MusicSource>(), _ => { });
        var ports = new MusicUseCase(service, DispatchProxy.Create<IChatChannelSource, MusicSource>(), _ => { }).CreateHostPorts();
        var note = await ports.DescribeShareAsync("qq", "10001", "synthetic", null, "https://example.com/page",
            directAudioUrl, "synthetic", CancellationToken.None);
        Require(((AudioHttp)(object)catalogHttp).Paths.SequenceEqual(new[] { "/song/url/v1" }), "unexpected catalog route");
        Require(!string.IsNullOrWhiteSpace(note), "missing fallback note");
        return ((AudioHttp)(object)http).Paths;
    }

    private sealed class Songs : IMusicRepository
    {
        public IReadOnlyList<HeardSong> Recent(int count) => [];
        public HeardSong? Get(string key) => null;
        public HeardSong Remember(HeardSong song) => song;
    }

    public class AudioHttp : DispatchProxy
    {
        public List<string> Paths { get; } = [];
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == "get_Timeout") return TimeSpan.FromSeconds(10);
            if (method?.Name != "SendAsync" || args is not [HttpRequestMessage { RequestUri: { } uri }, ..])
                throw new InvalidOperationException("unexpected audio transport");
            Paths.Add(uri.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    public class SearchHttp : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == "SendAsync" && args?[0] is HttpRequestMessage request && request.RequestUri?.AbsolutePath == "/search")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"result\":{\"songs\":[{\"id\":10001,\"name\":\"synthetic-song\"}]}}") });
            throw new InvalidOperationException("unexpected_music_search_call");
        }
    }
    public class MusicSource : DispatchProxy
    {
        public SendResult Result { get; set; } = new(true);
        public SendResult TextResult { get; set; } = new(true);
        public int MusicCalls { get; private set; }
        public int LegacyCalls { get; private set; }
        public int TextCalls { get; private set; }
        public string? LastText { get; private set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == "get_IsConnected") return true;
            if (method?.Name == "SendMusicWithReceiptAsync") { MusicCalls++; return Task.FromResult(Result); }
            if (method?.Name == "SendMusicAsync") { LegacyCalls++; return Task.FromResult(Result.Ok); }
            if (method?.Name == "SendTextAsync") { TextCalls++; LastText = (string)args![2]!; return Task.FromResult(TextResult); }
            throw new InvalidOperationException("unexpected_music_source_call");
        }
    }
}
