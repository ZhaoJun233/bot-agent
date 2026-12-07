using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;
using Microsoft.Data.Sqlite;

namespace BotAgent.Adapters.Persistence;

/// <summary>SQLite v16 repository implementation for IAgentSessionRepository.</summary>
public sealed class AgentSessionRepository : IAgentSessionRepository
{
    private readonly AgentRolloutRepository _rollout = new();
    private readonly AgentInputQueueRepository _queue = new();

    public AgentSessionRecord? GetSession(AgentAccessContext access, string sessionId)
    {
        ArgumentNullException.ThrowIfNull(access);
        var session = GetSessionInternalInTxOrOpen(sessionId);
        if (session is null) return null;
        AgentScopeGuard.EnsureCanAccessSession(access, session);
        return session;
    }

    public AgentSessionRecord? GetSessionInternal(string sessionId)
        => GetSessionInternalInTxOrOpen(sessionId);

    public IReadOnlyList<AgentSessionRecord> ListSessions(
        AgentAccessContext access, AgentScopeKind kind, string scopeKey, bool includeArchived = false, int limit = 50)
    {
        AgentScopeGuard.EnsureCanListScope(access, kind, scopeKey);
        var clamped = Math.Clamp(limit <= 0 ? 50 : limit, 1, AgentRetentionPolicy.MaxRolloutPageLimit);
        var list = new List<AgentSessionRecord>();
        using var conn = AppDatabase.Open();
        using var tx = conn.BeginTransaction(deferred: true);
        var fullAccessIds = AgentSessionApprovalModeBridge.LoadFullAccessIds(conn);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT session_id, scope_kind, scope_key, title, auto_named, status, is_current, active_run_id,
                   current_head_seq, active_compaction_id, compaction_epoch, parent_session_id,
                   forked_from_session_id, forked_at_seq, target_id, cwd, model_profile_id,
                   approval_granularity, rollout_bytes, turn_count, created_unix, updated_unix, last_activity_unix
              FROM agent_sessions
             WHERE scope_kind = $kind
               AND scope_key = $key
               AND status <> 'deleted'
               AND ($incArch = 1 OR status = 'active')
             ORDER BY last_activity_unix DESC, updated_unix DESC
             LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$kind", AgentScopeCodec.ToDbValue(kind));
        cmd.Parameters.AddWithValue("$key", scopeKey);
        cmd.Parameters.AddWithValue("$incArch", includeArchived ? 1 : 0);
        cmd.Parameters.AddWithValue("$limit", clamped);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(ReadSession(reader, fullAccessIds));
        return list;
    }

    public AgentSessionRecord CreateSession(AgentAccessContext access, AgentSessionRecord initial, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(initial);
        AgentScopeGuard.EnsureCanListScope(access, initial.ScopeKind, initial.ScopeKey);
        var created = NormalizeForCreate(initial, now);
        AppDatabase.Write(conn => CreateSessionInTx(conn, created));
        return created;
    }

