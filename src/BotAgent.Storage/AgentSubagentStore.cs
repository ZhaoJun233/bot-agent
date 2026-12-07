using System.Text.Json;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;
using Microsoft.Data.Sqlite;

namespace BotAgent.Adapters.Persistence;

/// <summary>SQLite v18 repository for single-layer asynchronous subagents.</summary>
public sealed class AgentSubagentStore : ISubagentRepository
{
    public SubagentLink Create(SubagentLink link, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(link);
        var nowUnix = now.ToUnixTimeSeconds();
        var created = link.Progress.CreatedUnix > 0 ? link.Progress.CreatedUnix : nowUnix;
        var updated = link.Progress.UpdatedUnix > 0 ? link.Progress.UpdatedUnix : nowUnix;
        var toolsJson = JsonSerializer.Serialize(link.Delegation.DelegatedTools);
        var normalized = link with
        {
            Progress = link.Progress with { CreatedUnix = created, UpdatedUnix = updated }
        };

        AppDatabase.Write(conn => AppDatabase.Exec(conn, """
            INSERT INTO agent_subagents(
              child_session_id, parent_session_id, root_scope_kind, root_scope_key, title,
              delegated_tool_scope_json, model_profile_id, inherit_context, inherited_at_seq,
              state, last_report_seq, last_terminal_run_id, last_wakeup_input_id,
              created_unix, updated_unix)
            VALUES(
              $cid, $pid, $rkind, $rkey, $title,
              $tools, $model, $inherit, $iseq,
              $state, $rseq, $trun, $wake,
              $created, $updated);
            """,
            ("$cid", normalized.ChildSessionId),
            ("$pid", normalized.ParentSessionId),
            ("$rkind", AgentScopeCodec.ToDbValue(normalized.RootScopeKind)),
            ("$rkey", normalized.RootScopeKey),
            ("$title", normalized.Title),
            ("$tools", toolsJson),
            ("$model", normalized.Delegation.ModelProfileId),
            ("$inherit", normalized.Delegation.InheritContext ? 1 : 0),
            ("$iseq", normalized.Delegation.InheritedAtSeq),
            ("$state", SubagentStateCodec.ToDb(normalized.State)),
            ("$rseq", normalized.Progress.LastReportSeq),
            ("$trun", normalized.Progress.LastTerminalRunId),
            ("$wake", normalized.Progress.LastWakeupInputId),
            ("$created", created),
            ("$updated", updated)));

        return normalized;
    }

