using System.Text.Json;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;

namespace BotAgent.Adapters.Persistence;

/// <summary>
/// 兼容旧 <see cref="IAgentSessionStore" /> 端口与 SQLite v16 会话内核的桥接层：
/// 所有 <c>server</c> 会话持久化至 <c>agent_sessions</c> / <c>agent_rollout_entries</c>；
/// 已退役 <c>host</c> 归档从只读快照加载，仅保留只读识别以拦截非法请求。
/// </summary>
public class AgentSessionStore : IAgentSessionStore
{
    private const int MaxTurns = 40;
    public const int MaxSessionsPerChat = 12;
    private const int MaxHistoryChars = 40000;
    private const int MaxRunsPerSession = 20;

    private readonly string _path;
    private readonly Action<string> _log;
    private readonly IAgentSessionRepository? _repo;
    private readonly object _gate = new();
    private readonly Dictionary<string, AgentChatSessions> _legacyHostChats = new(StringComparer.Ordinal);
    private readonly AgentSessionStoreFallback _fallback = new();

    public AgentSessionStore(string path, Action<string> log)
        : this(path, log, AppDatabase.IsReady ? new AgentSessionRepository() : null)
    {
    }

    internal AgentSessionStore(string path, Action<string> log, IAgentSessionRepository? repository)
    {
        _path = path;
        _log = log;
        _repo = repository;
        LoadLegacySnapshots();
    }

    private IAgentSessionRepository? ActiveRepo => _repo ?? (AppDatabase.IsReady ? new AgentSessionRepository() : null);

    public List<AgentSession> List(string sourceKey)
    {
        if (ActiveRepo is not { } repo) { lock (_gate) return _fallback.List(sourceKey); }

        var access = ChatAccess(sourceKey);
        return repo.ListSessions(access, AgentScopeKind.ChatAgent, sourceKey, includeArchived: false, limit: 50)
            .Select(r => ProjectSession(repo, access, r))
            .OrderByDescending(s => s.UpdatedAt)
            .ToList();
    }

    public AgentSession EnsureCurrent(string sourceKey, string backend)
    {
        if (backend != "server") throw new InvalidOperationException("host_backend_removed");
        if (ActiveRepo is not { } repo) { lock (_gate) return _fallback.EnsureCurrent(sourceKey, Clock.Now); }

        var access = ChatAccess(sourceKey);
        var list = repo.ListSessions(access, AgentScopeKind.ChatAgent, sourceKey, includeArchived: false, limit: 50);
        var current = list.FirstOrDefault(r => r.IsCurrent);
        if (current is not null) return ProjectSession(repo, access, current);

        if (list.Count > 0)
        {
            var latest = list[0];
            repo.SetCurrentChatSession(access, sourceKey, latest.SessionId, Clock.Now);
            return ProjectSession(repo, access, latest with { IsCurrent = true });
        }

        return CreateSql(repo, access, sourceKey, "默认（服务器）", autoNamed: true);
    }

    public AgentSession? FindCurrent(string sourceKey, string preferBackend)
    {
        if (preferBackend != "server") return null;
        if (ActiveRepo is not { } repo) { lock (_gate) return _fallback.FindCurrent(sourceKey); }

        var access = ChatAccess(sourceKey);
        var list = repo.ListSessions(access, AgentScopeKind.ChatAgent, sourceKey, includeArchived: false, limit: 50);
        var record = list.FirstOrDefault(r => r.IsCurrent) ?? list.FirstOrDefault();
        return record is null ? null : ProjectSession(repo, access, record);
    }