    internal static void CreateSessionInTx(SqliteConnection conn, AgentSessionRecord record)
    {
        if (record.ApprovalGranularity == ApprovalGranularity.FullAccess && record.ScopeKind == AgentScopeKind.ChatAgent)
        {
            throw new UnauthorizedAccessException("full_access_workspace_only");
        }

        if (record.IsCurrent && record.ScopeKind == AgentScopeKind.ChatAgent && record.Status == AgentSessionStatus.Active)
        {
            AppDatabase.Exec(conn, """
                UPDATE agent_sessions
                   SET is_current = 0, updated_unix = $now
                 WHERE scope_kind = 'chat_agent' AND scope_key = $key AND is_current = 1 AND status = 'active';
                """,
                ("$now", record.UpdatedUnix), ("$key", record.ScopeKey));
        }

        AppDatabase.Exec(conn, """
            INSERT INTO agent_sessions(
              session_id, scope_kind, scope_key, title, auto_named, status, is_current, active_run_id,
              current_head_seq, active_compaction_id, compaction_epoch, parent_session_id,
              forked_from_session_id, forked_at_seq, target_id, cwd, model_profile_id,
              approval_granularity, rollout_bytes, turn_count, created_unix, updated_unix, last_activity_unix)
            VALUES($id, $skind, $skey, $title, $auto, $status, $cur, $run,
                   $head, $cid, $epoch, $parent, $fromSid, $fromSeq, $target, $cwd, $model,
                   $gran, $bytes, $turns, $created, $updated, $activity);
            """,
            ("$id", record.SessionId),
            ("$skind", AgentScopeCodec.ToDbValue(record.ScopeKind)),
            ("$skey", record.ScopeKey),
            ("$title", record.Title),
            ("$auto", record.AutoNamed ? 1 : 0),
            ("$status", AgentSessionCodecs.ToDbValue(record.Status)),
            ("$cur", record.IsCurrent ? 1 : 0),
            ("$run", record.ActiveRunId),
            ("$head", record.CurrentHeadSeq),
            ("$cid", record.ActiveCompactionId),
            ("$epoch", record.CompactionEpoch),
            ("$parent", record.ParentSessionId),
            ("$fromSid", record.ForkedFromSessionId),
            ("$fromSeq", record.ForkedAtSeq),
            ("$target", record.TargetId),
            ("$cwd", record.Cwd),
            ("$model", record.ModelProfileId),
            ("$gran", AgentSessionApprovalModeBridge.ToPersistedColumnValue(record.ApprovalGranularity)),
            ("$bytes", record.RolloutBytes),
            ("$turns", record.TurnCount),
            ("$created", record.CreatedUnix),
            ("$updated", record.UpdatedUnix),
            ("$activity", record.LastActivityUnix));

        if (record.ApprovalGranularity == ApprovalGranularity.FullAccess)
        {
            AgentSessionApprovalModeBridge.SyncFullAccessFlagInTx(
                conn, record.SessionId, record.ScopeKind, ApprovalGranularity.FullAccess);
        }
    }

    public bool TrySetActiveRun(string sessionId, string? expectedRunId, string? nextRunId, DateTimeOffset now)
    {
        var updated = 0;
        AppDatabase.Write(conn => updated = AppDatabase.ExecCount(conn, """
            UPDATE agent_sessions
               SET active_run_id = $next, updated_unix = $now, last_activity_unix = $now
             WHERE session_id = $sid
               AND status = 'active'
               AND (($exp IS NULL AND active_run_id IS NULL) OR active_run_id = $exp);
            """,
            ("$next", nextRunId), ("$now", now.ToUnixTimeSeconds()), ("$sid", sessionId), ("$exp", expectedRunId)));
        return updated == 1;
    }

    public bool UpdateStatus(AgentAccessContext access, string sessionId, AgentSessionStatus nextStatus, DateTimeOffset now)
    {
        var existing = GetSession(access, sessionId);
        if (existing is null) return false;
        AgentSessionTransitions.RequireTransition(existing.Status, nextStatus);
        var updated = 0;
        AppDatabase.Write(conn =>
        {
            updated = AppDatabase.ExecCount(conn, """
                UPDATE agent_sessions
                   SET status = $status,
                       is_current = CASE WHEN $status = 'active' THEN is_current ELSE 0 END,
                       updated_unix = $now
                 WHERE session_id = $sid;
                """,
                ("$status", AgentSessionCodecs.ToDbValue(nextStatus)), ("$now", now.ToUnixTimeSeconds()), ("$sid", sessionId));
            if (updated == 1 && nextStatus == AgentSessionStatus.Deleted)
            {
                var idsToClear = new List<string> { sessionId };
                if (existing.ScopeKind == AgentScopeKind.WorkspaceOwner)
                {
                    idsToClear.AddRange(AgentSubagentStore.ListByParentInTx(conn, sessionId, includeArchived: true)
                        .Select(l => l.ChildSessionId));
                }
                AgentSessionApprovalModeBridge.SyncFullAccessFlagsInTx(
                    conn, idsToClear, ApprovalGranularity.ToolLevel);
            }
        });
        return updated == 1;
    }

    public bool UpdateTitle(AgentAccessContext access, string sessionId, string title, bool autoNamed, DateTimeOffset now)
        => UpdateSessionMetadata(access, sessionId, title, autoNamed, targetId: null, cwd: null, persistedGranularity: null, cascadeChildren: false, inTx: null, now);

    public bool UpdateTarget(AgentAccessContext access, string sessionId, string targetId, string cwd, DateTimeOffset now)
        => UpdateSessionMetadata(access, sessionId, title: null, autoNamed: null, targetId, cwd, persistedGranularity: null, cascadeChildren: false, inTx: null, now);

