using System.Text.Json;
using System.Text.Json.Nodes;
using BotAgent.Domain.Agent;

namespace BotAgent.Adapters.Persistence;

/// <summary>无数据库时的内存会话台账回退实现（0 SQL / 0 文件 IO）。</summary>
internal sealed class AgentSessionStoreFallback
{
    private const int MaxSessionsPerChat = AgentSessionStore.MaxSessionsPerChat;
    private const int MaxRunsPerSession = 20;

    private readonly Dictionary<string, AgentChatSessions> _chats = new(StringComparer.Ordinal);

    public void SeedChat(string sourceKey, AgentChatSessions chat) => _chats[sourceKey] = chat;

    public List<AgentSession> List(string sourceKey)
        => _chats.TryGetValue(sourceKey, out var chat)
            ? chat.Sessions.Where(IsServer).OrderByDescending(s => s.UpdatedAt).ToList()
            : new List<AgentSession>();

    public AgentSession EnsureCurrent(string sourceKey, DateTimeOffset now)
    {
        var chat = EnsureChat(sourceKey);
        if (chat.Current.TryGetValue("server", out var id) &&
            chat.Sessions.FirstOrDefault(s => s.Id == id && IsServer(s)) is { } found) return found;
        var created = CreateLocked(chat, "默认（服务器）", autoNamed: true, now);
        chat.Current["server"] = created.Id;
        return created;
    }

    public AgentSession? FindCurrent(string sourceKey)
    {
        if (!_chats.TryGetValue(sourceKey, out var chat) || chat.Sessions.Count == 0) return null;
        if (chat.Current.TryGetValue("server", out var id) &&
            chat.Sessions.FirstOrDefault(s => s.Id == id && IsServer(s)) is { } pref) return pref;
        return chat.Sessions.Where(IsServer).OrderByDescending(s => s.UpdatedAt).FirstOrDefault();
    }

    public AgentSession? Find(string sourceKey, string key)
        => _chats.TryGetValue(sourceKey, out var chat) ? ResolveList(chat.Sessions, key) : null;

    public bool IsCurrent(string sourceKey, AgentSession session)
        => _chats.TryGetValue(sourceKey, out var chat)
           && chat.Current.TryGetValue(session.Backend, out var id) && id == session.Id;

    public List<SessionRun> Runs(string sourceKey, string sessionId)
        => FindSession(sourceKey, sessionId)?.Runs.OrderByDescending(r => r.At).ToList() ?? new List<SessionRun>();

    public List<(string Role, string Text)> History(string sourceKey, string sessionId)
        => FindSession(sourceKey, sessionId)?.History.Select(h => (h.Role, h.Text)).ToList()
           ?? new List<(string Role, string Text)>();

    public AgentSession Create(string sourceKey, string? name, DateTimeOffset now)
    {
        var chat = EnsureChat(sourceKey);
        var created = CreateLocked(chat, name, autoNamed: name is not { Length: > 0 }, now);
        chat.Current["server"] = created.Id;
        return created;
    }

    public bool Use(string sourceKey, string key, DateTimeOffset now, out AgentSession? used)
    {
        used = _chats.TryGetValue(sourceKey, out var chat) ? ResolveList(chat.Sessions, key.Trim()) : null;
        if (used is null || chat is null || !IsServer(used)) { used = null; return false; }
        chat.Current[used.Backend] = used.Id;
        used.UpdatedAt = now;
        return true;
    }

    public AgentSession? Delete(string sourceKey, string key, DateTimeOffset now)
    {
        if (!_chats.TryGetValue(sourceKey, out var chat)) return null;
        var found = ResolveList(chat.Sessions, key.Trim());
        if (found is null || !IsServer(found)) return null;
        chat.Sessions.Remove(found);
        if (chat.Current.TryGetValue("server", out var cur) && cur == found.Id)
        {
            var fresh = CreateLocked(chat, "默认（服务器）", autoNamed: true, now);
            chat.Current["server"] = fresh.Id;
        }
        return found;
    }

    public AgentSession? Reset(string sourceKey, string key, DateTimeOffset now)
    {
        var session = _chats.TryGetValue(sourceKey, out var chat) ? ResolveList(chat.Sessions, key.Trim()) : null;
        if (session is null || !IsServer(session)) return null;
        session.History.Clear();
        session.Runs.Clear();
        session.Turns = 0;
        session.UpdatedAt = now;
        return session;
    }

