using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;
using Microsoft.Data.Sqlite;

namespace BotAgent.Adapters.Persistence;

/// <summary>SQLite v16 repository for append-only agent_rollout_entries, compaction, fork, search, and Q8 retention.</summary>
internal sealed class AgentRolloutRepository
{
    internal static AgentRolloutEntry AppendRolloutInTx(SqliteConnection conn, string sessionId, AgentRolloutEntry entry, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(entry);

        (long headSeq, int epoch) = ReadHeadAndEpoch(conn, sessionId);
        var nextSeq = headSeq + 1;
        var effectiveEpoch = entry.CompactionEpoch > 0 ? entry.CompactionEpoch : epoch;
        var shouldCap = entry.Kind is AgentRolloutKind.ToolResult or AgentRolloutKind.Reasoning || entry.Truncated;
        (string storedText, long originalBytes, bool truncated) = shouldCap
            ? ResolveTruncatedPayload(entry)
            : (entry.ContentText ?? string.Empty, Encoding.UTF8.GetByteCount(entry.ContentText ?? string.Empty), false);
        var storedBytes = Encoding.UTF8.GetByteCount(storedText);
        var createdUnix = entry.CreatedUnix > 0 ? entry.CreatedUnix : now.ToUnixTimeSeconds();
        var sourceSessionId = string.IsNullOrWhiteSpace(entry.SourceSessionId) ? sessionId : entry.SourceSessionId;
        var entryId = string.IsNullOrWhiteSpace(entry.EntryId) ? Guid.NewGuid().ToString("N") : entry.EntryId;
        var persistedKind = ToPersistedKind(entry.Kind);
        var persistedPayload = ToPersistedPayload(entry.Kind, entry.PayloadJson);

        AppDatabase.Exec(conn, """
            INSERT INTO agent_rollout_entries(
              session_id, seq, entry_id, kind, role, run_id, tool_call_id, tool_name,
              content_text, payload_json, content_bytes, truncated, compaction_epoch, source_session_id, created_unix)
            VALUES($sid, $seq, $eid, $kind, $role, $run, $tcid, $tname, $text, $payload, $bytes, $trunc, $epoch, $src, $created);
            """,
            ("$sid", sessionId), ("$seq", nextSeq), ("$eid", entryId),
            ("$kind", persistedKind), ("$role", AgentRolloutCodecs.ToDbValue(entry.Role)),
            ("$run", entry.RunId ?? string.Empty), ("$tcid", entry.ToolCallId), ("$tname", entry.ToolName),
            ("$text", storedText), ("$payload", persistedPayload),
            ("$bytes", originalBytes), ("$trunc", truncated ? 1 : 0),
            ("$epoch", effectiveEpoch), ("$src", sourceSessionId), ("$created", createdUnix));

        var turnDelta = entry.Kind == AgentRolloutKind.UserInput ? 1 : 0;
        var nowUnix = now.ToUnixTimeSeconds();
        AppDatabase.Exec(conn, """
            UPDATE agent_sessions
               SET current_head_seq = $seq,
                   rollout_bytes = rollout_bytes + $deltaBytes,
                   turn_count = turn_count + $turnDelta,
                   updated_unix = $now,
                   last_activity_unix = $now
             WHERE session_id = $sid;
            """,
            ("$seq", nextSeq), ("$deltaBytes", storedBytes), ("$turnDelta", turnDelta), ("$now", nowUnix), ("$sid", sessionId));

        return entry with
        {
            SessionId = sessionId,
            Seq = nextSeq,
            EntryId = entryId,
            ContentText = storedText,
            ContentBytes = originalBytes,
            Truncated = truncated,
            CompactionEpoch = effectiveEpoch,
            SourceSessionId = sourceSessionId,
            CreatedUnix = createdUnix,
        };
    }

