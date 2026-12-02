using System.Text.Json;
using System.Text.Json.Serialization;

namespace BotAgent.Domain.Messaging;

/// <summary>Fail-closed JSON codec and legacy fallback reconstructor for <see cref="MessageSegment" /> lists.</summary>
public static class MessageSegmentCodec
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public static string? Serialize(IReadOnlyList<MessageSegment>? segments)
    {
        if (segments is null || segments.Count == 0)
            return null;

        return JsonSerializer.Serialize(segments, Options);
    }

    public static IReadOnlyList<MessageSegment>? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            var list = JsonSerializer.Deserialize<MessageSegment[]>(json, Options);
            return list is { Length: > 0 } ? Array.AsReadOnly(list) : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Parses persisted JSON when valid; otherwise reconstructs from legacy <paramref name="legacyText" /> and <paramref name="legacyImages" />.</summary>
    public static IReadOnlyList<MessageSegment>? DeserializeOrFallback(
        string? segmentsJson,
        string? legacyText,
        IReadOnlyList<string>? legacyImages)
    {
        if (Deserialize(segmentsJson) is { Count: > 0 } parsed)
            return parsed;

        var reconstructed = new List<MessageSegment>();
        if (!string.IsNullOrEmpty(legacyText))
            reconstructed.Add(new TextSegment(legacyText));

        if (legacyImages is { Count: > 0 })
        {
            foreach (var url in legacyImages)
            {
                if (!string.IsNullOrWhiteSpace(url))
                    reconstructed.Add(new ImageSegment(Url: url));
            }
        }

        return reconstructed.Count > 0 ? reconstructed.AsReadOnly() : null;
    }

    /// <summary>Extracts deduplicated image URIs from structured segments in arrival order.</summary>
    public static IReadOnlyList<string>? ExtractImageUrls(IReadOnlyList<MessageSegment>? segments)
    {
        if (segments is null || segments.Count == 0)
            return null;

        var urls = new List<string>();
        foreach (var seg in segments)
        {
            if (seg is ImageSegment img && !string.IsNullOrWhiteSpace(img.Url)
                && !urls.Contains(img.Url, StringComparer.Ordinal))
            {
                urls.Add(img.Url);
            }
        }

        return urls.Count > 0 ? urls.AsReadOnly() : null;
    }
}
