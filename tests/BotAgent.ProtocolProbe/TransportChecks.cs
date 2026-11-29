using System.Net;
using System.Text.Json.Nodes;
using BotAgent.Domain.Model;
using BotAgent.Model;
using BotAgent.Services;

internal static class TransportChecks
{
    internal static async Task RunAsync(Action<bool, string> check, JsonObject payload, IReadOnlyDictionary<ModelProtocol, string> replies)
    {
        var clock = PromptCacheChecks.ProbeClock;
        ModelClock.Initialize(clock);
        ModelLogging.WriteHandler = (_, _) => { };
        ModelLogging.WarnHandler = (_, _) => { };
        foreach (var (protocol, reply) in replies)
        {
            var route = new ModelProviderRoute("synthetic", "https://example.com/v1", "example-model", protocol == ModelProtocol.Ollama ? "" : "synthetic-key", protocol);
            var http = new FakeHttp((_, _) => Task.FromResult(Response(reply)));
            var transport = Transport(http);
            var outcome = await transport.SendAsync(payload, 1, [10001], route, CancellationToken.None);
            check(ModelJson.HasChoices(outcome.Json) && http.Calls == 1, protocol + " transport normalized");
            check((await new ProviderConnectionTester(http).TestAsync(route)).Succeeded, protocol + " tester normalized");
            var malformed = new FakeHttp((_, _) => Task.FromResult(Response("[]")));
            check(!(await new ProviderConnectionTester(malformed).TestAsync(route)).Succeeded, protocol + " tester rejects malformed");
        }
        var native = new ModelProviderRoute("synthetic", "https://example.com/v1", "example-model", "synthetic-key", ModelProtocol.AnthropicMessages);
        var attempts = 0;
        var transient = new FakeHttp((_, _) => Task.FromResult(++attempts == 1 ? Response("", HttpStatusCode.TooManyRequests) : Response(replies[native.Protocol])));
        check(ModelJson.HasChoices((await Transport(transient).SendAsync(payload, 0, [], native, default)).Json) && attempts == 2, "429 retried once");
        var alwaysFail = new FakeHttp((_, _) => Task.FromResult(Response("synthetic untrusted body", HttpStatusCode.ServiceUnavailable)));
        try { await Transport(alwaysFail).SendAsync(payload, 0, [], native, default); check(false, "503 fails"); }
        catch (ModelFault fault) { check(fault.ErrorCode == "model_upstream_error" && alwaysFail.Calls == 2 && !fault.ToString().Contains("synthetic untrusted body"), "503 bounded safe failure"); }
        var unauthorized = new FakeHttp((_, _) => Task.FromResult(Response("", HttpStatusCode.Unauthorized)));
        try { await Transport(unauthorized).SendAsync(payload, 0, [], native, default); check(false, "401 fails"); }
        catch (ModelFault fault) { check(fault.ErrorCode == "model_auth_failed" && unauthorized.Calls == 1, "401 no retry"); }
        var stripped = false;
        var emptyAttempts = 0;
        var imageFallback = new FakeHttp(async (request, ct) =>
        {
            emptyAttempts++;
            var body = await request.Content!.ReadAsStringAsync(ct);
            if (emptyAttempts == 3) stripped = !body.Contains("AA==") && body.Contains("Synthetic prompt");
            return Response(emptyAttempts < 3 ? """{"content":[]}""" : replies[native.Protocol]);
        });
        var fallback = await Transport(imageFallback).SendAsync(payload, 1, [10001], native, default);
        check(fallback.TextOnlyRetry && stripped && imageFallback.Calls == 3, "native empty response and image stripping fallback");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var cancelledHttp = new FakeHttp((_, _) => Task.FromResult(Response(replies[native.Protocol])));
        try { await Transport(cancelledHttp).SendAsync(payload, 0, [], native, cancel.Token); check(false, "cancelled call fails"); }
        catch (OperationCanceledException) { check(cancelledHttp.Calls == 0, "caller cancellation no network no retries"); }
        var oversized = new FakeHttp((_, _) => Task.FromResult(Response(new string(' ', 65537))));
        check((await new ProviderConnectionTester(oversized).TestAsync(native)).ErrorCode == "model_response_too_large", "tester size bound preserved");
        var hugeBody = new StringContent(new string('a', 512));
        var tooLargeThrown = false;
        try { await BotAgent.Model.Net.HttpContentBounds.ReadBoundedStringAsync(hugeBody, 128, default); }
        catch (InvalidDataException) { tooLargeThrown = true; }
        check(tooLargeThrown, "HttpContentBounds rejects oversized string body cleanly");
        var smallBytes = await BotAgent.Model.Net.HttpContentBounds.TryReadBoundedBytesAsync(new StringContent("synthetic"), 64, default);
        check(smallBytes.Ok && !smallBytes.TooLarge && smallBytes.Data.Length == 9, "HttpContentBounds reads bounded bytes within limit");

        // 1B-1: thinking-only empty HTTP 200 retry + HttpRequestException bounded 2x retry
        var thinkingOnly = """{"choices":[{"message":{"content":"","reasoning_content":"deep thinking"}}]}""";
        var thinkingArray = """{"choices":[{"message":{"content":[{"type":"thought","text":"hidden thought"}]}}]}""";
        check(!ModelJson.HasNonEmptyChoiceContent(thinkingOnly), "thinking-only string content rejected");
        check(!ModelJson.HasNonEmptyChoiceContent(thinkingArray), "thought-only content array rejected");
        check(ModelJson.HasNonEmptyChoiceContent("""{"choices":[{"message":{"content":null,"tool_calls":[{"id":"t1"}]}}]}"""),
            "tool_calls choice accepted");

        var thinkCalls = 0;
        var thinkRetryHttp = new FakeHttp((_, _) => Task.FromResult(++thinkCalls == 1 ? Response(thinkingOnly) : Response(replies[ModelProtocol.OpenAiChat])));
        var openAiRoute = new ModelProviderRoute("synthetic", "https://example.com/v1", "example-model", "synthetic-key");
        var thinkOutcome = await Transport(thinkRetryHttp).SendAsync(payload, 0, [], openAiRoute, default);
        check(thinkCalls == 2 && ModelJson.HasNonEmptyChoiceContent(thinkOutcome.Json), "thinking-only HTTP 200 triggers retry");

        var netCalls = 0;
        var transientNetHttp = new FakeHttp((_, _) =>
        {
            netCalls++;
            if (netCalls <= 2) throw new HttpRequestException("synthetic reset");
            return Task.FromResult(Response(replies[ModelProtocol.OpenAiChat]));
        });
        var netOutcome = await Transport(transientNetHttp).SendAsync(payload, 0, [], openAiRoute, default);
        check(netCalls == 3 && ModelJson.HasNonEmptyChoiceContent(netOutcome.Json), "HttpRequestException retries twice and recovers on third attempt");

        var alwaysNetFail = new FakeHttp((_, _) => throw new HttpRequestException("synthetic persistent reset"));
        try { await Transport(alwaysNetFail).SendAsync(payload, 0, [], openAiRoute, default); check(false, "persistent network fault fails"); }
        catch (ModelFault fault) { check(fault.ErrorCode == "model_network_error" && alwaysNetFail.Calls == 3, "HttpRequestException exhausts after 3 attempts"); }

        // 1B-1: FastReply backup model protection + HTTP 400 / model_content_unsupported non-breaker
        var fastOptions = new ModelOptions
        {
            BaseUrl = "https://example.com/v1",
            ApiKey = "synthetic-key",
            Model = "main-model",
            FastReply = true,
            FastModel = "fast-model"
        };
        var sentModels = new List<(string? Host, string? Model)>();
        var primaryHardFail = false;
        var return400 = false;
        var failoverHttp = new FakeHttp(async (req, ct) =>
        {
            var bodyJson = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!;
            var reqModel = bodyJson["model"]?.GetValue<string>();
            sentModels.Add((req.RequestUri?.Host, reqModel));
            if (req.RequestUri?.Host == "primary.example.com")
            {
                if (return400) return Response("""{"error":{"message":"bad request"}}""", HttpStatusCode.BadRequest);
                if (primaryHardFail) return Response("upstream fail", HttpStatusCode.ServiceUnavailable);
            }
            return Response("""{"choices":[{"message":{"content":"{\"action\":\"reply\",\"suitability\":90,\"reply\":\"synthetic ok\"}"}}]}""");
        });
        var primaryRoute = new ModelProviderRoute("primary", "https://primary.example.com/v1", "primary-route-model", "k1");
        var backupRoute = new ModelProviderRoute("backup", "https://backup.example.com/v1", "backup-own-model", "k2");
        var routes = new Dictionary<string, ModelProviderRoute> { ["primary"] = primaryRoute, ["backup"] = backupRoute };
        var runner = new BotAgent.Services.Resilience.ProviderFailoverRunner(
            [new("primary", 0), new("backup", 1)],
            clock: () => clock.Now,
            failureThreshold: 1,
            cooldown: TimeSpan.FromMinutes(5));
        var client = new OpenAiClient(
            () => fastOptions,
            failoverHttp,
            failoverHttp,
            new ImageDownloader(failoverHttp) { AllowPrivateHosts = false },
            new ModelTransport(() => fastOptions, failoverHttp, failoverHttp, new ImageDownloader(failoverHttp), failoverHttp.Timeout),
            runner,
            routes);
        var msgs = new[] { new BotAgent.Domain.Conversation.ChatMessage { Role = BotAgent.Domain.Conversation.MessageRole.Peer, Text = "synthetic hello", Timestamp = DateTimeOffset.UnixEpoch } };
        return400 = true;
        var after400 = await client.CompleteAsync(msgs);
        check(after400.Reply == "synthetic ok"
              && sentModels[^2] == ("primary.example.com", "fast-model")
              && sentModels[^1] == ("backup.example.com", "backup-own-model")
              && runner.Snapshots().Single(s => s.ProviderId == "primary").ConsecutiveHardFailures == 0,
            "FastReply uses fast-model on primary, backup keeps own model, and HTTP 400 does not trip primary breaker");
        check(!OpenAiClient.IsHardProviderFailure(new ModelFault("model_content_unsupported"))
              && !OpenAiClient.IsHardProviderFailure(new ModelFault("model_http_error", HttpStatusCode.BadRequest))
              && OpenAiClient.IsHardProviderFailure(new ModelFault("model_upstream_error", HttpStatusCode.ServiceUnavailable)),
            "IsHardProviderFailure keeps 400 and model_content_unsupported soft");

        check(clock.Delays > 0, "retry uses injected clock");
    }
    private static ModelTransport Transport(FakeHttp http) => new(() => new ModelOptions(), http, http, new ImageDownloader(http), http.Timeout);
    private static HttpResponseMessage Response(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(body) };
}