    public bool Rename(string sourceKey, string key, string name, DateTimeOffset now)
    {
        var session = _chats.TryGetValue(sourceKey, out var chat) ? ResolveList(chat.Sessions, key.Trim()) : null;
        if (session is null || !IsServer(session)) return false;
        session.Name = name;
        session.AutoNamed = false;
        session.UpdatedAt = now;
        return true;
    }

    public void AppendTurn(string sourceKey, string sessionId, IReadOnlyList<(string Role, string Text)> messages, DateTimeOffset now)
    {
        var s = FindSession(sourceKey, sessionId);
        if (s is null || !IsServer(s)) return;
        var w = AgentSessionSnapshotCodec.WindowMessages(messages);
        s.History = w.Select(m => new HistoryEntry { Role = m.Role, Text = m.Text }).ToList();
        s.Turns = s.History.Count(h => h.Role == "user");
        s.UpdatedAt = now;
    }

    public string StartRun(string sourceKey, string sessionId, string prompt, DateTimeOffset now)
    {
        var s = FindSession(sourceKey, sessionId);
        if (s is null || !IsServer(s)) return string.Empty;
        var run = new SessionRun { Id = AgentSessionSnapshotCodec.NewId(), Prompt = AgentSessionSnapshotCodec.Shorten(prompt, 80) };
        s.Runs.Insert(0, run);
        while (s.Runs.Count > MaxRunsPerSession) s.Runs.RemoveAt(s.Runs.Count - 1);
        s.UpdatedAt = now;
        return run.Id;
    }

    public void FinishRun(string sourceKey, string sessionId, string runId, bool ok, long durationMs, int toolCalls, string result, DateTimeOffset now)
    {
        var run = FindSession(sourceKey, sessionId)?.Runs.FirstOrDefault(r => r.Id == runId);
        if (run is null) return;
        run.Ok = ok; run.DurationMs = durationMs; run.ToolCalls = toolCalls;
        run.Result = AgentSessionSnapshotCodec.Shorten(result, 160); run.At = now;
    }

    public bool SetAutoTitle(string sourceKey, string sessionId, string clean, DateTimeOffset now)
    {
        var s = FindSession(sourceKey, sessionId);
        if (s is null || !s.AutoNamed || s.Name == clean) return false;
        s.Name = clean; s.UpdatedAt = now;
        return true;
    }

    public List<(string SourceKey, List<AgentSession> Sessions)> AllChats()
        => _chats
            .Select(kv => (kv.Key, Sessions: kv.Value.Sessions.Where(IsServer).OrderByDescending(s => s.UpdatedAt).ToList()))
            .Where(kv => kv.Sessions.Count > 0)
            .OrderByDescending(x => x.Sessions[0].UpdatedAt)
            .ToList();

    internal static bool IsServer(AgentSession session) => session.Backend == "server";

    internal static AgentSession? ResolveList(IReadOnlyList<AgentSession> sessions, string key)
    {
        var ordered = sessions.OrderByDescending(s => s.UpdatedAt).ToList();
        if (int.TryParse(key, out var index) && index >= 1 && index <= ordered.Count) return ordered[index - 1];
        return ordered.FirstOrDefault(s => string.Equals(s.Id, key, StringComparison.OrdinalIgnoreCase))
               ?? ordered.FirstOrDefault(s => string.Equals(s.Name, key, StringComparison.OrdinalIgnoreCase));
    }

    private AgentChatSessions EnsureChat(string sourceKey)
        => _chats.TryGetValue(sourceKey, out var chat) ? chat : _chats[sourceKey] = new();

    private AgentSession? FindSession(string sourceKey, string sessionId)
        => _chats.TryGetValue(sourceKey, out var chat) ? chat.Sessions.FirstOrDefault(s => s.Id == sessionId) : null;

    private static AgentSession CreateLocked(AgentChatSessions chat, string? name, bool autoNamed, DateTimeOffset now)
    {
        var server = chat.Sessions.Where(IsServer).ToList();
        if (server.Count >= MaxSessionsPerChat)
        {
            var keep = chat.Current.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var victim = server.Where(s => !keep.Contains(s.Id)).OrderBy(s => s.UpdatedAt).FirstOrDefault();
            if (victim is not null) chat.Sessions.Remove(victim);
        }
        var session = new AgentSession
        {
            Id = AgentSessionSnapshotCodec.NewId(),
            Name = name is { Length: > 0 } n ? (n.Length > 24 ? n[..24] : n) : $"会话{server.Count + 1}",
            AutoNamed = autoNamed,
            Backend = "server",
            CreatedAt = now,
            UpdatedAt = now,
        };
        chat.Sessions.Add(session);
        return session;
    }
}
