using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;
using Microsoft.Data.Sqlite;

namespace BotAgent.Adapters.Persistence;

/// <summary>SQLite v17 repository for agent_tool_suspensions (never stores HMAC keys or signed ApprovalTickets).</summary>
public sealed class AgentToolSuspensionStore : IToolSuspensionRepository
{
    public ToolSuspensionState CreateWaiting(ToolSuspensionState suspension, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(suspension);
        var nowUnix = now.ToUnixTimeSeconds();
        var record = suspension with
        {
            SuspensionId = string.IsNullOrWhiteSpace(suspension.SuspensionId) ? Guid.NewGuid().ToString("N")[..12] : suspension.SuspensionId,
            State = ToolSuspensionStatus.Waiting,
            CreatedUnix = suspension.CreatedUnix > 0 ? suspension.CreatedUnix : nowUnix,
            DecidedUnix = null,
        };

        AppDatabase.Write(conn => AppDatabase.Exec(conn, """
            INSERT INTO agent_tool_suspensions(
              suspension_id, session_id, run_id, step_index, approval_request_id, tool_call_id, tool_id,
              args_digest, args_json, execution_binding_json, policy_version, granularity, state, expires_unix, created_unix, decided_unix)
            VALUES($id, $sid, $rid, $step, $req, $call, $tool, $digest, $args, $binding, $pver, $gran, 'waiting', $exp, $created, NULL);
            """,
            ("$id", record.SuspensionId), ("$sid", record.SessionId), ("$rid", record.RunId),
            ("$step", record.StepIndex), ("$req", record.ApprovalRequestId), ("$call", record.ToolCallId),
            ("$tool", record.ToolId), ("$digest", record.ArgsDigest), ("$args", record.ArgsJson),
            ("$binding", record.ExecutionBindingJson), ("$pver", record.PolicyVersion),
            ("$gran", AgentSessionCodecs.ToDbValue(record.Granularity)),
            ("$exp", record.ExpiresUnix), ("$created", record.CreatedUnix)));

        return record;
    }

    public ToolSuspensionState? GetBySuspensionId(string suspensionId)
    {
        if (string.IsNullOrWhiteSpace(suspensionId)) return null;
        using var conn = AppDatabase.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT suspension_id, session_id, run_id, step_index, approval_request_id, tool_call_id, tool_id,
                   args_digest, args_json, execution_binding_json, policy_version, granularity, state, expires_unix, created_unix, decided_unix
              FROM agent_tool_suspensions
             WHERE suspension_id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", suspensionId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadRow(reader) : null;
    }

    public ToolSuspensionState? GetByApprovalRequestId(string approvalRequestId)
    {
        if (string.IsNullOrWhiteSpace(approvalRequestId)) return null;
        using var conn = AppDatabase.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT suspension_id, session_id, run_id, step_index, approval_request_id, tool_call_id, tool_id,
                   args_digest, args_json, execution_binding_json, policy_version, granularity, state, expires_unix, created_unix, decided_unix
              FROM agent_tool_suspensions
             WHERE approval_request_id = $req;
            """;
        cmd.Parameters.AddWithValue("$req", approvalRequestId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadRow(reader) : null;
    }

    public IReadOnlyList<ToolSuspensionState> ListWaiting(int limit = 100)
    {
        var items = new List<ToolSuspensionState>();
        var capped = Math.Clamp(limit, 1, 200);
        using var conn = AppDatabase.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT suspension_id, session_id, run_id, step_index, approval_request_id, tool_call_id, tool_id,
                   args_digest, args_json, execution_binding_json, policy_version, granularity, state, expires_unix, created_unix, decided_unix
              FROM agent_tool_suspensions
             WHERE state = 'waiting'
             ORDER BY created_unix ASC
             LIMIT $lim;
            """;
        cmd.Parameters.AddWithValue("$lim", capped);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) items.Add(ReadRow(reader));
        return items;
    }

    public IReadOnlyList<ToolSuspensionState> ListBySession(string sessionId, int limit = 50)
    {
        var items = new List<ToolSuspensionState>();
        var capped = Math.Clamp(limit, 1, 200);
        using var conn = AppDatabase.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT suspension_id, session_id, run_id, step_index, approval_request_id, tool_call_id, tool_id,
                   args_digest, args_json, execution_binding_json, policy_version, granularity, state, expires_unix, created_unix, decided_unix
              FROM agent_tool_suspensions
             WHERE session_id = $sid
             ORDER BY created_unix DESC
             LIMIT $lim;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$lim", capped);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) items.Add(ReadRow(reader));
        return items;
    }

    public bool TryTransitionState(string suspensionId, ToolSuspensionStatus expected, ToolSuspensionStatus next, DateTimeOffset now)
    {
        var updated = 0;
        var expectedStr = ToolSuspensionCodecs.ToDbValue(expected);
        var nextStr = ToolSuspensionCodecs.ToDbValue(next);
        AppDatabase.Write(conn => updated = AppDatabase.ExecCount(conn, """
            UPDATE agent_tool_suspensions
               SET state = $next, decided_unix = $now
             WHERE suspension_id = $id AND state = $expected;
            """,
            ("$next", nextStr), ("$now", now.ToUnixTimeSeconds()), ("$id", suspensionId), ("$expected", expectedStr)));
        return updated > 0;
    }

    public int ExpireOverdue(DateTimeOffset now)
    {
        var updated = 0;
        var nowUnix = now.ToUnixTimeSeconds();
        AppDatabase.Write(conn => updated = AppDatabase.ExecCount(conn, """
            UPDATE agent_tool_suspensions
               SET state = 'expired', decided_unix = $now
             WHERE state = 'waiting' AND expires_unix <= $now;
            """,
            ("$now", nowUnix)));
        return updated;
    }

    public int ReconcileRestartStates(DateTimeOffset now)
    {
        var updated = 0;
        AppDatabase.Write(conn => updated = ReconcileOnConnection(conn, now.ToUnixTimeSeconds()));
        return updated;
    }

    internal static int ReconcileOnConnection(SqliteConnection conn, long nowUnix)
        => AppDatabase.ExecCount(conn, """
            UPDATE agent_tool_suspensions
               SET state = 'lost_on_restart', decided_unix = $now
             WHERE state = 'waiting';
            """,
            ("$now", nowUnix));

    private static ToolSuspensionState ReadRow(SqliteDataReader r) => new()
    {
        SuspensionId = r.GetString(0),
        SessionId = r.GetString(1),
        RunId = r.GetString(2),
        StepIndex = r.GetInt32(3),
        ApprovalRequestId = r.GetString(4),
        ToolCallId = r.GetString(5),
        ToolId = r.GetString(6),
        ArgsDigest = r.GetString(7),
        ArgsJson = r.GetString(8),
        ExecutionBindingJson = r.GetString(9),
        PolicyVersion = r.GetInt32(10),
        Granularity = AgentSessionCodecs.ParseGranularity(r.GetString(11)),
        State = ToolSuspensionCodecs.ParseStatus(r.GetString(12)),
        ExpiresUnix = r.GetInt64(13),
        CreatedUnix = r.GetInt64(14),
        DecidedUnix = r.IsDBNull(15) ? null : r.GetInt64(15),
    };
}
