using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BotAgent.Domain.Agent;

namespace BotAgent.Adapters.Persistence;

internal sealed class AgentChatSessions
{
    public Dictionary<string, string> Current { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<AgentSession> Sessions { get; set; } = new();
}

/// <summary>纯 JSON 编解码与文本投影：读写 agent-sessions.json 快照并保留历史 host 只读记录。</summary>
internal static class AgentSessionSnapshotCodec
{
    public static string NewId() => Guid.NewGuid().ToString("N")[..8];

    public static string Shorten(string text, int max)
    {
        var one = (text ?? string.Empty).Replace('\n', ' ').Trim();
        return one.Length <= max ? one : one[..max] + "…";
    }

    public static string AutoTitle(string prompt)
    {
        var text = (prompt ?? string.Empty).Replace('\n', ' ').Replace('\r', ' ').Trim();
        if (text.Length == 0) return "新会话";

        var prefixes = new[] { "帮我看看", "帮我看下", "帮我看一下", "看一下", "看看", "看下", "查一下", "查下", "帮我", "帮忙", "麻烦", "给我", "请", "去", "来" };
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var prefix in prefixes)
            {
                if (text.StartsWith(prefix, StringComparison.Ordinal) && text.Length > prefix.Length + 1)
                {
                    text = text[prefix.Length..].TrimStart();
                    changed = true;
                }
            }
        }