    public AgentSession? Find(string sourceKey, string idNameOrIndex)
    {
        var key = (idNameOrIndex ?? string.Empty).Trim();
        if (key.Length == 0) return null;

        if (ActiveRepo is not { } repo) { lock (_gate) return _fallback.Find(sourceKey, key); }

        var access = ChatAccess(sourceKey);
        var active = repo.ListSessions(access, AgentScopeKind.ChatAgent, sourceKey, includeArchived: false, limit: 100)
            .Select(r => ProjectSession(repo, access, r))
            .OrderByDescending(s => s.UpdatedAt)
            .ToList();
        if (AgentSessionStoreFallback.ResolveList(active, key) is { } hit) return hit;

        lock (_gate)
        {
            return _legacyHostChats.TryGetValue(sourceKey, out var legacy)
                ? AgentSessionStoreFallback.ResolveList(legacy.Sessions, key)
                : null;
        }
    }

    public bool IsCurrent(string sourceKey, AgentSession session)
    {
        if (session.Backend != "server") return false;
        if (ActiveRepo is null) { lock (_gate) return _fallback.IsCurrent(sourceKey, session); }

        var current = FindCurrent(sourceKey, "server");
        return current is not null && string.Equals(current.Id, session.Id, StringComparison.OrdinalIgnoreCase);
    }

    public List<SessionRun> Runs(string sourceKey, string sessionId)
    {
        if (ActiveRepo is not { } repo) { lock (_gate) return _fallback.Runs(sourceKey, sessionId); }

        var access = ChatAccess(sourceKey);
        var record = repo.GetSession(access, sessionId);
        return record is null ? new List<SessionRun>() : ProjectRuns(repo, access, record);
    }

    public List<(string Role, string Text)> History(string sourceKey, string sessionId)
    {
        if (ActiveRepo is not { } repo) { lock (_gate) return _fallback.History(sourceKey, sessionId); }

        var access = ChatAccess(sourceKey);
        var record = repo.GetSession(access, sessionId);
        return record is null ? new List<(string Role, string Text)>() : ProjectHistory(repo, access, record);
    }

    public AgentSession Create(string sourceKey, string backend, string? name)
    {
        if (backend != "server") throw new InvalidOperationException("host_backend_removed");
        if (ActiveRepo is not { } repo) { lock (_gate) return _fallback.Create(sourceKey, name, Clock.Now); }

        return CreateSql(repo, ChatAccess(sourceKey), sourceKey, name, autoNamed: name is not { Length: > 0 });
    }

    public bool Use(string sourceKey, string idNameOrIndex, out AgentSession? used)
    {
        used = null;
        if (ActiveRepo is not { } repo) { lock (_gate) return _fallback.Use(sourceKey, idNameOrIndex, Clock.Now, out used); }

        var candidate = Find(sourceKey, idNameOrIndex);
        if (candidate is null || !AgentSessionStoreFallback.IsServer(candidate)) return false;

        if (!repo.SetCurrentChatSession(ChatAccess(sourceKey), sourceKey, candidate.Id, Clock.Now)) return false;
        used = Find(sourceKey, candidate.Id) ?? candidate;
        return true;
    }

    public AgentSession? Delete(string sourceKey, string idNameOrIndex)
    {
        if (ActiveRepo is not { } repo) { lock (_gate) return _fallback.Delete(sourceKey, idNameOrIndex, Clock.Now); }

        var candidate = Find(sourceKey, idNameOrIndex);
        if (candidate is null || !AgentSessionStoreFallback.IsServer(candidate)) return null;

        var access = ChatAccess(sourceKey);
        var record = repo.GetSession(access, candidate.Id);
        if (record is null || record.ScopeKind != AgentScopeKind.ChatAgent) return null;

        var wasCurrent = record.IsCurrent;
        if (!repo.UpdateStatus(access, record.SessionId, AgentSessionStatus.Deleted, Clock.Now)) return null;

        if (wasCurrent)
        {
            var remaining = repo.ListSessions(access, AgentScopeKind.ChatAgent, sourceKey, includeArchived: false, limit: 20);
            if (remaining.Count > 0) repo.SetCurrentChatSession(access, sourceKey, remaining[0].SessionId, Clock.Now);
            else CreateSql(repo, access, sourceKey, "默认（服务器）", autoNamed: true);
        }

        return candidate;
    }