    public bool UpdateApprovalGranularity(AgentAccessContext access, string sessionId, ApprovalGranularity nextGranularity, DateTimeOffset now)
    {
        var existing = GetSession(access, sessionId);
        if (existing is null) return false;
        if (existing.ScopeKind != AgentScopeKind.WorkspaceOwner)
            throw new UnauthorizedAccessException("full_access_workspace_only");

        return UpdateSessionMetadata(
            access,
            sessionId,
            title: null,
            autoNamed: null,
            targetId: null,
            cwd: null,
            persistedGranularity: AgentSessionApprovalModeBridge.ToPersistedColumnValue(nextGranularity),
            cascadeChildren: true,
            inTx: conn =>
            {
                var ids = new List<string> { sessionId };
                ids.AddRange(AgentSubagentStore.ListByParentInTx(conn, sessionId, includeArchived: true)
                    .Select(l => l.ChildSessionId));
                AgentSessionApprovalModeBridge.SyncFullAccessFlagsInTx(conn, ids, nextGranularity);
            },
            now);
    }

    public ApprovalGranularity GetWorkspaceDefaultApprovalGranularity()
        => AgentSessionApprovalModeBridge.GetWorkspaceDefault();

    public ApprovalGranularity SetWorkspaceDefaultApprovalGranularity(ApprovalGranularity nextDefault, DateTimeOffset now)
        => AgentSessionApprovalModeBridge.SetWorkspaceDefault(nextDefault);

    private bool UpdateSessionMetadata(
        AgentAccessContext access,
        string sessionId,
        string? title,
        bool? autoNamed,
        string? targetId,
        string? cwd,
        string? persistedGranularity,
        bool cascadeChildren,
        Action<SqliteConnection>? inTx,
        DateTimeOffset now)
    {
        var existing = GetSession(access, sessionId);
        if (existing is null) return false;
        var updated = 0;
        AppDatabase.Write(conn =>
        {
            updated = AppDatabase.ExecCount(conn, """
                UPDATE agent_sessions
                   SET title = COALESCE($title, title),
                       auto_named = COALESCE($auto, auto_named),
                       target_id = COALESCE($target, target_id),
                       cwd = COALESCE($cwd, cwd),
                       approval_granularity = COALESCE($gran, approval_granularity),
                       updated_unix = $now
                 WHERE session_id = $sid
                    OR ($cascade = 1 AND parent_session_id = $sid AND scope_kind = 'subagent' AND status <> 'deleted');
                """,
                ("$title", title),
                ("$auto", autoNamed.HasValue ? (autoNamed.Value ? 1 : 0) : null),
                ("$target", targetId),
                ("$cwd", cwd),
                ("$gran", persistedGranularity),
                ("$cascade", cascadeChildren ? 1 : 0),
                ("$now", now.ToUnixTimeSeconds()),
                ("$sid", sessionId));
            if (updated >= 1) inTx?.Invoke(conn);
        });
        return cascadeChildren ? updated >= 1 : updated == 1;
    }

    public bool SetCurrentChatSession(AgentAccessContext access, string scopeKey, string sessionId, DateTimeOffset now)
    {
        var target = GetSession(access, sessionId);
        if (target is null || target.ScopeKind != AgentScopeKind.ChatAgent
            || !string.Equals(target.ScopeKey, scopeKey, StringComparison.Ordinal)
            || target.Status != AgentSessionStatus.Active)
        {
            return false;
        }

        var nowUnix = now.ToUnixTimeSeconds();
        var ok = false;
        AppDatabase.Write(conn =>
        {
            AppDatabase.Exec(conn, """
                UPDATE agent_sessions
                   SET is_current = 0, updated_unix = $now
                 WHERE scope_kind = 'chat_agent' AND scope_key = $key AND is_current = 1 AND status = 'active';
                """,
                ("$now", nowUnix), ("$key", scopeKey));
            ok = AppDatabase.ExecCount(conn, """
                UPDATE agent_sessions
                   SET is_current = 1, updated_unix = $now, last_activity_unix = $now
                 WHERE session_id = $sid AND status = 'active';
                """,
                ("$now", nowUnix), ("$sid", sessionId)) == 1;
        });
        return ok;
    }

    public AgentRolloutEntry AppendRollout(string sessionId, AgentRolloutEntry entry, DateTimeOffset now)
    {
        AgentRolloutEntry? result = null;
        AppDatabase.Write(conn => result = AgentRolloutRepository.AppendRolloutInTx(conn, sessionId, entry, now));
        return result!;
    }