    public SubagentLink? GetByChildId(string childSessionId)
    {
        if (string.IsNullOrWhiteSpace(childSessionId)) return null;
        using var conn = AppDatabase.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT child_session_id, parent_session_id, root_scope_kind, root_scope_key, title,
                   delegated_tool_scope_json, model_profile_id, inherit_context, inherited_at_seq,
                   state, last_report_seq, last_terminal_run_id, last_wakeup_input_id,
                   created_unix, updated_unix
              FROM agent_subagents
             WHERE child_session_id = $cid;
            """;
        cmd.Parameters.AddWithValue("$cid", childSessionId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadRow(reader) : null;
    }

    public IReadOnlyList<SubagentLink> ListByParent(string parentSessionId, bool includeArchived = false)
    {
        if (string.IsNullOrWhiteSpace(parentSessionId)) return Array.Empty<SubagentLink>();
        using var conn = AppDatabase.Open();
        return ListByParentInTx(conn, parentSessionId, includeArchived);
    }

    internal static List<SubagentLink> ListByParentInTx(
        SqliteConnection conn, string parentSessionId, bool includeArchived = false)
    {
        if (string.IsNullOrWhiteSpace(parentSessionId)) return [];
        var items = new List<SubagentLink>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT child_session_id, parent_session_id, root_scope_kind, root_scope_key, title,
                   delegated_tool_scope_json, model_profile_id, inherit_context, inherited_at_seq,
                   state, last_report_seq, last_terminal_run_id, last_wakeup_input_id,
                   created_unix, updated_unix
              FROM agent_subagents
             WHERE parent_session_id = $pid
               AND ($incArch = 1 OR state <> 'archived')
             ORDER BY created_unix DESC;
            """;
        cmd.Parameters.AddWithValue("$pid", parentSessionId);
        cmd.Parameters.AddWithValue("$incArch", includeArchived ? 1 : 0);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) items.Add(ReadRow(reader));
        return items;
    }

    public int CountActiveGlobal()
    {
        using var conn = AppDatabase.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(1)
              FROM agent_subagents
             WHERE state IN ('running', 'waiting_approval');
            """;
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public int CountActiveByParent(string parentSessionId)
    {
        if (string.IsNullOrWhiteSpace(parentSessionId)) return 0;
        using var conn = AppDatabase.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(1)
              FROM agent_subagents
             WHERE parent_session_id = $pid
               AND state IN ('running', 'waiting_approval');
            """;
        cmd.Parameters.AddWithValue("$pid", parentSessionId);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public bool UpdateState(string childSessionId, SubagentState nextState, string? terminalRunId, string? wakeupInputId, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(childSessionId)) return false;
        var updated = 0;
        var nextDb = SubagentStateCodec.ToDb(nextState);
        var nowUnix = now.ToUnixTimeSeconds();
        AppDatabase.Write(conn => updated = AppDatabase.ExecCount(conn, """
            UPDATE agent_subagents
               SET state = $state,
                   last_terminal_run_id = COALESCE($trun, last_terminal_run_id),
                   last_wakeup_input_id = COALESCE($wake, last_wakeup_input_id),
                   updated_unix = $now
             WHERE child_session_id = $cid;
            """,
            ("$state", nextDb),
            ("$trun", terminalRunId),
            ("$wake", wakeupInputId),
            ("$now", nowUnix),
            ("$cid", childSessionId)));
        return updated > 0;
    }

    public bool UpdateLastReportSeq(string childSessionId, long lastReportSeq, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(childSessionId)) return false;
        var updated = 0;
        var nowUnix = now.ToUnixTimeSeconds();
        AppDatabase.Write(conn => updated = AppDatabase.ExecCount(conn, """
            UPDATE agent_subagents
               SET last_report_seq = $seq,
                   updated_unix = $now
             WHERE child_session_id = $cid AND $seq >= last_report_seq;
            """,
            ("$seq", lastReportSeq),
            ("$now", nowUnix),
            ("$cid", childSessionId)));
        return updated > 0;
    }

    public int ReconcileRestartStates(DateTimeOffset now)
    {
        var updated = 0;
        AppDatabase.Write(conn => updated = ReconcileOnConnection(conn, now.ToUnixTimeSeconds()));
        return updated;
    }

    internal static int ReconcileOnConnection(SqliteConnection conn, long nowUnix)
        => AppDatabase.ExecCount(conn, """
            UPDATE agent_subagents
               SET state = CASE WHEN state = 'waiting_approval' THEN 'stopped' ELSE 'failed' END,
                   updated_unix = $now
             WHERE state IN ('running', 'waiting_approval');
            """,
            ("$now", nowUnix));

    private static SubagentLink ReadRow(SqliteDataReader r)
    {
        var toolsJson = r.GetString(5);
        var tools = JsonSerializer.Deserialize<string[]>(toolsJson) ?? Array.Empty<string>();
        var delegation = new SubagentDelegation(
            DelegatedTools: tools,
            ModelProfileId: r.GetString(6),
            InheritContext: r.GetInt64(7) != 0,
            InheritedAtSeq: r.IsDBNull(8) ? null : r.GetInt64(8));
        var progress = new SubagentProgress(
            LastReportSeq: r.GetInt64(10),
            LastTerminalRunId: r.IsDBNull(11) ? null : r.GetString(11),
            LastWakeupInputId: r.IsDBNull(12) ? null : r.GetString(12),
            CreatedUnix: r.GetInt64(13),
            UpdatedUnix: r.GetInt64(14));

        return new SubagentLink(
            ChildSessionId: r.GetString(0),
            ParentSessionId: r.GetString(1),
            RootScopeKind: AgentScopeCodec.ParseDbValue(r.GetString(2)),
            RootScopeKey: r.GetString(3),
            Title: r.GetString(4),
            State: SubagentStateCodec.Parse(r.GetString(9)),
            Delegation: delegation,
            Progress: progress);
    }
}