    public AgentSession? Reset(string sourceKey, string idNameOrIndex)
    {
        if (ActiveRepo is not { } repo) { lock (_gate) return _fallback.Reset(sourceKey, idNameOrIndex, Clock.Now); }

        var candidate = Find(sourceKey, idNameOrIndex);
        if (candidate is null || !AgentSessionStoreFallback.IsServer(candidate)) return null;

        var record = repo.GetSession(ChatAccess(sourceKey), candidate.Id);
        if (record is null) return null;

        repo.CommitCompaction(record.SessionId, "reset-" + Guid.NewGuid().ToString("N")[..12],
            "会话历史已清空（//reset）。", record.CurrentHeadSeq, Clock.Now);
        return Find(sourceKey, record.SessionId);
    }

    public bool Rename(string sourceKey, string idNameOrIndex, string newName)
    {
        var name = (newName ?? string.Empty).Trim();
        if (name.Length == 0) return false;
        if (name.Length > 24) name = name[..24];

        if (ActiveRepo is not { } repo) { lock (_gate) return _fallback.Rename(sourceKey, idNameOrIndex, name, Clock.Now); }

        var candidate = Find(sourceKey, idNameOrIndex);
        if (candidate is null || !AgentSessionStoreFallback.IsServer(candidate)) return false;
        return repo.UpdateTitle(ChatAccess(sourceKey), candidate.Id, name, autoNamed: false, Clock.Now);
    }

    public void AppendTurn(string sourceKey, string sessionId, IReadOnlyList<(string Role, string Text)> messages)
    {
        if (ActiveRepo is not { } repo) { lock (_gate) { _fallback.AppendTurn(sourceKey, sessionId, messages, Clock.Now); } return; }

        var record = repo.GetSession(ChatAccess(sourceKey), sessionId);
        if (record is null || record.Status != AgentSessionStatus.Active) return;

        var windowed = AgentSessionSnapshotCodec.WindowMessages(messages, MaxTurns, MaxHistoryChars);
        if (windowed.Count == 0) return;

        var batchId = Guid.NewGuid().ToString("N")[..12];
        var now = Clock.Now;
        for (var i = 0; i < windowed.Count; i++)
        {
            var (roleStr, text) = windowed[i];
            var role = roleStr == "assistant" ? AgentRolloutRole.Assistant
                : roleStr == "system" ? AgentRolloutRole.System
                : AgentRolloutRole.User;
            var kind = role == AgentRolloutRole.Assistant ? AgentRolloutKind.AssistantMessage
                : role == AgentRolloutRole.System ? AgentRolloutKind.SystemNotice
                : AgentRolloutKind.UserInput;
            var payload = i == 0 ? JsonSerializer.Serialize(new { legacyTurnBatch = batchId }) : "{}";
            repo.AppendRollout(sessionId, new AgentRolloutEntry
            {
                SessionId = sessionId,
                EntryId = Guid.NewGuid().ToString("N"),
                Kind = kind,
                Role = role,
                ContentText = text,
                PayloadJson = payload,
                CompactionEpoch = record.CompactionEpoch,
                SourceSessionId = sessionId,
            }, now);
        }
    }

    public string StartRun(string sourceKey, string sessionId, string prompt)
    {
        if (ActiveRepo is not { } repo) { lock (_gate) return _fallback.StartRun(sourceKey, sessionId, prompt, Clock.Now); }

        var record = repo.GetSession(ChatAccess(sourceKey), sessionId);
        if (record is null || record.Status != AgentSessionStatus.Active) return string.Empty;

        var runId = AgentSessionSnapshotCodec.NewId();
        var now = Clock.Now;
        var shortPrompt = AgentSessionSnapshotCodec.Shorten(prompt, 80);
        var payload = JsonSerializer.Serialize(new
        {
            type = "run_record",
            runId,
            prompt = shortPrompt,
            ok = (bool?)null,
            durationMs = 0L,
            toolCalls = 0,
            result = string.Empty,
            atUnix = now.ToUnixTimeSeconds(),
        });
        repo.AppendRollout(sessionId, new AgentRolloutEntry
        {
            SessionId = sessionId,
            EntryId = Guid.NewGuid().ToString("N"),
            Kind = AgentRolloutKind.SystemNotice,
            Role = AgentRolloutRole.System,
            RunId = runId,
            ContentText = shortPrompt,
            PayloadJson = payload,
            CompactionEpoch = record.CompactionEpoch,
            SourceSessionId = sessionId,
        }, now);
        return runId;
    }