    public AgentRolloutPage ReadRolloutPage(AgentAccessContext access, string sessionId, int compactionEpoch, long? beforeSeq, int limit)
    {
        var session = GetSession(access, sessionId) ?? throw new InvalidOperationException("session_not_found");
        return _rollout.ReadRolloutPage(access, session, compactionEpoch, beforeSeq, limit);
    }

    public IReadOnlyList<AgentSearchHit> SearchRollout(AgentAccessContext access, string query, IReadOnlyList<string>? sessionIds, int limit)
        => _rollout.SearchRollout(access, query, sessionIds, limit);

    public (AgentInputQueueItem Item, bool Replayed) EnqueueInput(AgentInputQueueItem item, DateTimeOffset now)
        => _queue.EnqueueInput(item, now);

    public IReadOnlyList<AgentInputQueueItem> ListPendingInputs(string sessionId)
        => _queue.ListPendingInputs(sessionId);

    public bool TryPromoteToSteer(AgentAccessContext access, string sessionId, string inputId, DateTimeOffset now)
    {
        var session = GetSession(access, sessionId) ?? throw new InvalidOperationException("session_not_found");
        return _queue.TryPromoteToSteer(access, session, inputId, now);
    }

    public bool TryUpdatePendingInput(AgentAccessContext access, string sessionId, string inputId, string nextPayloadJson, string nextDigest, DateTimeOffset now)
    {
        var session = GetSession(access, sessionId) ?? throw new InvalidOperationException("session_not_found");
        return _queue.TryUpdatePendingInput(access, session, inputId, nextPayloadJson, nextDigest, now);
    }

    public bool TryReorderPendingInputs(AgentAccessContext access, string sessionId, IReadOnlyList<string> orderedInputIds, DateTimeOffset now)
    {
        var session = GetSession(access, sessionId) ?? throw new InvalidOperationException("session_not_found");
        return _queue.TryReorderPendingInputs(access, session, orderedInputIds, now);
    }

    public bool TryCancelPendingInput(AgentAccessContext access, string sessionId, string inputId, DateTimeOffset now)
    {
        var session = GetSession(access, sessionId) ?? throw new InvalidOperationException("session_not_found");
        return _queue.TryCancelPendingInput(access, session, inputId, now);
    }

    public AgentInputQueueItem? TryClaimNextPendingInput(string sessionId, string runId, IReadOnlyList<AgentInputKind> allowedKinds, DateTimeOffset now)
        => _queue.TryClaimNextPendingInput(sessionId, runId, allowedKinds, now);

    public void RecordAttempt(AgentModelAttempt attempt, DateTimeOffset now)
        => _queue.RecordAttempt(attempt, now);

    public IReadOnlyList<AgentModelAttempt> ListAttempts(AgentAccessContext access, string sessionId, int limit = 50)
    {
        var session = GetSession(access, sessionId) ?? throw new InvalidOperationException("session_not_found");
        return _queue.ListAttempts(access, session, limit);
    }

    public AgentRolloutEntry CommitCompaction(string sessionId, string compactionId, string summaryText, long throughSeq, DateTimeOffset now)
        => _rollout.CommitCompaction(sessionId, compactionId, summaryText, throughSeq, now);

    public AgentSessionRecord ForkDetached(AgentAccessContext access, string sourceSessionId, string newSessionId, string newTitle, long throughSeq, DateTimeOffset now)
    {
        var source = GetSession(access, sourceSessionId) ?? throw new InvalidOperationException("session_not_found");
        return _rollout.ForkDetached(access, source, newSessionId, newTitle, throughSeq, now);
    }

    public (int DeletedAttempts, int DeletedRolloutRows, long WorkspaceTotalBytes) PruneRetention(DateTimeOffset now)
    {
        (int, int, long) counts = default;
        AppDatabase.Write(conn =>
        {
            var attempts = AgentInputQueueRepository.PruneAttemptsInTx(conn, now);
            var (rolloutRows, workspaceBytes) = AgentRolloutRepository.PruneRetentionInTx(conn, now);
            AgentWakeStore.PruneBatchesInTx(conn, now);
            counts = (attempts, rolloutRows, workspaceBytes);
        });
        return counts;
    }

