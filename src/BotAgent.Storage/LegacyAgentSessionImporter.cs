using System.Text.Json;
using BotAgent.Domain.Agent;

namespace BotAgent.Adapters.Persistence;

/// <summary>
/// v16 一次性只读兼容导入：将 legacy agent-sessions.json 中的 server 会话导入 SQLite，
/// 跳过已退役 host 记录，并将原文件重命名为 agent-sessions.json.migrated 留档。
/// </summary>
public static class LegacyAgentSessionImporter
{
    public const string DoneKey = "agent_sessions_json_imported_v16";

    public static void ImportIfNeeded(string jsonPath, Action<string>? log = null)
        => ImportIfNeeded(jsonPath, Clock.Now, log);

    internal static void ImportIfNeeded(string jsonPath, DateTimeOffset now, Action<string>? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jsonPath);
        if (!AppDatabase.IsReady || AppDatabase.HasMeta(DoneKey)) return;

        var snapshot = TextSnapshotFile.Read(jsonPath);
        if (snapshot is null) return;

        var chats = new Dictionary<string, AgentChatSessions>(StringComparer.Ordinal);
        AgentSessionSnapshotCodec.ReadStore(snapshot, now, chats);

        var importedSessions = 0;
        var importedEntries = 0;
        var skippedHost = 0;
        var nowUnix = now.ToUnixTimeSeconds();
        var usedSessionIds = new HashSet<string>(StringComparer.Ordinal);

        AppDatabase.Write(conn =>
        {
            if (AppDatabase.GetMetaInTransaction(conn, DoneKey) is not null) return;

            foreach (var (scopeKey, chat) in chats)
            {
                chat.Current.TryGetValue("server", out var currentServerId);
                foreach (var legacy in chat.Sessions)
                {
                    if (!string.Equals(legacy.Backend, "server", StringComparison.Ordinal))
                    {
                        skippedHost++;
                        continue;
                    }

                    var rawId = legacy.Id;
                    var isCurrent = !string.IsNullOrWhiteSpace(rawId)
                        && string.Equals(rawId, currentServerId, StringComparison.Ordinal);
                    var sid = string.IsNullOrWhiteSpace(rawId) || !usedSessionIds.Add(rawId)
                        ? NextUniqueSessionId(usedSessionIds)
                        : rawId;
                    var createdAt = legacy.CreatedAt == default ? now : legacy.CreatedAt;
                    var updatedAt = legacy.UpdatedAt == default ? createdAt : legacy.UpdatedAt;

                    AgentSessionRepository.CreateSessionInTx(conn, new AgentSessionRecord
                    {
                        SessionId = sid,
                        ScopeKind = AgentScopeKind.ChatAgent,
                        ScopeKey = scopeKey,
                        Title = string.IsNullOrWhiteSpace(legacy.Name) ? "默认（服务器）" : legacy.Name,
                        AutoNamed = legacy.AutoNamed,
                        Status = AgentSessionStatus.Active,
                        IsCurrent = isCurrent,
                        CreatedUnix = createdAt.ToUnixTimeSeconds(),
                        UpdatedUnix = updatedAt.ToUnixTimeSeconds(),
                        LastActivityUnix = updatedAt.ToUnixTimeSeconds(),
                    });
                    importedSessions++;

                    foreach (var h in legacy.History)
                    {
                        var role = h.Role == "assistant" ? AgentRolloutRole.Assistant
                            : h.Role == "system" ? AgentRolloutRole.System
                            : AgentRolloutRole.User;
                        var kind = role == AgentRolloutRole.Assistant ? AgentRolloutKind.AssistantMessage
                            : role == AgentRolloutRole.System ? AgentRolloutKind.SystemNotice
                            : AgentRolloutKind.UserInput;
                        var (text, totalBytes, truncated) = RolloutTruncationPolicy.TruncateForPersistence(h.Text);
                        AgentRolloutRepository.AppendRolloutInTx(conn, sid, new AgentRolloutEntry
                        {
                            SessionId = sid,
                            EntryId = Guid.NewGuid().ToString("N"),
                            Kind = kind,
                            Role = role,
                            ContentText = text,
                            ContentBytes = totalBytes,
                            Truncated = truncated,
                            SourceSessionId = sid,
                            CreatedUnix = updatedAt.ToUnixTimeSeconds(),
                        }, updatedAt);
                        importedEntries++;
                    }

                    foreach (var run in legacy.Runs.AsEnumerable().Reverse())
                    {
                        var (prompt, _, _) = RolloutTruncationPolicy.TruncateForPersistence(run.Prompt);
                        var (result, totalBytes, truncated) = RolloutTruncationPolicy.TruncateForPersistence(run.Result);
                        var payload = JsonSerializer.Serialize(new
                        {
                            type = "run_record",
                            runId = run.Id,
                            prompt,
                            ok = run.Ok,
                            durationMs = run.DurationMs,
                            toolCalls = run.ToolCalls,
                            result,
                            atUnix = (run.At == default ? updatedAt : run.At).ToUnixTimeSeconds(),
                        });
                        AgentRolloutRepository.AppendRolloutInTx(conn, sid, new AgentRolloutEntry
                        {
                            SessionId = sid,
                            EntryId = $"imp-{sid}-{run.Id}-{Guid.NewGuid().ToString("N")[..6]}",
                            Kind = AgentRolloutKind.SystemNotice,
                            Role = AgentRolloutRole.System,
                            RunId = run.Id,
                            ContentText = result,
                            PayloadJson = payload,
                            ContentBytes = totalBytes,
                            Truncated = truncated,
                            SourceSessionId = sid,
                            CreatedUnix = (run.At == default ? updatedAt : run.At).ToUnixTimeSeconds(),
                        }, run.At == default ? updatedAt : run.At);
                        importedEntries++;
                    }
                }
            }

            AppDatabase.SetMetaInTransaction(conn, DoneKey, nowUnix.ToString(System.Globalization.CultureInfo.InvariantCulture));
        });

        TextSnapshotFile.Rename(jsonPath, jsonPath + ".migrated");
        log?.Invoke($"已迁移 legacy agent-sessions.json 到 SQLite v16（server 会话 {importedSessions} 个、历史/流水 {importedEntries} 条，跳过只读 host {skippedHost} 个）并归档原文件");
    }

    private static string NextUniqueSessionId(HashSet<string> usedSessionIds)
    {
        while (true)
        {
            var candidate = AgentSessionSnapshotCodec.NewId();
            if (usedSessionIds.Add(candidate)) return candidate;
        }
    }
}
