using BotAgent.Domain.Agent;
using Microsoft.Data.Sqlite;

namespace BotAgent.Adapters.Persistence;

/// <summary>SQLite v16 repository for agent_input_queue and agent_model_attempts.</summary>
internal sealed class AgentInputQueueRepository
{
    public (AgentInputQueueItem Item, bool Replayed) EnqueueInput(AgentInputQueueItem item, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!AgentInputCodecs.IsValidSourceKind(item.SourceKind))
            throw new ArgumentException("invalid_input_source_kind", nameof(item));

        (AgentInputQueueItem Item, bool Replayed) result = default;
        var nowUnix = now.ToUnixTimeSeconds();
        AppDatabase.Write(conn =>
        {
            if (!string.IsNullOrWhiteSpace(item.IdempotencyKey))
            {
                using var dup = conn.CreateCommand();
                dup.CommandText = """
                    SELECT input_id, session_id, kind, state, sort_order, idempotency_key, content_digest,
                           payload_json, source_kind, consumed_run_id, created_unix, updated_unix
                      FROM agent_input_queue
                     WHERE session_id = $sid AND idempotency_key = $key AND state <> 'cancelled';
                    """;
                dup.Parameters.AddWithValue("$sid", item.SessionId);
                dup.Parameters.AddWithValue("$key", item.IdempotencyKey);
                using var reader = dup.ExecuteReader();
                if (reader.Read())
                {
                    result = (ReadQueueItem(reader), true);
                    return;
                }
            }

            using var orderCmd = conn.CreateCommand();
            orderCmd.CommandText = "SELECT COALESCE(MAX(sort_order), -1) + 1 FROM agent_input_queue WHERE session_id = $sid;";
            orderCmd.Parameters.AddWithValue("$sid", item.SessionId);
            var sortOrder = Convert.ToInt32(orderCmd.ExecuteScalar());
            var inputId = string.IsNullOrWhiteSpace(item.InputId) ? Guid.NewGuid().ToString("N") : item.InputId;
            var createdUnix = item.CreatedUnix > 0 ? item.CreatedUnix : nowUnix;

            AppDatabase.Exec(conn, """
                INSERT INTO agent_input_queue(
                  input_id, session_id, kind, state, sort_order, idempotency_key,
                  content_digest, payload_json, source_kind, consumed_run_id, created_unix, updated_unix)
                VALUES($id, $sid, $kind, $state, $order, $idem, $digest, $payload, $src, $run, $created, $updated);
                """,
                ("$id", inputId), ("$sid", item.SessionId),
                ("$kind", AgentInputCodecs.ToDbValue(item.Kind)),
                ("$state", AgentInputCodecs.ToDbValue(item.State)),
                ("$order", sortOrder),
                ("$idem", string.IsNullOrWhiteSpace(item.IdempotencyKey) ? null : item.IdempotencyKey),
                ("$digest", item.ContentDigest ?? string.Empty),
                ("$payload", string.IsNullOrWhiteSpace(item.PayloadJson) ? "{}" : item.PayloadJson),
                ("$src", item.SourceKind),
                ("$run", item.ConsumedRunId),
                ("$created", createdUnix),
                ("$updated", nowUnix));

            result = (item with
            {
                InputId = inputId,
                SortOrder = sortOrder,
                CreatedUnix = createdUnix,
                UpdatedUnix = nowUnix,
            }, false);
        });
        return result;
    }

    public IReadOnlyList<AgentInputQueueItem> ListPendingInputs(string sessionId)
    {
        var list = new List<AgentInputQueueItem>();
        using var conn = AppDatabase.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT input_id, session_id, kind, state, sort_order, idempotency_key, content_digest,
                   payload_json, source_kind, consumed_run_id, created_unix, updated_unix
              FROM agent_input_queue
             WHERE session_id = $sid AND state = 'pending'
             ORDER BY sort_order ASC, created_unix ASC;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(ReadQueueItem(reader));
        return list;
    }

    public bool TryPromoteToSteer(AgentAccessContext access, AgentSessionRecord session, string inputId, DateTimeOffset now)
    {
        AgentScopeGuard.EnsureCanAccessSession(access, session);
        var updated = 0;
        AppDatabase.Write(conn => updated = AppDatabase.ExecCount(conn, """
            UPDATE agent_input_queue
               SET kind = 'steer', updated_unix = $now
             WHERE session_id = $sid AND input_id = $id AND state = 'pending' AND kind IN ('prompt', 'followup');
            """,
            ("$now", now.ToUnixTimeSeconds()), ("$sid", session.SessionId), ("$id", inputId)));
        return updated == 1;
    }

    public bool TryUpdatePendingInput(AgentAccessContext access, AgentSessionRecord session, string inputId, string nextPayloadJson, string nextDigest, DateTimeOffset now)
    {
        AgentScopeGuard.EnsureCanAccessSession(access, session);
        var updated = 0;
        AppDatabase.Write(conn => updated = AppDatabase.ExecCount(conn, """
            UPDATE agent_input_queue
               SET payload_json = $payload, content_digest = $digest, updated_unix = $now
             WHERE session_id = $sid AND input_id = $id AND state = 'pending';
            """,
            ("$payload", nextPayloadJson), ("$digest", nextDigest), ("$now", now.ToUnixTimeSeconds()),
            ("$sid", session.SessionId), ("$id", inputId)));
        return updated == 1;
    }

    public bool TryReorderPendingInputs(AgentAccessContext access, AgentSessionRecord session, IReadOnlyList<string> orderedInputIds, DateTimeOffset now)
    {
        AgentScopeGuard.EnsureCanAccessSession(access, session);
        ArgumentNullException.ThrowIfNull(orderedInputIds);
        var nowUnix = now.ToUnixTimeSeconds();
        var ok = false;
        AppDatabase.Write(conn =>
        {
            for (var i = 0; i < orderedInputIds.Count; i++)
            {
                AppDatabase.Exec(conn, """
                    UPDATE agent_input_queue
                       SET sort_order = $order, updated_unix = $now
                     WHERE session_id = $sid AND input_id = $id AND state = 'pending';
                    """,
                    ("$order", i), ("$now", nowUnix), ("$sid", session.SessionId), ("$id", orderedInputIds[i]));
            }
            ok = true;
        });
        return ok;
    }

    public bool TryCancelPendingInput(AgentAccessContext access, AgentSessionRecord session, string inputId, DateTimeOffset now)
    {
        AgentScopeGuard.EnsureCanAccessSession(access, session);
        var updated = 0;
        AppDatabase.Write(conn => updated = AppDatabase.ExecCount(conn, """
            UPDATE agent_input_queue
               SET state = 'cancelled', idempotency_key = NULL, updated_unix = $now
             WHERE session_id = $sid AND input_id = $id AND state = 'pending';
            """,
            ("$now", now.ToUnixTimeSeconds()), ("$sid", session.SessionId), ("$id", inputId)));
        return updated == 1;
    }

    public AgentInputQueueItem? TryClaimNextPendingInput(string sessionId, string runId, IReadOnlyList<AgentInputKind> allowedKinds, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(allowedKinds);
        if (allowedKinds.Count == 0) return null;
        var kindFilter = "|" + string.Join("|", allowedKinds.Select(AgentInputCodecs.ToDbValue)) + "|";
        AgentInputQueueItem? claimed = null;
        var nowUnix = now.ToUnixTimeSeconds();
        AppDatabase.Write(conn =>
        {
            using var select = conn.CreateCommand();
            select.CommandText = """
                SELECT input_id, session_id, kind, state, sort_order, idempotency_key, content_digest,
                       payload_json, source_kind, consumed_run_id, created_unix, updated_unix
                  FROM agent_input_queue
                 WHERE session_id = $sid AND state = 'pending' AND instr($kinds, '|' || kind || '|') > 0
                 ORDER BY sort_order ASC, created_unix ASC
                 LIMIT 1;
                """;
            select.Parameters.AddWithValue("$sid", sessionId);
            select.Parameters.AddWithValue("$kinds", kindFilter);
            AgentInputQueueItem? candidate = null;
            using (var reader = select.ExecuteReader())
            {
                if (reader.Read()) candidate = ReadQueueItem(reader);
            }
            if (candidate is null) return;

            var rows = AppDatabase.ExecCount(conn, """
                UPDATE agent_input_queue
                   SET state = 'consumed', consumed_run_id = $run, updated_unix = $now
                 WHERE input_id = $id AND state = 'pending';
                """,
                ("$run", runId), ("$now", nowUnix), ("$id", candidate.InputId));
            if (rows == 1)
            {
                claimed = candidate with { State = AgentInputState.Consumed, ConsumedRunId = runId, UpdatedUnix = nowUnix };
            }
        });
        return claimed;
    }

    public void RecordAttempt(AgentModelAttempt attempt, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        var createdUnix = attempt.CreatedUnix > 0 ? attempt.CreatedUnix : now.ToUnixTimeSeconds();
        AppDatabase.Write(conn => AppDatabase.Exec(conn, """
            INSERT INTO agent_model_attempts(
              attempt_id, session_id, run_id, step_index, attempt_index, protocol_mode, fallback_reason,
              provider_id, model_id, status, head_seq_boundary, result_entry_id,
              prompt_tokens, completion_tokens, cached_prompt_tokens, cache_write_tokens,
              duration_ms, error_code, safe_error_summary, created_unix)
            VALUES($id, $sid, $run, $step, $idx, $proto, $reason, $prov, $model, $status,
                   $head, $entry, $pt, $ct, $cpt, $cwt, $dur, $errCode, $errSum, $created);
            """,
            ("$id", attempt.AttemptId), ("$sid", attempt.SessionId), ("$run", attempt.RunId),
            ("$step", attempt.StepIndex), ("$idx", attempt.AttemptIndex),
            ("$proto", AgentModelAttemptCodecs.ToDbValue(attempt.ProtocolMode)),
            ("$reason", attempt.FallbackReason ?? string.Empty),
            ("$prov", attempt.ProviderId ?? string.Empty), ("$model", attempt.ModelId ?? string.Empty),
            ("$status", AgentModelAttemptCodecs.ToDbValue(attempt.Status)),
            ("$head", attempt.HeadSeqBoundary), ("$entry", attempt.ResultEntryId),
            ("$pt", attempt.PromptTokens), ("$ct", attempt.CompletionTokens),
            ("$cpt", attempt.CachedPromptTokens), ("$cwt", attempt.CacheWriteTokens),
            ("$dur", attempt.DurationMs), ("$errCode", attempt.ErrorCode ?? string.Empty),
            ("$errSum", attempt.SafeErrorSummary ?? string.Empty), ("$created", createdUnix)));
    }

    public IReadOnlyList<AgentModelAttempt> ListAttempts(AgentAccessContext access, AgentSessionRecord session, int limit)
    {
        AgentScopeGuard.EnsureCanAccessSession(access, session);
        var clamped = Math.Clamp(limit <= 0 ? 50 : limit, 1, AgentRetentionPolicy.MaxRolloutPageLimit);
        var list = new List<AgentModelAttempt>();
        using var conn = AppDatabase.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT attempt_id, session_id, run_id, step_index, attempt_index, protocol_mode, fallback_reason,
                   provider_id, model_id, status, head_seq_boundary, result_entry_id,
                   prompt_tokens, completion_tokens, cached_prompt_tokens, cache_write_tokens,
                   duration_ms, error_code, safe_error_summary, created_unix
              FROM agent_model_attempts
             WHERE session_id = $sid
             ORDER BY created_unix DESC, rowid DESC
             LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$sid", session.SessionId);
        cmd.Parameters.AddWithValue("$limit", clamped);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new AgentModelAttempt
            {
                AttemptId = reader.GetString(0),
                SessionId = reader.GetString(1),
                RunId = reader.GetString(2),
                StepIndex = reader.GetInt32(3),
                AttemptIndex = reader.GetInt32(4),
                ProtocolMode = AgentModelAttemptCodecs.ParseProtocolMode(reader.GetString(5)),
                FallbackReason = reader.GetString(6),
                ProviderId = reader.GetString(7),
                ModelId = reader.GetString(8),
                Status = AgentModelAttemptCodecs.ParseStatus(reader.GetString(9)),
                HeadSeqBoundary = reader.GetInt64(10),
                ResultEntryId = reader.IsDBNull(11) ? null : reader.GetString(11),
                PromptTokens = reader.GetInt32(12),
                CompletionTokens = reader.GetInt32(13),
                CachedPromptTokens = reader.IsDBNull(14) ? null : reader.GetInt32(14),
                CacheWriteTokens = reader.IsDBNull(15) ? null : reader.GetInt32(15),
                DurationMs = reader.GetInt64(16),
                ErrorCode = reader.GetString(17),
                SafeErrorSummary = reader.GetString(18),
                CreatedUnix = reader.GetInt64(19),
            });
        }
        return list;
    }

    internal static int PruneAttemptsInTx(SqliteConnection conn, DateTimeOffset now)
    {
        var cutoff = now.ToUnixTimeSeconds() - (long)AgentRetentionPolicy.AttemptRetentionDays * 86_400L;
        return AppDatabase.ExecCount(conn, """
            DELETE FROM agent_model_attempts
             WHERE created_unix < $cutoff
                OR rowid NOT IN (
                  SELECT a.rowid FROM agent_model_attempts a
                   WHERE (
                     SELECT COUNT(*) FROM agent_model_attempts b
                      WHERE b.session_id = a.session_id
                        AND (b.created_unix > a.created_unix OR (b.created_unix = a.created_unix AND b.rowid >= a.rowid))
                   ) <= $maxKeep
                );
            """,
            ("$cutoff", cutoff),
            ("$maxKeep", AgentRetentionPolicy.MaxAttemptsPerSession));
    }

    private static AgentInputQueueItem ReadQueueItem(SqliteDataReader r) => new()
    {
        InputId = r.GetString(0),
        SessionId = r.GetString(1),
        Kind = AgentInputCodecs.ParseKind(r.GetString(2)),
        State = AgentInputCodecs.ParseState(r.GetString(3)),
        SortOrder = r.GetInt32(4),
        IdempotencyKey = r.IsDBNull(5) ? null : r.GetString(5),
        ContentDigest = r.GetString(6),
        PayloadJson = r.GetString(7),
        SourceKind = r.GetString(8),
        ConsumedRunId = r.IsDBNull(9) ? null : r.GetString(9),
        CreatedUnix = r.GetInt64(10),
        UpdatedUnix = r.GetInt64(11),
    };
}