        text = Regex.Replace(text, @"\s+", " ").Trim();
        return text.Length <= 16 ? text : text[..16] + "…";
    }

    public static string FormatDigest(AgentSession session, int maxRuns)
    {
        var runs = session.Runs.Where(r => !string.IsNullOrWhiteSpace(r.Prompt)).ToList();
        var picked = runs.Count > maxRuns ? runs.Skip(runs.Count - maxRuns).ToList() : runs;
        var sb = new StringBuilder();
        for (var i = 0; i < picked.Count; i++)
        {
            var r = picked[i];
            sb.Append("第 ").Append(i + 1).Append(" 轮·用户：").Append(Shorten(r.Prompt, 200)).Append('\n');
            var answer = r.Ok == null ? "（还在跑）" : Shorten(r.Result ?? string.Empty, 200);
            sb.Append("第 ").Append(i + 1).Append(" 轮·结果：").Append(answer).Append('\n');
        }

        return sb.ToString().Trim();
    }

    public static void ReadStore(string snapshot, DateTimeOffset now, IDictionary<string, AgentChatSessions> chats)
    {
        using var doc = JsonDocument.Parse(snapshot);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("chats", out var chatsEl) ||
            chatsEl.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var entry in chatsEl.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Object) continue;

            var chat = new AgentChatSessions();
            if (entry.Value.TryGetProperty("current", out var current) && current.ValueKind == JsonValueKind.Object)
            {
                foreach (var cur in current.EnumerateObject())
                {
                    if (cur.Value.ValueKind == JsonValueKind.String && cur.Value.GetString() is { Length: > 0 } id)
                    {
                        chat.Current[cur.Name] = id;
                    }
                }
            }

            if (entry.Value.TryGetProperty("sessions", out var sessions) && sessions.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in sessions.EnumerateArray())
                {
                    if (ReadSession(item, now) is { } session)
                    {
                        chat.Sessions.Add(session);
                    }
                }
            }

            chats[entry.Name] = chat;
        }
    }

    public static string BuildStorePayload(IReadOnlyDictionary<string, AgentChatSessions> chats)
    {
        var rootChats = new JsonObject();
        foreach (var (key, chat) in chats)
        {
            var current = new JsonObject();
            foreach (var (backend, id) in chat.Current)
            {
                current[backend] = id;
            }

            var sessions = new JsonArray();
            foreach (var s in chat.Sessions)
            {
                sessions.Add(BuildSessionNode(s));
            }

            rootChats[key] = new JsonObject { ["current"] = current, ["sessions"] = sessions };
        }

        return new JsonObject { ["chats"] = rootChats }.ToJsonString();
    }

    private static JsonObject BuildSessionNode(AgentSession s)
    {
        var history = new JsonArray();
        foreach (var h in s.History)
        {
            history.Add(new JsonObject { ["role"] = h.Role, ["text"] = h.Text });
        }

        var runs = new JsonArray();
        foreach (var r in s.Runs)
        {
            runs.Add(new JsonObject
            {
                ["id"] = r.Id,
                ["at"] = r.At.ToString("O"),
                ["prompt"] = r.Prompt,
                ["ok"] = r.Ok,
                ["durationMs"] = r.DurationMs,
                ["toolCalls"] = r.ToolCalls,
                ["result"] = r.Result,
            });
        }

        return new JsonObject
        {
            ["id"] = s.Id,
            ["name"] = s.Name,
            ["autoNamed"] = s.AutoNamed,
            ["backend"] = s.Backend,
            ["turns"] = s.Turns,
            ["createdAt"] = s.CreatedAt.ToString("O"),
            ["updatedAt"] = s.UpdatedAt.ToString("O"),
            ["history"] = history,
            ["runs"] = runs
        };
    }

    private static AgentSession? ReadSession(JsonElement item, DateTimeOffset now)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;

        var id = Str(item, "id");
        if (string.IsNullOrWhiteSpace(id)) return null;

        // 老格式：数据在 execs[] 里（一个话题下的小会话）→ 摊平成多个会话
        if (item.TryGetProperty("execs", out var execs) && execs.ValueKind == JsonValueKind.Array)
        {
            var parentName = Str(item, "name") ?? "会话";
            var backend = Str(item, "backend") ?? "host";
            var currentExec = Str(item, "currentExecId");
            var flat = new List<AgentSession>();
            foreach (var exec in execs.EnumerateArray())
            {
                if (exec.ValueKind != JsonValueKind.Object) continue;

                var execId = Str(exec, "id") ?? NewId();
                flat.Add(new AgentSession
                {
                    Id = execId,
                    Name = Str(exec, "name") ?? parentName,
                    AutoNamed = !exec.TryGetProperty("autoNamed", out var an) || an.ValueKind != JsonValueKind.False,
                    Backend = backend == "server" ? "server" : "host",
                    Turns = Int(exec, "turns"),
                    CreatedAt = Time(exec, "createdAt") ?? now,
                    UpdatedAt = Time(exec, "updatedAt") ?? now,
                    History = ReadHistory(exec),
                    Runs = ReadRuns(exec, now)
                });
            }

            if (flat.Count == 0) return null;

            var current = flat.FirstOrDefault(f => f.Id == currentExec) ?? flat[0];
            current.UpdatedAt = now;
            return current;
        }

        return new AgentSession
        {
            Id = id,
            Name = Str(item, "name") ?? "会话",
            AutoNamed = !item.TryGetProperty("autoNamed", out var an2) || an2.ValueKind != JsonValueKind.False,
            Backend = (Str(item, "backend") ?? "host") == "server" ? "server" : "host",
            Turns = Int(item, "turns"),
            CreatedAt = Time(item, "createdAt") ?? now,
            UpdatedAt = Time(item, "updatedAt") ?? now,
            History = ReadHistory(item),
            Runs = ReadRuns(item, now)
        };
    }

    private static List<HistoryEntry> ReadHistory(JsonElement obj)
    {
        var list = new List<HistoryEntry>();
        if (obj.TryGetProperty("history", out var history) && history.ValueKind == JsonValueKind.Array)
        {
            foreach (var h in history.EnumerateArray())
            {
                if (h.ValueKind == JsonValueKind.Object)
                {
                    list.Add(new HistoryEntry { Role = Str(h, "role") ?? "user", Text = Str(h, "text") ?? string.Empty });
                }
            }
        }

        return list;
    }

    private static List<SessionRun> ReadRuns(JsonElement obj, DateTimeOffset now)
    {
        var list = new List<SessionRun>();
        if (obj.TryGetProperty("runs", out var runs) && runs.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in runs.EnumerateArray())
            {
                if (r.ValueKind != JsonValueKind.Object) continue;

                list.Add(new SessionRun
                {
                    Id = Str(r, "id") ?? NewId(),
                    Prompt = Str(r, "prompt") ?? string.Empty,
                    Result = Str(r, "result") ?? string.Empty,
                    Ok = r.TryGetProperty("ok", out var ok) && ok.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? ok.GetBoolean()
                        : null,
                    DurationMs = r.TryGetProperty("durationMs", out var dm) && dm.TryGetInt64(out var dmv) ? dmv : 0,
                    ToolCalls = r.TryGetProperty("toolCalls", out var tc) && tc.TryGetInt32(out var tcv) ? tcv : 0,
                    At = Time(r, "at") ?? now
                });
            }
        }

        return list;
    }

    private static string? Str(JsonElement obj, string key)
        => obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int Int(JsonElement obj, string key)
        => obj.TryGetProperty(key, out var v) && v.TryGetInt32(out var i) ? i : 0;

    private static DateTimeOffset? Time(JsonElement obj, string key)
        => obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String &&
           DateTimeOffset.TryParse(v.GetString(), out var parsed)
            ? parsed
            : null;

    public static List<(string Role, string Text)> ProjectHistoryEntries(IReadOnlyList<AgentRolloutEntry> entries)
    {
        var lastBatchStart = -1;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            if (entries[i].PayloadJson.Contains("legacyTurnBatch", StringComparison.Ordinal))
            {
                lastBatchStart = i;
                break;
            }
        }

        var list = new List<(string Role, string Text)>();
        var startIdx = lastBatchStart >= 0 ? lastBatchStart : 0;
        for (var i = startIdx; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e.Kind is not (AgentRolloutKind.UserInput or AgentRolloutKind.AssistantMessage)) continue;
            if (lastBatchStart >= 0 && i > lastBatchStart && e.PayloadJson.Contains("legacyTurnBatch", StringComparison.Ordinal)) break;
            list.Add((e.Role == AgentRolloutRole.Assistant ? "assistant" : "user", e.ContentText));
        }
        return list;
    }

    public static List<SessionRun> ProjectRunEntries(IReadOnlyList<AgentRolloutEntry> entries, int maxRunsPerSession)
    {
        var byId = new Dictionary<string, SessionRun>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            if (e.Kind != AgentRolloutKind.SystemNotice || !e.PayloadJson.Contains("\"run_record\"", StringComparison.Ordinal))
                continue;
            try
            {
                var node = JsonNode.Parse(e.PayloadJson) as JsonObject;
                var runId = node?["runId"]?.GetValue<string>() ?? e.RunId;
                if (string.IsNullOrWhiteSpace(runId)) continue;
                bool? ok = node?["ok"] is JsonValue okVal && okVal.TryGetValue<bool>(out var b) ? b : null;
                var atUnix = node?["atUnix"] is JsonValue av && av.TryGetValue<long>(out var ts) ? ts : e.CreatedUnix;
                byId[runId] = new SessionRun
                {
                    Id = runId,
                    Prompt = node?["prompt"]?.GetValue<string>() ?? string.Empty,
                    Ok = ok,
                    DurationMs = node?["durationMs"] is JsonValue dv && dv.TryGetValue<long>(out var d) ? d : 0,
                    ToolCalls = node?["toolCalls"] is JsonValue tv && tv.TryGetValue<int>(out var tc) ? tc : 0,
                    Result = node?["result"]?.GetValue<string>() ?? e.ContentText,
                    At = DateTimeOffset.FromUnixTimeSeconds(atUnix),
                };
            }
            catch { /* Ignore malformed legacy metadata entries. */ }
        }
        return byId.Values.OrderByDescending(r => r.At).Take(maxRunsPerSession).ToList();
    }

    public static List<(string Role, string Text)> WindowMessages(IReadOnlyList<(string Role, string Text)> messages, int maxTurns = 40, int maxHistoryChars = 40000)
    {
        var list = new List<(string Role, string Text)>();
        foreach (var (role, text) in messages)
        {
            if (text.Length > 0) list.Add((role, text));
        }

        var total = list.Sum(h => h.Text.Length);
        while (list.Count > 2 && (total > maxHistoryChars || list.Count > maxTurns * 2))
        {
            total -= list[0].Text.Length;
            list.RemoveAt(0);
        }
        return list;
    }
}
