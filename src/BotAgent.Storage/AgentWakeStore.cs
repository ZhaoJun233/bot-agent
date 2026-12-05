using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;
using Microsoft.Data.Sqlite;

namespace BotAgent.Adapters.Persistence;

/// <summary>SQLite v19 repository for controlled Wake endpoints and bounded flood batches (Q9 / Q8).</summary>
public sealed class AgentWakeStore : IWakeEndpointRepository
{
    public WakeEndpointConfig Create(WakeEndpointConfig config, string rawSecret, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(rawSecret);

        var nowUnix = now.ToUnixTimeSeconds();
        var secretRef = string.IsNullOrWhiteSpace(config.SecretRef)
            ? WakePolicy.SecretRefFor(config.EndpointId)
            : config.SecretRef;
        var throttle = WakePolicy.NormalizeThrottle(
            config.Throttle.RateLimitPerMin,
            config.Throttle.CoalesceWindowMs,
            config.Throttle.MaxBufferEvents);
        var createdUnix = config.Stats.CreatedUnix > 0 ? config.Stats.CreatedUnix : nowUnix;
        var updatedUnix = config.Stats.UpdatedUnix > 0 ? config.Stats.UpdatedUnix : nowUnix;
        var normalized = config with
        {
            SecretRef = secretRef,
            Throttle = throttle,
            Stats = config.Stats with { CreatedUnix = createdUnix, UpdatedUnix = updatedUnix },
        };

        AppDatabase.Write(conn =>
        {
            AppDatabase.Exec(conn, """
                INSERT INTO agent_wake_endpoints(
                  endpoint_id, target_session_id, display_name, secret_ref, secret_sha256,
                  auth_mode, enabled, rate_limit_per_min, coalesce_window_ms, max_buffer_events,
                  last_triggered_unix, dropped_events_total, created_unix, updated_unix)
                VALUES(
                  $eid, $sid, $name, $sref, $ssha,
                  $mode, $en, $rate, $coal, $buf,
                  $last, $drop, $created, $updated);
                """,
                ("$eid", normalized.EndpointId),
                ("$sid", normalized.TargetSessionId),
                ("$name", normalized.DisplayName),
                ("$sref", normalized.SecretRef),
                ("$ssha", normalized.SecretSha256),
                ("$mode", WakePolicy.ToDb(normalized.AuthMode)),
                ("$en", normalized.Enabled ? 1 : 0),
                ("$rate", normalized.Throttle.RateLimitPerMin),
                ("$coal", normalized.Throttle.CoalesceWindowMs),
                ("$buf", normalized.Throttle.MaxBufferEvents),
                ("$last", normalized.Stats.LastTriggeredUnix),
                ("$drop", normalized.Stats.DroppedEventsTotal),
                ("$created", createdUnix),
                ("$updated", updatedUnix));
            SecretsStore.SaveNamedInTransaction(conn, normalized.SecretRef, rawSecret.Trim(), nowUnix);
        });

        return normalized;
    }