    public void FinishRun(string sourceKey, string sessionId, string runId, bool ok, long durationMs, int toolCalls, string result)
    {
        if (ActiveRepo is not { } repo) { lock (_gate) { _fallback.FinishRun(sourceKey, sessionId, runId, ok, durationMs, toolCalls, result, Clock.Now); } return; }

        var access = ChatAccess(sourceKey);
        var record = repo.GetSession(access, sessionId);
        if (record is null) return;

        var existingRun = ProjectRuns(repo, access, record).FirstOrDefault(r => r.Id == runId);
        var now = Clock.Now;
        var shortResult = AgentSessionSnapshotCodec.Shorten(result, 160);
        var payload = JsonSerializer.Serialize(new
        {
            type = "run_record",
            runId,
            prompt = existingRun?.Prompt ?? string.Empty,
            ok = (bool?)ok,
            durationMs,
            toolCalls,
            result = shortResult,
            atUnix = now.ToUnixTimeSeconds(),
        });
        repo.AppendRollout(sessionId, new AgentRolloutEntry
        {
            SessionId = sessionId,
            EntryId = Guid.NewGuid().ToString("N"),
            Kind = AgentRolloutKind.SystemNotice,
            Role = AgentRolloutRole.System,
            RunId = runId,
            ContentText = shortResult,
            PayloadJson = payload,
            CompactionEpoch = record.CompactionEpoch,
            SourceSessionId = sessionId,
        }, now);
    }

    public bool SetAutoTitle(string sourceKey, string sessionId, string title)
    {
        var clean = (title ?? string.Empty).Replace('\n', ' ').Replace('\r', ' ').Trim().Trim('"', '“', '”', '\'');
        if (clean.Length > 24) clean = clean[..24];
        if (clean.Length == 0) return false;

        if (ActiveRepo is not { } repo) { lock (_gate) return _fallback.SetAutoTitle(sourceKey, sessionId, clean, Clock.Now); }

        var access = ChatAccess(sourceKey);
        var record = repo.GetSession(access, sessionId);
        if (record is null || !record.AutoNamed || record.Title == clean) return false;
        return repo.UpdateTitle(access, sessionId, clean, autoNamed: true, Clock.Now);
    }

    public string SessionDigest(string sourceKey, string sessionId, int maxRuns = 3)
    {
        var session = Find(sourceKey, sessionId);
        return session is null ? string.Empty : AgentSessionSnapshotCodec.FormatDigest(session, maxRuns);
    }

    public static string AutoTitle(string prompt) => AgentSessionSnapshotCodec.AutoTitle(prompt);

    public List<(string SourceKey, List<AgentSession> Sessions)> AllChats()
    {
        if (ActiveRepo is null) { lock (_gate) return _fallback.AllChats(); }

        var result = new List<(string SourceKey, List<AgentSession> Sessions)>();
        foreach (var key in AgentSessionRepository.ListActiveChatScopeKeys())
        {
            var sessions = List(key);
            if (sessions.Count > 0) result.Add((key, sessions));
        }
        return result.OrderByDescending(x => x.Sessions[0].UpdatedAt).ToList();
    }