    public AgentRolloutPage ReadRolloutPage(AgentAccessContext access, AgentSessionRecord session, int compactionEpoch, long? beforeSeq, int limit)
    {
        AgentScopeGuard.EnsureCanAccessSession(access, session);
        var clamped = Math.Clamp(limit <= 0 ? 50 : limit, 1, AgentRetentionPolicy.MaxRolloutPageLimit);
        var take = clamped + 1;
        var rows = new List<AgentRolloutEntry>(take);

        using var conn = AppDatabase.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT session_id, seq, entry_id, kind, role, run_id, tool_call_id, tool_name,
                   content_text, payload_json, content_bytes, truncated, compaction_epoch, source_session_id, created_unix
              FROM agent_rollout_entries
             WHERE session_id = $sid
               AND ($epoch < 0 OR compaction_epoch = $epoch)
               AND ($before IS NULL OR seq < $before)
             ORDER BY seq DESC
             LIMIT $take;
            """;
        cmd.Parameters.AddWithValue("$sid", session.SessionId);
        cmd.Parameters.AddWithValue("$epoch", compactionEpoch);
        cmd.Parameters.AddWithValue("$before", beforeSeq is null ? DBNull.Value : beforeSeq.Value);
        cmd.Parameters.AddWithValue("$take", take);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(ReadEntry(reader));
        }

        var hasMore = rows.Count > clamped;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        rows.Reverse();
        long? nextBefore = hasMore && rows.Count > 0 ? rows[0].Seq : null;
        return new AgentRolloutPage(rows, nextBefore, session.CurrentHeadSeq);
    }

    public IReadOnlyList<AgentSearchHit> SearchRollout(AgentAccessContext access, string query, IReadOnlyList<string>? sessionIds, int limit)
    {
        AgentScopeGuard.EnsureCanSearchRollout(access, AgentScopeKind.WorkspaceOwner);
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<AgentSearchHit>();

        var clamped = Math.Clamp(limit <= 0 ? 50 : limit, 1, AgentRetentionPolicy.MaxRolloutPageLimit);
        var idsFilter = sessionIds is { Count: > 0 }
            ? "|" + string.Join("|", sessionIds.Where(s => !string.IsNullOrWhiteSpace(s))) + "|"
            : string.Empty;

        var hits = new List<AgentSearchHit>();
        using var conn = AppDatabase.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT e.session_id, e.source_session_id, e.entry_id, e.seq, e.kind, e.content_text, e.created_unix
              FROM agent_rollout_entries e
              JOIN agent_sessions s ON s.session_id = e.session_id
             WHERE s.scope_kind = 'workspace_owner'
               AND s.status <> 'deleted'
               AND e.kind IN ('user_input', 'assistant_message', 'compaction_summary')
               AND ($ids = '' OR instr($ids, '|' || e.session_id || '|') > 0)
               AND instr(lower(e.content_text), lower($q)) > 0
             ORDER BY e.created_unix DESC, e.seq DESC
             LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$ids", idsFilter);
        cmd.Parameters.AddWithValue("$q", query);
        cmd.Parameters.AddWithValue("$limit", clamped);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var content = reader.GetString(5);
            var start = content.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            if (start < 0) start = 0;
            var snippetStart = Math.Max(0, start - 32);
            var snippetLen = Math.Min(content.Length - snippetStart, Math.Max(120, query.Length + 64));
            var snippet = content.Substring(snippetStart, snippetLen);
            hits.Add(new AgentSearchHit(
                SessionId: reader.GetString(0),
                SourceSessionId: reader.GetString(1),
                EntryId: reader.GetString(2),
                Seq: reader.GetInt64(3),
                Kind: AgentRolloutCodecs.ParseKind(reader.GetString(4)),
                Snippet: snippet,
                StartOffset: start,
                TotalChars: content.Length,
                CreatedUnix: reader.GetInt64(6)));
        }

        return hits;
    }

    public AgentRolloutEntry CommitCompaction(string sessionId, string compactionId, string summaryText, long throughSeq, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(compactionId);
        AgentRolloutEntry? committed = null;
        AppDatabase.Write(conn =>
        {
            var (headSeq, currentEpoch) = ReadHeadAndEpoch(conn, sessionId);
            var clampedThrough = Math.Clamp(throughSeq, 0, headSeq);
            var nextEpoch = currentEpoch + 1;
            var payload = JsonSerializer.Serialize(new { compactionId, throughSeq = clampedThrough });

            AppDatabase.Exec(conn, """
                UPDATE agent_sessions
                   SET active_compaction_id = $cid,
                       compaction_epoch = $epoch,
                       updated_unix = $now
                 WHERE session_id = $sid;
                """,
                ("$cid", compactionId), ("$epoch", nextEpoch), ("$now", now.ToUnixTimeSeconds()), ("$sid", sessionId));

            committed = AppendRolloutInTx(conn, sessionId, new AgentRolloutEntry
            {
                SessionId = sessionId,
                EntryId = compactionId,
                Kind = AgentRolloutKind.CompactionSummary,
                Role = AgentRolloutRole.System,
                ContentText = summaryText ?? string.Empty,
                PayloadJson = payload,
                CompactionEpoch = nextEpoch,
                SourceSessionId = sessionId,
                CreatedUnix = now.ToUnixTimeSeconds(),
            }, now);
        });
        return committed!;
    }

    public AgentSessionRecord ForkDetached(
        AgentAccessContext access, AgentSessionRecord source, string newSessionId, string newTitle, long throughSeq, DateTimeOffset now)
    {
        AgentScopeGuard.EnsureCanAccessSession(access, source);
        if (source.ScopeKind == AgentScopeKind.Subagent)
            throw new InvalidOperationException("subagent_fork_forbidden");
        ArgumentException.ThrowIfNullOrWhiteSpace(newSessionId);
        var nowUnix = now.ToUnixTimeSeconds();
        var clampedThrough = Math.Clamp(throughSeq, 0, source.CurrentHeadSeq);
        var effectiveTitle = string.IsNullOrWhiteSpace(newTitle) ? $"{source.Title} (分支)" : newTitle.Trim();
        if (effectiveTitle.Length > 48) effectiveTitle = effectiveTitle[..48];

        AppDatabase.Write(conn =>
        {
            AppDatabase.Exec(conn, """
                INSERT INTO agent_sessions(
                  session_id, scope_kind, scope_key, title, auto_named, status, is_current, active_run_id,
                  current_head_seq, active_compaction_id, compaction_epoch, parent_session_id,
                  forked_from_session_id, forked_at_seq, target_id, cwd, model_profile_id,
                  approval_granularity, rollout_bytes, turn_count, created_unix, updated_unix, last_activity_unix)
                VALUES($id, $skind, $skey, $title, $auto, 'active', 0, NULL,
                       0, NULL, $epoch, NULL, $fromSid, $fromSeq, $target, $cwd, $model,
                       $gran, 0, 0, $now, $now, $now);
                """,
                ("$id", newSessionId),
                ("$skind", AgentScopeCodec.ToDbValue(source.ScopeKind)),
                ("$skey", source.ScopeKey),
                ("$title", effectiveTitle),
                ("$auto", string.IsNullOrWhiteSpace(newTitle) ? 1 : 0),
                ("$epoch", source.CompactionEpoch),
                ("$fromSid", source.SessionId),
                ("$fromSeq", clampedThrough),
                ("$target", source.TargetId),
                ("$cwd", source.Cwd),
                ("$model", source.ModelProfileId),
                ("$gran", AgentSessionApprovalModeBridge.ToPersistedColumnValue(source.ApprovalGranularity)),
                ("$now", nowUnix));

            if (source.ApprovalGranularity == ApprovalGranularity.FullAccess
                && source.ScopeKind == AgentScopeKind.WorkspaceOwner)
            {
                AgentSessionApprovalModeBridge.SyncFullAccessFlagInTx(
                    conn, newSessionId, source.ScopeKind, ApprovalGranularity.FullAccess);
            }

            if (clampedThrough > 0)
            {
                using var readCmd = conn.CreateCommand();
                readCmd.CommandText = """
                    SELECT seq, entry_id, kind, role, run_id, tool_call_id, tool_name,
                           content_text, payload_json, content_bytes, truncated, compaction_epoch, source_session_id, created_unix
                      FROM agent_rollout_entries
                     WHERE session_id = $src AND seq <= $through
                     ORDER BY seq ASC;
                    """;
                readCmd.Parameters.AddWithValue("$src", source.SessionId);
                readCmd.Parameters.AddWithValue("$through", clampedThrough);
                var copied = new List<(long Seq, string Kind, string Role, string RunId, string? Tcid, string? Tname,
                    string Text, string Payload, long Bytes, int Trunc, int Epoch, string SrcSid, long Created)>();
                using (var reader = readCmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        copied.Add((
                            reader.GetInt64(0), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                            reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                            reader.GetString(7), reader.GetString(8), reader.GetInt64(9), reader.GetInt32(10),
                            reader.GetInt32(11), reader.GetString(12), reader.GetInt64(13)));
                    }
                }

                long bytesTotal = 0;
                int turns = 0;
                long maxSeq = 0;
                int maxEpoch = 0;
                foreach (var row in copied)
                {
                    var eid = Guid.NewGuid().ToString("N");
                    AppDatabase.Exec(conn, """
                        INSERT INTO agent_rollout_entries(
                          session_id, seq, entry_id, kind, role, run_id, tool_call_id, tool_name,
                          content_text, payload_json, content_bytes, truncated, compaction_epoch, source_session_id, created_unix)
                        VALUES($sid, $seq, $eid, $kind, $role, $run, $tcid, $tname, $text, $payload, $bytes, $trunc, $epoch, $src, $created);
                        """,
                        ("$sid", newSessionId), ("$seq", row.Seq), ("$eid", eid),
                        ("$kind", row.Kind), ("$role", row.Role), ("$run", row.RunId),
                        ("$tcid", row.Tcid), ("$tname", row.Tname),
                        ("$text", row.Text), ("$payload", row.Payload), ("$bytes", row.Bytes),
                        ("$trunc", row.Trunc), ("$epoch", row.Epoch), ("$src", row.SrcSid), ("$created", row.Created));
                    bytesTotal += Encoding.UTF8.GetByteCount(row.Text);
                    if (row.Kind == "user_input") turns++;
                    if (row.Seq > maxSeq) maxSeq = row.Seq;
                    if (row.Epoch > maxEpoch) maxEpoch = row.Epoch;
                }

                AppDatabase.Exec(conn, """
                    UPDATE agent_sessions
                       SET current_head_seq = $head,
                           compaction_epoch = $epoch,
                           rollout_bytes = $bytes,
                           turn_count = $turns
                     WHERE session_id = $sid;
                    """,
                    ("$head", maxSeq), ("$epoch", maxEpoch), ("$bytes", bytesTotal), ("$turns", turns), ("$sid", newSessionId));
            }
        });

        return AgentSessionRepository.GetSessionInternalInTxOrOpen(newSessionId)
            ?? throw new InvalidOperationException("fork_session_missing_after_commit");
    }

    internal static (int DeletedRows, long WorkspaceTotalBytes) PruneRetentionInTx(SqliteConnection conn, DateTimeOffset now)
    {
        var cutoff = now.ToUnixTimeSeconds() - (long)AgentRetentionPolicy.ChatRolloutRetentionDays * 86_400L;
        var deleted = AppDatabase.ExecCount(conn, """
            DELETE FROM agent_rollout_entries
             WHERE session_id IN (SELECT session_id FROM agent_sessions WHERE scope_kind = 'chat_agent')
               AND NOT (
                 kind = 'compaction_summary'
                 AND seq = COALESCE((
                   SELECT MAX(c.seq) FROM agent_rollout_entries c
                    WHERE c.session_id = agent_rollout_entries.session_id AND c.kind = 'compaction_summary'
                 ), -1)
               )
               AND (
                 created_unix < $cutoff
                 OR seq < COALESCE((
                   SELECT MIN(top.seq) FROM (
                     SELECT r.seq FROM agent_rollout_entries r
                      WHERE r.session_id = agent_rollout_entries.session_id
                      ORDER BY r.seq DESC LIMIT $maxKeep
                   ) top
                 ), 0)
               );
            """,
            ("$cutoff", cutoff),
            ("$maxKeep", AgentRetentionPolicy.MaxChatRolloutEntries));

        if (deleted > 0)
        {
            AppDatabase.Exec(conn, """
                UPDATE agent_sessions
                   SET rollout_bytes = COALESCE((
                     SELECT SUM(length(CAST(e.content_text AS BLOB)))
                       FROM agent_rollout_entries e
                      WHERE e.session_id = agent_sessions.session_id
                   ), 0)
                 WHERE scope_kind = 'chat_agent';
                """);
        }

        using var sumCmd = conn.CreateCommand();
        sumCmd.CommandText = "SELECT COALESCE(SUM(rollout_bytes), 0) FROM agent_sessions WHERE scope_kind = 'workspace_owner' AND status <> 'deleted';";
        var workspaceBytes = Convert.ToInt64(sumCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        return (deleted, workspaceBytes);
    }

    private static (long HeadSeq, int Epoch) ReadHeadAndEpoch(SqliteConnection conn, string sessionId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT current_head_seq, compaction_epoch FROM agent_sessions WHERE session_id = $sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("session_not_found");
        return (reader.GetInt64(0), reader.GetInt32(1));
    }

    private static (string Text, long OriginalBytes, bool Truncated) ResolveTruncatedPayload(AgentRolloutEntry entry)
    {
        var (text, measuredBytes, truncated) = RolloutTruncationPolicy.TruncateForPersistence(entry.ContentText);
        var originalBytes = entry.Truncated && entry.ContentBytes > measuredBytes ? entry.ContentBytes : measuredBytes;
        return (text, originalBytes, truncated || entry.Truncated);
    }

    private static AgentRolloutEntry ReadEntry(SqliteDataReader r)
    {
        var rawKind = AgentRolloutCodecs.ParseKind(r.GetString(3));
        var payload = r.GetString(9);
        var kind = rawKind == AgentRolloutKind.SystemNotice && IsReasoningPayload(payload)
            ? AgentRolloutKind.Reasoning
            : rawKind;
        return new()
        {
            SessionId = r.GetString(0),
            Seq = r.GetInt64(1),
            EntryId = r.GetString(2),
            Kind = kind,
            Role = AgentRolloutCodecs.ParseRole(r.GetString(4)),
            RunId = r.GetString(5),
            ToolCallId = r.IsDBNull(6) ? null : r.GetString(6),
            ToolName = r.IsDBNull(7) ? null : r.GetString(7),
            ContentText = r.GetString(8),
            PayloadJson = payload,
            ContentBytes = r.GetInt64(10),
            Truncated = r.GetInt32(11) != 0,
            CompactionEpoch = r.GetInt32(12),
            SourceSessionId = r.GetString(13),
            CreatedUnix = r.GetInt64(14),
        };
    }

    // Zero-migration bridge: v16 CHECK(kind IN (...)) disallows 'reasoning', so persist as 'system_notice' + _rolloutKind marker.
    private static string ToPersistedKind(AgentRolloutKind kind)
        => kind == AgentRolloutKind.Reasoning ? "system_notice" : AgentRolloutCodecs.ToDbValue(kind);

    private static string ToPersistedPayload(AgentRolloutKind kind, string? rawPayload)
    {
        if (kind != AgentRolloutKind.Reasoning)
            return string.IsNullOrWhiteSpace(rawPayload) ? "{}" : rawPayload;

        JsonObject? obj = null;
        if (!string.IsNullOrWhiteSpace(rawPayload))
        {
            try { obj = JsonNode.Parse(rawPayload) as JsonObject; }
            catch (JsonException) { obj = null; }
        }
        obj ??= new JsonObject();
        obj["_rolloutKind"] = "reasoning";
        return obj.ToJsonString();
    }

    private static bool IsReasoningPayload(string payload)
    {
        if (!payload.Contains("\"_rolloutKind\"", StringComparison.Ordinal)) return false;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("_rolloutKind", out var prop)
                && prop.ValueKind == JsonValueKind.String
                && string.Equals(prop.GetString(), "reasoning", StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