    public WakeEndpointConfig? GetById(string endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId)) return null;
        using var conn = AppDatabase.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT endpoint_id, target_session_id, display_name, secret_ref, secret_sha256,
                   auth_mode, enabled, rate_limit_per_min, coalesce_window_ms, max_buffer_events,
                   last_triggered_unix, dropped_events_total, created_unix, updated_unix
              FROM agent_wake_endpoints
             WHERE endpoint_id = $eid;
            """;
        cmd.Parameters.AddWithValue("$eid", endpointId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadEndpoint(reader) : null;
    }

    public IReadOnlyList<WakeEndpointConfig> ListAll(string? targetSessionId = null)
    {
        var list = new List<WakeEndpointConfig>();
        using var conn = AppDatabase.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT endpoint_id, target_session_id, display_name, secret_ref, secret_sha256,
                   auth_mode, enabled, rate_limit_per_min, coalesce_window_ms, max_buffer_events,
                   last_triggered_unix, dropped_events_total, created_unix, updated_unix
              FROM agent_wake_endpoints
             WHERE ($sid IS NULL OR target_session_id = $sid)
             ORDER BY created_unix DESC, endpoint_id ASC;
            """;
        cmd.Parameters.AddWithValue("$sid", string.IsNullOrWhiteSpace(targetSessionId) ? DBNull.Value : targetSessionId.Trim());
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(ReadEndpoint(reader));
        return list;
    }

    public WakeEndpointConfig? Update(
        string endpointId,
        string? displayName,
        WakeAuthMode? authMode,
        bool? enabled,
        WakeEndpointThrottle? throttle,
        DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(endpointId)) return null;
        var existing = GetById(endpointId);
        if (existing is null) return null;

        var nextName = string.IsNullOrWhiteSpace(displayName) ? existing.DisplayName : displayName.Trim();
        var nextMode = authMode ?? existing.AuthMode;
        var nextEnabled = enabled ?? existing.Enabled;
        var nextThrottle = throttle is null
            ? existing.Throttle
            : WakePolicy.NormalizeThrottle(throttle.RateLimitPerMin, throttle.CoalesceWindowMs, throttle.MaxBufferEvents);
        var nowUnix = now.ToUnixTimeSeconds();

        var updatedRows = 0;
        AppDatabase.Write(conn => updatedRows = AppDatabase.ExecCount(conn, """
            UPDATE agent_wake_endpoints
               SET display_name = $name,
                   auth_mode = $mode,
                   enabled = $en,
                   rate_limit_per_min = $rate,
                   coalesce_window_ms = $coal,
                   max_buffer_events = $buf,
                   updated_unix = $now
             WHERE endpoint_id = $eid;
            """,
            ("$name", nextName),
            ("$mode", WakePolicy.ToDb(nextMode)),
            ("$en", nextEnabled ? 1 : 0),
            ("$rate", nextThrottle.RateLimitPerMin),
            ("$coal", nextThrottle.CoalesceWindowMs),
            ("$buf", nextThrottle.MaxBufferEvents),
            ("$now", nowUnix),
            ("$eid", endpointId)));

        return updatedRows > 0 ? GetById(endpointId) : null;
    }

    public WakeEndpointConfig? RotateSecret(string endpointId, string newRawSecret, string newSecretSha256, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(endpointId)) return null;
        ArgumentException.ThrowIfNullOrWhiteSpace(newRawSecret);
        ArgumentException.ThrowIfNullOrWhiteSpace(newSecretSha256);

        var existing = GetById(endpointId);
        if (existing is null) return null;

        var nowUnix = now.ToUnixTimeSeconds();
        var updatedRows = 0;
        AppDatabase.Write(conn =>
        {
            updatedRows = AppDatabase.ExecCount(conn, """
                UPDATE agent_wake_endpoints
                   SET secret_sha256 = $sha,
                       updated_unix = $now
                 WHERE endpoint_id = $eid;
                """,
                ("$sha", newSecretSha256),
                ("$now", nowUnix),
                ("$eid", endpointId));
            if (updatedRows > 0)
            {
                SecretsStore.SaveNamedInTransaction(conn, existing.SecretRef, newRawSecret.Trim(), nowUnix);
            }
        });

        return updatedRows > 0 ? GetById(endpointId) : null;
    }

    public bool Delete(string endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId)) return false;
        var existing = GetById(endpointId);
        if (existing is null) return false;

        var deleted = 0;
        AppDatabase.Write(conn =>
        {
            deleted = AppDatabase.ExecCount(conn, """
                DELETE FROM agent_wake_endpoints
                 WHERE endpoint_id = $eid;
                """,
                ("$eid", endpointId));
            SecretsStore.SaveNamedInTransaction(conn, existing.SecretRef, null, 0);
        });
        return deleted > 0;
    }

    public int DisableByTargetSession(string targetSessionId, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(targetSessionId)) return 0;
        var updated = 0;
        AppDatabase.Write(conn => updated = AppDatabase.ExecCount(conn, """
            UPDATE agent_wake_endpoints
               SET enabled = 0,
                   updated_unix = $now
             WHERE target_session_id = $sid AND enabled = 1;
            """,
            ("$now", now.ToUnixTimeSeconds()),
            ("$sid", targetSessionId)));
        return updated;
    }

    public string? ResolveSecretForHmac(string secretRef)
    {
        if (string.IsNullOrWhiteSpace(secretRef) || !secretRef.StartsWith("wake:", StringComparison.Ordinal))
            return null;
        using var conn = AppDatabase.Open();
        var value = SecretsStore.LoadNamedInTransaction(conn, secretRef);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public void RecordTriggered(string endpointId, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(endpointId)) return;
        var nowUnix = now.ToUnixTimeSeconds();
        AppDatabase.Write(conn => AppDatabase.Exec(conn, """
            UPDATE agent_wake_endpoints
               SET last_triggered_unix = $now,
                   updated_unix = $now
             WHERE endpoint_id = $eid;
            """,
            ("$now", nowUnix),
            ("$eid", endpointId)));
    }

    public void IncrementDroppedEvents(string endpointId, int delta, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(endpointId) || delta <= 0) return;
        var nowUnix = now.ToUnixTimeSeconds();
        AppDatabase.Write(conn => AppDatabase.Exec(conn, """
            UPDATE agent_wake_endpoints
               SET dropped_events_total = dropped_events_total + $delta,
                   updated_unix = $now
             WHERE endpoint_id = $eid;
            """,
            ("$delta", delta),
            ("$now", nowUnix),
            ("$eid", endpointId)));
    }

    public WakeBatchRecord? FindBatch(string batchId)
    {
        if (string.IsNullOrWhiteSpace(batchId)) return null;
        using var conn = AppDatabase.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT batch_id, endpoint_id, target_session_id, content_digest,
                   event_count, flood_collapsed, state, wakeup_input_id,
                   created_unix, updated_unix
              FROM agent_wake_batches
             WHERE batch_id = $bid;
            """;
        cmd.Parameters.AddWithValue("$bid", batchId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadBatch(reader) : null;
    }

    public void UpsertBatch(WakeBatchRecord batch, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var nowUnix = now.ToUnixTimeSeconds();
        var created = batch.CreatedUnix > 0 ? batch.CreatedUnix : nowUnix;
        var updated = batch.UpdatedUnix > 0 ? batch.UpdatedUnix : nowUnix;

        AppDatabase.Write(conn => AppDatabase.Exec(conn, """
            INSERT INTO agent_wake_batches(
              batch_id, endpoint_id, target_session_id, content_digest,
              event_count, flood_collapsed, state, wakeup_input_id,
              created_unix, updated_unix)
            VALUES(
              $bid, $eid, $sid, $digest,
              $cnt, $flood, $state, $wake,
              $created, $updated)
            ON CONFLICT(batch_id) DO UPDATE SET
              content_digest = excluded.content_digest,
              event_count = excluded.event_count,
              flood_collapsed = excluded.flood_collapsed,
              state = excluded.state,
              wakeup_input_id = COALESCE(excluded.wakeup_input_id, agent_wake_batches.wakeup_input_id),
              updated_unix = excluded.updated_unix;
            """,
            ("$bid", batch.BatchId),
            ("$eid", batch.EndpointId),
            ("$sid", batch.TargetSessionId),
            ("$digest", batch.ContentDigest),
            ("$cnt", Math.Max(1, batch.EventCount)),
            ("$flood", batch.FloodCollapsed ? 1 : 0),
            ("$state", WakePolicy.ToDb(batch.State)),
            ("$wake", batch.WakeupInputId),
            ("$created", created),
            ("$updated", updated)));
    }

    public IReadOnlyList<WakeBatchRecord> ListBatches(string endpointId, int limit = 50)
    {
        if (string.IsNullOrWhiteSpace(endpointId)) return Array.Empty<WakeBatchRecord>();
        var bounded = Math.Clamp(limit, 1, 200);
        var items = new List<WakeBatchRecord>();
        using var conn = AppDatabase.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT batch_id, endpoint_id, target_session_id, content_digest,
                   event_count, flood_collapsed, state, wakeup_input_id,
                   created_unix, updated_unix
              FROM agent_wake_batches
             WHERE endpoint_id = $eid
             ORDER BY created_unix DESC, batch_id DESC
             LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$eid", endpointId);
        cmd.Parameters.AddWithValue("$limit", bounded);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) items.Add(ReadBatch(reader));
        return items;
    }

    public int PruneBatches(DateTimeOffset now)
    {
        var deleted = 0;
        AppDatabase.Write(conn => deleted = PruneBatchesInTx(conn, now));
        return deleted;
    }

    internal static int PruneBatchesInTx(SqliteConnection conn, DateTimeOffset now)
    {
        var cutoff = now.ToUnixTimeSeconds() - WakePolicy.BatchRetentionDays * 86_400L;
        return AppDatabase.ExecCount(conn, """
            DELETE FROM agent_wake_batches
             WHERE state IN ('accepted', 'handled', 'rejected', 'dropped')
               AND (created_unix < $cutoff
                    OR batch_id IN (
                        SELECT batch_id FROM (
                            SELECT batch_id,
                                   ROW_NUMBER() OVER (PARTITION BY endpoint_id ORDER BY created_unix DESC, batch_id DESC) AS rn
                              FROM agent_wake_batches
                        ) WHERE rn > $maxPerEp
                    ));
            """,
            ("$cutoff", cutoff),
            ("$maxPerEp", WakePolicy.MaxRetainedBatchesPerEndpoint));
    }

    private static WakeEndpointConfig ReadEndpoint(SqliteDataReader r)
        => new(
            EndpointId: r.GetString(0),
            TargetSessionId: r.GetString(1),
            DisplayName: r.GetString(2),
            SecretRef: r.GetString(3),
            SecretSha256: r.GetString(4),
            AuthMode: WakePolicy.ParseAuthMode(r.GetString(5)),
            Enabled: r.GetInt32(6) != 0,
            Throttle: new WakeEndpointThrottle(r.GetInt32(7), r.GetInt32(8), r.GetInt32(9)),
            Stats: new WakeEndpointStats(
                LastTriggeredUnix: r.IsDBNull(10) ? null : r.GetInt64(10),
                DroppedEventsTotal: r.GetInt64(11),
                CreatedUnix: r.GetInt64(12),
                UpdatedUnix: r.GetInt64(13)));

    private static WakeBatchRecord ReadBatch(SqliteDataReader r)
        => new(
            BatchId: r.GetString(0),
            EndpointId: r.GetString(1),
            TargetSessionId: r.GetString(2),
            ContentDigest: r.GetString(3),
            EventCount: r.GetInt32(4),
            FloodCollapsed: r.GetInt32(5) != 0,
            State: WakePolicy.ParseBatchState(r.GetString(6)),
            WakeupInputId: r.IsDBNull(7) ? null : r.GetString(7),
            CreatedUnix: r.GetInt64(8),
            UpdatedUnix: r.GetInt64(9));
}
