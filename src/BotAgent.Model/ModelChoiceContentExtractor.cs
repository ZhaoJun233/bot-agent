using System.Text;
using System.Text.Json;

namespace BotAgent.Model;

/// <summary>
/// Extracts visible text from OpenAI-compatible <c>choices[0].message.content</c>,
/// supporting both string and multi-block array payloads while skipping thought/thinking/reasoning blocks.
/// </summary>
public static class ModelChoiceContentExtractor
{
    public static string? ExtractText(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            return ExtractText(doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string? ExtractText(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
        {
            return null;
        }

        var first = choices[0];
        if (first.ValueKind != JsonValueKind.Object ||
            !first.TryGetProperty("message", out var message) ||
            message.ValueKind != JsonValueKind.Object ||
            !message.TryGetProperty("content", out var content))
        {
            return null;
        }

        return ExtractContentElement(content);
    }

    public static string? ExtractContentElement(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString();
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var sb = new StringBuilder();
        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object || IsThoughtBlock(part))
            {
                continue;
            }

            if (part.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
            {
                sb.Append(textProp.GetString());
            }
        }

        return sb.Length == 0 ? null : sb.ToString();
    }

    public static string? ExtractReasoningElement(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object) return null;

        if (message.TryGetProperty("reasoning", out var reasoningEl) && reasoningEl.ValueKind == JsonValueKind.String)
        {
            var r = reasoningEl.GetString();
            if (!string.IsNullOrEmpty(r)) return r;
        }

        if (message.TryGetProperty("reasoning_content", out var rcEl) && rcEl.ValueKind == JsonValueKind.String)
        {
            var rc = rcEl.GetString();
            if (!string.IsNullOrEmpty(rc)) return rc;
        }

        if (message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object || !IsThoughtBlock(part)) continue;
                if (part.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
                    sb.Append(textProp.GetString());
                else if (part.TryGetProperty("thinking", out var thinkProp) && thinkProp.ValueKind == JsonValueKind.String)
                    sb.Append(thinkProp.GetString());
            }
            if (sb.Length > 0) return sb.ToString();
        }

        return null;
    }

    private static bool IsThoughtBlock(JsonElement part)
    {
        if (part.TryGetProperty("thought", out var thoughtFlag) && thoughtFlag.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        if (part.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String)
        {
            var partType = typeProp.GetString();
            return string.Equals(partType, "thought", StringComparison.OrdinalIgnoreCase)
                || string.Equals(partType, "thinking", StringComparison.OrdinalIgnoreCase)
                || string.Equals(partType, "reasoning", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }
}
