using System.Net;
using System.Text.Json.Nodes;
using BotAgent.Domain.Model;
using BotAgent.Domain.Ports;
using BotAgent.Model;
using BotAgent.Model.Protocols;

internal static class EndpointChecks
{
    internal static async Task RunAsync(Action<bool, string> check, JsonObject payload)
    {
        var legacy = new ModelProviderRoute("synthetic", "https://example.com/v1", "example-model", "synthetic-key");
        var (_, _, _, key) = legacy;
        check(legacy.Protocol == ModelProtocol.OpenAiChat && key == "synthetic-key", "legacy route defaults and deconstruction");
        check(!legacy.ToString().Contains(key), "route diagnostics exclude credentials");
        var paths = new Dictionary<ModelProtocol, string>
        {
            [ModelProtocol.OpenAiChat] = "/v1/chat/completions",
            [ModelProtocol.OpenAiResponses] = "/v1/responses",
            [ModelProtocol.AnthropicMessages] = "/v1/messages",
            [ModelProtocol.GeminiGenerateContent] = "/v1/models/example-model:generateContent",
            [ModelProtocol.AzureOpenAi] = "/v1/openai/deployments/example-model/chat/completions",
            [ModelProtocol.Ollama] = "/v1/api/chat"
        };
        foreach (var (protocol, path) in paths)
        {
            var route = legacy with { Protocol = protocol };
            using var request = ModelProtocolAdapter.CreateRequest(route, payload);
            check(request.RequestUri!.AbsolutePath == path, protocol + " exact native endpoint");
            var header = protocol switch { ModelProtocol.AnthropicMessages => "x-api-key", ModelProtocol.GeminiGenerateContent => "x-goog-api-key", ModelProtocol.AzureOpenAi => "api-key", _ => "Authorization" };
            check(request.Headers.Contains(header), protocol + " native auth header");
            if (header != "Authorization") check(!request.Headers.Contains("Authorization"), protocol + " no bearer credential cross-talk");
            using var full = ModelProtocolAdapter.CreateRequest(route with { BaseUrl = "https://example.com" + path + "?synthetic=1" }, payload);
            check(full.RequestUri!.AbsolutePath == path && full.RequestUri.Query.Contains("synthetic=1"), protocol + " full endpoint query preservation");
            try { using var _ = ModelProtocolAdapter.CreateRequest(route with { ApiKey = "" }, payload); check(protocol == ModelProtocol.Ollama, protocol + " empty credential accepted only for Ollama"); }
            catch (ModelFault fault) { check(protocol != ModelProtocol.Ollama && fault.ErrorCode == "model_credential_missing", protocol + " credential required"); }
        }
        using var azure = ModelProtocolAdapter.CreateRequest(legacy with { BaseUrl = "https://example.com/openai", Protocol = ModelProtocol.AzureOpenAi, Options = new(AzureDeployment: "deployment", AzureApiVersion: "2024-10-21") }, payload);
        check(azure.RequestUri!.AbsolutePath == "/openai/deployments/deployment/chat/completions", "Azure resource prefix once");
        check(azure.RequestUri.Query == "?api-version=2024-10-21", "Azure configured API version");
        using var gemini = ModelProtocolAdapter.CreateRequest(legacy with { BaseUrl = "https://example.com/v1beta/models/example-model:generateContent?synthetic=1", Protocol = ModelProtocol.GeminiGenerateContent }, payload, true);
        check(gemini.RequestUri!.Query.Contains("synthetic=1") && gemini.RequestUri.Query.Contains("alt=sse"), "Gemini streaming preserves query");
        using var ollama = ModelProtocolAdapter.CreateRequest(legacy with { BaseUrl = "http://example.com/api", ApiKey = "", Protocol = ModelProtocol.Ollama }, payload);
        check(ollama.RequestUri!.AbsolutePath == "/api/chat" && !ollama.Headers.Contains("Authorization"), "Ollama api prefix and optional auth");
        var custom = (JsonObject)payload.DeepClone(); custom["temperature"] = 1.7; custom["top_p"] = 0.8;
        using var anthropic = ModelProtocolAdapter.CreateRequest(legacy with { Protocol = ModelProtocol.AnthropicMessages, Options = new(AnthropicVersion: "2023-06-01") }, custom);
        var anthropicBody = JsonNode.Parse(await anthropic.Content!.ReadAsStringAsync())!;
        check(anthropicBody["temperature"]!.GetValue<double>() == 1 && anthropicBody["top_p"] is null, "Anthropic native sampling range");
        check(anthropic.Headers.GetValues("anthropic-version").Single() == "2023-06-01", "Anthropic version header");
        foreach (var url in new[] { "file:///synthetic", "https://synthetic:secret@example.com/v1", "https://example.com/v1#synthetic" })
        {
            try { using var _ = ModelProtocolAdapter.CreateRequest(legacy with { BaseUrl = url }, payload); check(false, "unsafe endpoint rejected"); }
            catch (ModelFault fault) { check(fault.ErrorCode == "model_route_unavailable", "unsafe endpoint rejected"); }
        }
        var response = JsonNode.Parse(ModelProtocolAdapter.NormalizeResponse(ModelProtocol.GeminiGenerateContent,
            """{"candidates":[{"content":{"parts":[{"functionCall":{"name":"lookup","args":{}},"thoughtSignature":"synthetic-signature"}]}}]}"""))!;
        var message = response["choices"]![0]!["message"]!.DeepClone();
        var continuation = new JsonObject { ["model"] = "example-model", ["messages"] = new JsonArray(message) };
        using var continued = ModelProtocolAdapter.CreateRequest(legacy with { Protocol = ModelProtocol.GeminiGenerateContent }, continuation);
        check((await continued.Content!.ReadAsStringAsync()).Contains("thoughtSignature"), "Gemini tool thought signature round-trip");
        var normalized = ModelProtocolAdapter.NormalizeResponse(ModelProtocol.Ollama, """{"message":{"content":"OK"}}""");
        check(ModelJson.ReadUsage(normalized) == (0, 0), "missing native usage stays numeric zero");
        try { ModelProtocolAdapter.NormalizeResponse(ModelProtocol.OpenAiResponses, """{"status":"failed","output":[]}"""); check(false, "failed Responses status"); }
        catch (ModelFault fault) { check(fault.ErrorCode == "model_upstream_error", "failed Responses status"); }

        Uri? groundedUri = null;
        var groundedReply = """{"candidates":[{"content":{"parts":[{"text":"synthetic grounded"}]},"groundingMetadata":{"groundingChunks":[{"web":{"title":"Wiki","uri":"https://example.com"}}]}}]}""";
        var groundedHttp = new FakeHttp((req, _) =>
        {
            groundedUri = req.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(groundedReply) });
        });
        var single = await new GeminiGroundedTextModel(groundedHttp, () => new ModelOptions
            { BaseUrl = "https://example.com/v1", ApiKey = "synthetic-key", Model = "example-model" })
            .GenerateAsync(new GroundedTextRequest("synthetic", 0.2, 128), CancellationToken.None);
        check(single.ErrorCode is null && single.Text == "synthetic grounded"
            && groundedUri?.AbsolutePath == "/v1beta/models/example-model:generateContent",
            "GeminiGroundedTextModel single-segment path preserved");

        var grouped = await new GeminiGroundedTextModel(groundedHttp, () => new ModelOptions
            { BaseUrl = "https://example.com/v1", ApiKey = "synthetic-key", Model = "group/bot" })
            .GenerateAsync(new GroundedTextRequest("synthetic", 0.2, 128), CancellationToken.None);
        check(grouped.ErrorCode is null
            && groundedUri?.AbsolutePath == "/v1beta/models/group/bot:generateContent"
            && !groundedUri.AbsoluteUri.Contains("%2F", StringComparison.OrdinalIgnoreCase),
            "GeminiGroundedTextModel grouped model keeps slash path unescaped");

        var beforeBad = groundedHttp.Calls;
        foreach (var badModel in new[] { "../evil", "a//b", "bot?x=1" })
        {
            var badRoute = await new GeminiGroundedTextModel(groundedHttp, () => new ModelOptions
                { BaseUrl = "https://example.com/v1", ApiKey = "synthetic-key", Model = badModel })
                .GenerateAsync(new GroundedTextRequest("synthetic", 0.2, 128), CancellationToken.None);
            check(badRoute.ErrorCode == "model_route_unavailable" && groundedHttp.Calls == beforeBad,
                "GeminiGroundedTextModel rejects unsafe model segments fail-closed");
        }

        var htmlHttp = new FakeHttp((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("<html>502</html>") }));
        var invalidJson = await new GeminiGroundedTextModel(htmlHttp, () => new ModelOptions
            { BaseUrl = "https://example.com/v1", ApiKey = "synthetic-key", Model = "example-model" })
            .GenerateAsync(new GroundedTextRequest("synthetic", 0.2, 128), CancellationToken.None);
        check(invalidJson.ErrorCode == "model_malformed_response", "GeminiGroundedTextModel returns model_malformed_response on non-JSON body");

        // Stage 4 Batch 4A: GeminiGroundedTextModel thought filtering, empty candidates/non-array resilience, native Google x-goog-api-key
        string? capturedGoogleKey = null;
        bool? capturedGoogleAuth = null;
        var thoughtReply = """
            {"candidates":[{"content":{"parts":[{"text":"internal chain","thought":true},{"text":"visible answer"},{"text":123}]},"groundingMetadata":{"groundingChunks":"not-an-array","webSearchQueries":42}}]}
            """;
        var nativeGoogleHttp = new FakeHttp((req, _) =>
        {
            capturedGoogleKey = req.Headers.TryGetValues("x-goog-api-key", out var vals) ? vals.SingleOrDefault() : null;
            capturedGoogleAuth = req.Headers.Contains("Authorization");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(thoughtReply) });
        });
        var nativeGoogle = await new GeminiGroundedTextModel(nativeGoogleHttp, () => new ModelOptions
            { BaseUrl = "https://generativelanguage.googleapis.com/v1", ApiKey = "synthetic-google-key", Model = "example-model" })
            .GenerateAsync(new GroundedTextRequest("synthetic", 0.2, 128), CancellationToken.None);
        check(nativeGoogle.ErrorCode is null
            && nativeGoogle.Text == "visible answer"
            && capturedGoogleKey == "synthetic-google-key"
            && capturedGoogleAuth == false,
            "GeminiGroundedTextModel uses x-goog-api-key on native Google host, skips thought parts and non-array metadata");

        var emptyCandHttp = new FakeHttp((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("""{"candidates":[]}""") }));
        var emptyCand = await new GeminiGroundedTextModel(emptyCandHttp, () => new ModelOptions
            { BaseUrl = "https://example.com/v1", ApiKey = "synthetic-key", Model = "example-model" })
            .GenerateAsync(new GroundedTextRequest("synthetic", 0.2, 128), CancellationToken.None);
        check(emptyCand.ErrorCode is null && emptyCand.Text is null && emptyCand.Sources.Length == 0,
            "GeminiGroundedTextModel skips empty candidates array without throwing");

        var badCandHttp = new FakeHttp((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("""{"candidates":"not-array"}""") }));
        var badCand = await new GeminiGroundedTextModel(badCandHttp, () => new ModelOptions
            { BaseUrl = "https://example.com/v1", ApiKey = "synthetic-key", Model = "example-model" })
            .GenerateAsync(new GroundedTextRequest("synthetic", 0.2, 128), CancellationToken.None);
        check(badCand.ErrorCode == "model_malformed_response",
            "GeminiGroundedTextModel returns model_malformed_response when candidates is not an array");

        // Stage 4 Batch 4A: ProtocolEndpoint GeminiPath per-segment encoding preserves legal slashes and fails closed on unsafe segments
        var groupedPayload = (JsonObject)payload.DeepClone();
        groupedPayload["model"] = "group/example-model";
        using var geminiGrouped = ModelProtocolAdapter.CreateRequest(legacy with { Protocol = ModelProtocol.GeminiGenerateContent, ModelName = "group/example-model" }, groupedPayload);
        check(geminiGrouped.RequestUri!.AbsolutePath == "/v1/models/group/example-model:generateContent"
            && !geminiGrouped.RequestUri.AbsoluteUri.Contains("%2F", StringComparison.OrdinalIgnoreCase),
            "ProtocolEndpoint GeminiPath preserves legal slash separators across model segments");

        var prefixedPayload = (JsonObject)payload.DeepClone();
        prefixedPayload["model"] = "models/publishers/google/example-model";
        using var geminiPrefixed = ModelProtocolAdapter.CreateRequest(legacy with { Protocol = ModelProtocol.GeminiGenerateContent }, prefixedPayload);
        check(geminiPrefixed.RequestUri!.AbsolutePath == "/v1/models/publishers/google/example-model:generateContent",
            "ProtocolEndpoint GeminiPath strips leading models/ prefix and preserves remaining segments");

        foreach (var badGeminiModel in new[] { "../evil", "a//b", "bot?x=1", "bad%20seg" })
        {
            var badPayload = (JsonObject)payload.DeepClone();
            badPayload["model"] = badGeminiModel;
            try
            {
                using var _ = ModelProtocolAdapter.CreateRequest(legacy with { Protocol = ModelProtocol.GeminiGenerateContent }, badPayload);
                check(false, "ProtocolEndpoint GeminiPath rejects unsafe model segment: " + badGeminiModel);
            }
            catch (ModelFault fault)
            {
                check(fault.ErrorCode == "model_route_unavailable",
                    "ProtocolEndpoint GeminiPath rejects unsafe model segment fail-closed: " + badGeminiModel);
            }
        }

        // Stage 4 Batch 4A: ModelChoiceContentExtractor string + multi-block array + thought skipping
        check(ModelChoiceContentExtractor.ExtractText("""{"choices":[{"message":{"content":"hello world"}}]}""") == "hello world",
            "ModelChoiceContentExtractor extracts plain string content");
        check(ModelChoiceContentExtractor.ExtractText("""{"choices":[{"message":{"content":[{"type":"thought","text":"secret"},{"type":"thinking","text":"hidden"},{"thought":true,"text":"flag"},{"type":"reasoning","text":"why"},{"type":"text","text":"part1"},{"type":"text","text":123},{"type":"text","text":"-part2"}]}}]}""") == "part1-part2",
            "ModelChoiceContentExtractor concatenates visible array blocks and skips thought/thinking/reasoning blocks");
        check(ModelChoiceContentExtractor.ExtractText("""{"choices":[{"message":{"content":[{"type":"thought","text":"only thought"}]}}]}""") is null,
            "ModelChoiceContentExtractor returns null for thought-only content array");
        check(ModelChoiceContentExtractor.ExtractText("{not-json") is null
            && ModelChoiceContentExtractor.ExtractText("""{"choices":[]}""") is null,
            "ModelChoiceContentExtractor returns null safely on malformed or empty choices JSON");
    }
}