    public int ReconcileRestartStates(DateTimeOffset now)
    {
        var updated = 0;
        var nowUnix = now.ToUnixTimeSeconds();
        AppDatabase.Write(conn =>
        {
            updated = AppDatabase.ExecCount(conn, """
                UPDATE agent_sessions
                   SET active_run_id = NULL, updated_unix = $now
                 WHERE active_run_id IS NOT NULL;
                """,
                ("$now", nowUnix));
            updated += AgentToolSuspensionStore.ReconcileOnConnection(conn, nowUnix);
            updated += AgentSubagentStore.ReconcileOnConnection(conn, nowUnix);
        });
        return updated;
    }

    internal static IReadOnlyList<string> ListActiveChatScopeKeys()
    {
        var keys = new List<string>();
        using var conn = AppDatabase.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT DISTINCT scope_key
              FROM agent_sessions
             WHERE scope_kind = 'chat_agent' AND status = 'active'
             ORDER BY last_activity_unix DESC;
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) keys.Add(reader.GetString(0));
        return keys;
    }

    internal static AgentSessionRecord? GetSessionInternalInTxOrOpen(string sessionId)
    {
        using var conn = AppDatabase.Open();
        using var tx = conn.BeginTransaction(deferred: true);
        var fullAccessIds = AgentSessionApprovalModeBridge.LoadFullAccessIds(conn);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT session_id, scope_kind, scope_key, title, auto_named, status, is_current, active_run_id,
                   current_head_seq, active_compaction_id, compaction_epoch, parent_session_id,
                   forked_from_session_id, forked_at_seq, target_id, cwd, model_profile_id,
                   approval_granularity, rollout_bytes, turn_count, created_unix, updated_unix, last_activity_unix
              FROM agent_sessions
             WHERE session_id = $sid;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadSession(reader, fullAccessIds) : null;
    }

    private static AgentSessionRecord NormalizeForCreate(AgentSessionRecord initial, DateTimeOffset now)
    {
        var nowUnix = now.ToUnixTimeSeconds();
        return initial with
        {
            SessionId = string.IsNullOrWhiteSpace(initial.SessionId) ? Guid.NewGuid().ToString("N")[..8] : initial.SessionId,
            Title = string.IsNullOrWhiteSpace(initial.Title) ? "默认会话" : initial.Title.Trim(),
            CreatedUnix = initial.CreatedUnix > 0 ? initial.CreatedUnix : nowUnix,
            UpdatedUnix = initial.UpdatedUnix > 0 ? initial.UpdatedUnix : nowUnix,
            LastActivityUnix = initial.LastActivityUnix > 0 ? initial.LastActivityUnix : nowUnix,
        };
    }

    private static AgentSessionRecord ReadSession(SqliteDataReader r, IReadOnlySet<string> fullAccessIds)
    {
        var sessionId = r.GetString(0);
        var scopeKind = AgentScopeCodec.ParseDbValue(r.GetString(1));
        var columnGranularity = AgentSessionCodecs.ParseGranularity(r.GetString(17));
        return new()
        {
            SessionId = sessionId,
            ScopeKind = scopeKind,
            ScopeKey = r.GetString(2),
            Title = r.GetString(3),
            AutoNamed = r.GetInt32(4) != 0,
            Status = AgentSessionCodecs.ParseStatus(r.GetString(5)),
            IsCurrent = r.GetInt32(6) != 0,
            ActiveRunId = r.IsDBNull(7) ? null : r.GetString(7),
            CurrentHeadSeq = r.GetInt64(8),
            ActiveCompactionId = r.IsDBNull(9) ? null : r.GetString(9),
            CompactionEpoch = r.GetInt32(10),
            ParentSessionId = r.IsDBNull(11) ? null : r.GetString(11),
            ForkedFromSessionId = r.IsDBNull(12) ? null : r.GetString(12),
            ForkedAtSeq = r.IsDBNull(13) ? null : r.GetInt64(13),
            TargetId = r.GetString(14),
            Cwd = r.GetString(15),
            ModelProfileId = r.GetString(16),
            ApprovalGranularity = AgentSessionApprovalModeBridge.ResolveGranularity(
                scopeKind, sessionId, columnGranularity, fullAccessIds),
            RolloutBytes = r.GetInt64(18),
            TurnCount = r.GetInt32(19),
            CreatedUnix = r.GetInt64(20),
            UpdatedUnix = r.GetInt64(21),
            LastActivityUnix = r.GetInt64(22),
        };
    }
}
