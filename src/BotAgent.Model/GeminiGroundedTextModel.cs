using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BotAgent.Domain.Ports;
using BotAgent.Model.Net;
using BotAgent.Model.Protocols;

namespace BotAgent.Model;

/// <summary>The existing native Gemini grounding route. Owns protocol and credentials,
/// performs exactly one request, and never puts research-specific instructions into the prompt.</summary>
public sealed class GeminiGroundedTextModel(IModelHttpFetcher http, Func<ModelOptions> options) : IGroundedTextModel
{
    public async Task<GroundedTextResult> GenerateAsync(GroundedTextRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Prompt);
        if (!double.IsFinite(request.Temperature) || request.Temperature is < 0 or > 2
            || request.MaxOutputTokens < 1) throw new ArgumentOutOfRangeException(nameof(request));
        ct.ThrowIfCancellationRequested();
        try
        {
            // Capture the route and its credential from the same current configuration snapshot.
            var settings = options();
            var uri = BuildUri(settings);
            if (uri is null) return Failure("model_route_unavailable");
            var payload = new JsonObject
            {
                ["contents"] = new JsonArray(new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = new JsonArray(new JsonObject { ["text"] = request.Prompt })
                }),
                ["tools"] = new JsonArray(new JsonObject { ["google_search"] = new JsonObject() }),
                ["generationConfig"] = new JsonObject
                {
                    ["temperature"] = request.Temperature,
                    ["maxOutputTokens"] = request.MaxOutputTokens
                }
            };
            using var message = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
            };
            ApplyAuthentication(message, uri, settings.ApiKey.Trim());
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return Failure(ModelFault.StatusError(response.StatusCode), (int)response.StatusCode);
            var body = await Net.HttpContentBounds.ReadBoundedStringAsync(response.Content, Net.HttpContentBounds.DefaultModelTextLimitBytes, ct).ConfigureAwait(false);
            return Parse(body);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return Failure(ModelFault.SafeCode(ex)); }
    }

    private static GroundedTextResult Parse(string body)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(body); }
        catch (JsonException) { return Failure("model_malformed_response"); }
        if (root is not JsonObject rootObj) return Failure("model_malformed_response");

        if (rootObj.TryGetPropertyValue("candidates", out var candidatesNode) && candidatesNode is not null)
        {
            if (candidatesNode is not JsonArray candidates) return Failure("model_malformed_response");
            if (candidates.Count == 0) return new(null, [], []);
            if (candidates[0] is not JsonObject candidate) return Failure("model_malformed_response");
            return ParseCandidate(candidate);
        }

        return new(null, [], []);
    }

    private static GroundedTextResult ParseCandidate(JsonObject candidate)
    {
        var text = new StringBuilder();
        if (candidate["content"] is JsonObject content && content["parts"] is JsonArray parts)
        {
            foreach (var part in parts)
            {
                if (part is not JsonObject partObj || IsThoughtPart(partObj)) continue;
                if (TryReadString(partObj["text"], out var value) && !string.IsNullOrWhiteSpace(value))
                    text.Append(value.Trim()).Append('\n');
            }
        }

        var sources = ImmutableArray.CreateBuilder<GroundedTextSource>();
        var queries = ImmutableArray.CreateBuilder<string>();
        if (candidate["groundingMetadata"] is JsonObject metadata)
        {
            if (metadata["groundingChunks"] is JsonArray chunks)
            {
                foreach (var chunk in chunks)
                {
                    if (chunk is JsonObject chunkObj && chunkObj["web"] is JsonObject web)
                    {
                        TryReadString(web["title"], out var title);
                        TryReadString(web["uri"], out var uri);
                        sources.Add(new(title, uri));
                    }
                }
            }

            if (metadata["webSearchQueries"] is JsonArray searchQueries)
            {
                foreach (var query in searchQueries)
                {
                    if (TryReadString(query, out var value) && !string.IsNullOrWhiteSpace(value))
                        queries.Add(value);
                }
            }
        }

        var answer = text.ToString().Trim();
        return new(answer.Length == 0 ? null : answer, sources.ToImmutable(), queries.ToImmutable());
    }

    private static void ApplyAuthentication(HttpRequestMessage message, Uri uri, string apiKey)
    {
        if (IsNativeGoogleHost(uri))
        {
            message.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
            return;
        }

        message.Headers.TryAddWithoutValidation("Authorization", $"Bearer {apiKey}");
    }

    private static bool IsNativeGoogleHost(Uri uri)
        => string.Equals(uri.Host, "generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase)
           || uri.Host.EndsWith(".googleapis.com", StringComparison.OrdinalIgnoreCase);

    private static bool IsThoughtPart(JsonObject part)
        => part["thought"] is JsonValue val && val.TryGetValue<bool>(out var isThought) && isThought;

    private static bool TryReadString(JsonNode? node, out string? value)
    {
        if (node is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var text))
        {
            value = text;
            return true;
        }

        value = null;
        return false;
    }

    private static Uri? BuildUri(ModelOptions settings)
    {
        var baseUrl = settings.ModelBaseUrl?.Trim();
        var model = settings.Model?.Trim();
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(model)
            || string.IsNullOrWhiteSpace(settings.ApiKey)) return null;
        if (!ProtocolEndpoint.TryEncodeGeminiModelPath(model, out var modelPath)) return null;
        var trimmed = baseUrl.TrimEnd('/');
        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[..^3];
        return Uri.TryCreate($"{trimmed}/v1beta/models/{modelPath}:generateContent",
            UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 ? uri : null;
    }

    private static GroundedTextResult Failure(string code, int? status = null) => new(null, [], [], code, status);
}