    private AgentSession CreateSql(IAgentSessionRepository repo, AgentAccessContext access, string sourceKey, string? name, bool autoNamed)
    {
        var existing = repo.ListSessions(access, AgentScopeKind.ChatAgent, sourceKey, includeArchived: false, limit: 50);
        if (existing.Count >= MaxSessionsPerChat)
        {
            var victim = existing.Where(s => !s.IsCurrent).OrderBy(s => s.LastActivityUnix).FirstOrDefault()
                ?? existing.OrderBy(s => s.LastActivityUnix).FirstOrDefault();
            if (victim is not null) repo.UpdateStatus(access, victim.SessionId, AgentSessionStatus.Deleted, Clock.Now);
        }

        var title = name is { Length: > 0 } n ? (n.Length > 24 ? n[..24] : n) : $"会话{existing.Count + 1}";
        var now = Clock.Now;
        var created = repo.CreateSession(access, new AgentSessionRecord
        {
            SessionId = AgentSessionSnapshotCodec.NewId(),
            ScopeKind = AgentScopeKind.ChatAgent,
            ScopeKey = sourceKey,
            Title = title,
            AutoNamed = autoNamed,
            Status = AgentSessionStatus.Active,
            IsCurrent = true,
            CreatedUnix = now.ToUnixTimeSeconds(),
            UpdatedUnix = now.ToUnixTimeSeconds(),
            LastActivityUnix = now.ToUnixTimeSeconds(),
        }, now);
        return ProjectSession(repo, access, created);
    }

    private static AgentSession ProjectSession(IAgentSessionRepository repo, AgentAccessContext access, AgentSessionRecord record)
    {
        var entries = repo.ReadRolloutPage(access, record.SessionId, record.CompactionEpoch, null, AgentRetentionPolicy.MaxRolloutPageLimit).Items;
        var history = AgentSessionSnapshotCodec.ProjectHistoryEntries(entries);
        var runs = AgentSessionSnapshotCodec.ProjectRunEntries(entries, MaxRunsPerSession);
        return new AgentSession
        {
            Id = record.SessionId,
            Name = record.Title,
            AutoNamed = record.AutoNamed,
            Backend = "server",
            CreatedAt = DateTimeOffset.FromUnixTimeSeconds(record.CreatedUnix),
            UpdatedAt = DateTimeOffset.FromUnixTimeSeconds(record.UpdatedUnix),
            Turns = history.Count(h => h.Role == "user"),
            History = history.Select(h => new HistoryEntry { Role = h.Role, Text = h.Text }).ToList(),
            Runs = runs,
        };
    }

    private static List<(string Role, string Text)> ProjectHistory(IAgentSessionRepository repo, AgentAccessContext access, AgentSessionRecord record)
        => AgentSessionSnapshotCodec.ProjectHistoryEntries(
            repo.ReadRolloutPage(access, record.SessionId, record.CompactionEpoch, null, AgentRetentionPolicy.MaxRolloutPageLimit).Items);

    private static List<SessionRun> ProjectRuns(IAgentSessionRepository repo, AgentAccessContext access, AgentSessionRecord record)
        => AgentSessionSnapshotCodec.ProjectRunEntries(
            repo.ReadRolloutPage(access, record.SessionId, record.CompactionEpoch, null, AgentRetentionPolicy.MaxRolloutPageLimit).Items,
            MaxRunsPerSession);

    private void LoadLegacySnapshots()
    {
        try
        {
            var migrated = TextSnapshotFile.Read(_path + ".migrated");
            var raw = migrated ?? TextSnapshotFile.Read(_path);
            if (raw is null) return;

            var parsed = new Dictionary<string, AgentChatSessions>(StringComparer.Ordinal);
            AgentSessionSnapshotCodec.ReadStore(raw, Clock.Now, parsed);
            foreach (var (key, chat) in parsed)
            {
                var hostOnly = chat.Sessions.Where(s => !AgentSessionStoreFallback.IsServer(s)).ToList();
                if (hostOnly.Count > 0) _legacyHostChats[key] = new AgentChatSessions { Sessions = hostOnly };
                _fallback.SeedChat(key, chat);
            }
        }
        catch (Exception ex)
        {
            _log($"执行会话文件读不了，按空的继续：{ex.Message}");
        }
    }

    private static AgentAccessContext ChatAccess(string sourceKey)
        => new(AgentScopeKind.ChatAgent, sourceKey, IsOwner: false);
}
