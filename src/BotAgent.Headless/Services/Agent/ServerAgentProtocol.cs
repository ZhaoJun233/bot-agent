using System.Text.Json;
using System.Text.Json.Nodes;
using BotAgent.Domain.Reply;

namespace BotAgent.Services.Agent;

/// <summary>模型单轮输出解析结果（保留完整原始 JSON 供结构化动作/MCP 解包）。</summary>
internal readonly record struct ServerAgentStepCall(
    string? Tool,
    string? Arg,
    string? Command,
    string? Final,
    JsonObject Raw);

/// <summary>
/// 服务器内置 agent 的单行 JSON 协议解析、历史过滤与插件/MCP 参数解包。
/// </summary>
internal static class ServerAgentProtocol
{
    public static List<(string Role, string Text)> BuildTurnMessages(AgentTask task)
    {
        var messages = new List<(string Role, string Text)>();
        if (task.UseHistory && task.History is { Count: > 0 }) messages.AddRange(SeedHistory(task.History));
        messages.Add(("user", task.Prompt));
        return messages;
    }

    public static ServerAgentStepCall? ParseStep(string raw)
    {
        var clean = ModelOutputText.StripReasoningTags(raw.Trim(), out var hasUnclosedThink);
        if (hasUnclosedThink || string.IsNullOrEmpty(clean))
        {
            return null;
        }

        JsonObject? obj = null;
        var attempts = 0;
        for (var i = 0; i < clean.Length && attempts < 16; i++)
        {
            if (clean[i] != '{') continue;
            attempts++;
            if (!ModelOutputText.TryExtractFirstBalancedObject(clean[i..], out var block))
            {
                continue;
            }

            try
            {
                if (JsonNode.Parse(block) is JsonObject parsed)
                {
                    obj = parsed;
                    break;
                }
            }
            catch
            {
                // Ignore non-JSON brace fragments in surrounding prose and keep scanning.
            }
        }

        if (obj is null)
        {
            return null;
        }

        var tool = ReadStringField(obj, "tool")?.Trim();
        if (string.IsNullOrWhiteSpace(tool))
        {
            tool = ReadStringField(obj, "name")?.Trim();
        }
        // Dynamic names are case-sensitive identifiers; only legacy builtin commands normalize case.
        if (tool is not null && !tool.StartsWith("mcp.", StringComparison.OrdinalIgnoreCase))
            tool = tool.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(tool))
        {
            var final = ReadStringField(obj, "final", "answer", "reply");
            return new ServerAgentStepCall(null, null, null, final, obj);
        }

        var arg = ReadStringField(obj, "path", "url", "file");
        var command = ReadStringField(obj, "command", "cmd", "content");
        var finalText = ReadStringField(obj, "final");
        return new ServerAgentStepCall(tool, arg, command, finalText, obj);
    }

    public static JsonObject McpArguments(JsonObject raw)
        => BuildMcpArguments(raw, declaredProperties: null);

    public static JsonObject BuildMcpArguments(JsonObject raw, IReadOnlySet<string>? declaredProperties)
    {
        var args = (JsonObject)raw.DeepClone();
        var unwrapArgs = declaredProperties?.Contains("args") != true ? args["args"] as JsonObject : null;
        var unwrapArguments = declaredProperties?.Contains("arguments") != true ? args["arguments"] as JsonObject : null;
        foreach (var key in new[] { "tool", "name", "thought", "final", "answer", "reply", "args", "arguments" })
        {
            if (declaredProperties?.Contains(key) != true)
            {
                args.Remove(key);
            }
        }

        CopyNestedArguments(unwrapArgs, args);
        CopyNestedArguments(unwrapArguments, args);
        return args;
    }

    public static JsonObject BuildPluginArguments(JsonObject raw)
    {
        var pluginArgs = new JsonObject();
        foreach (var kv in raw)
        {
            if (kv.Key is "thought" or "tool" or "name" or "args" or "arguments") continue;
            if (kv.Value is JsonValue jv) pluginArgs[kv.Key] = jv.ToString();
        }
        UnpackNestedPluginArgs(raw["args"] as JsonObject, pluginArgs);
        UnpackNestedPluginArgs(raw["arguments"] as JsonObject, pluginArgs);
        return pluginArgs;
    }

    public static string ExtractPluginToolId(string descriptor)
    {
        if (string.IsNullOrWhiteSpace(descriptor)) return string.Empty;
        var paren = descriptor.IndexOf('(');
        return (paren > 0 ? descriptor[..paren] : descriptor).Trim();
    }

    private static List<(string Role, string Text)> SeedHistory(List<(string Role, string Text)> history)
    {
        var kept = new List<(string Role, string Text)>();
        foreach (var (role, text) in history)
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            if (role == "user" && text.StartsWith("工具输出（", StringComparison.Ordinal)) continue;
            if (role == "assistant" && LooksLikeToolStep(text)) continue;
            kept.Add((role, text));
        }

        const int maxEntries = 12;
        return kept.Count <= maxEntries ? kept : kept[^maxEntries..];
    }

    private static bool LooksLikeToolStep(string text)
    {
        var trimmed = text.TrimStart();
        if (!trimmed.StartsWith('{'))
        {
            return false;
        }

        try
        {
            var start = trimmed.IndexOf('{');
            var end = trimmed.LastIndexOf('}');
            if (start < 0 || end <= start)
            {
                return false;
            }

            return JsonNode.Parse(trimmed[start..(end + 1)]) is JsonObject obj && obj["tool"] is not null;
        }
        catch
        {
            return false;
        }
    }

    private static string? ReadStringField(JsonObject obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (obj[key] is JsonValue jv
                && jv.GetValueKind() == JsonValueKind.String
                && jv.TryGetValue<string>(out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static void CopyNestedArguments(JsonObject? nested, JsonObject target)
    {
        if (nested is null) return;
        foreach (var kv in nested)
        {
            if (!target.ContainsKey(kv.Key) || kv.Key is "tool" or "name" or "thought" or "final" or "answer" or "reply")
            {
                target[kv.Key] = kv.Value?.DeepClone();
            }
        }
    }

    private static void UnpackNestedPluginArgs(JsonObject? nested, JsonObject target)
    {
        if (nested is null) return;
        foreach (var kv in nested)
        {
            if (kv.Value is JsonValue jv && !target.ContainsKey(kv.Key))
                target[kv.Key] = jv.ToString();
        }
    }
}
