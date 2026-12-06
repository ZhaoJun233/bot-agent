using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;
using Microsoft.Data.Sqlite;

namespace BotAgent.Adapters.Persistence;

/// <summary>SQLite v17 repository for deterministic agent_env_snapshots.</summary>
public sealed class AgentEnvSnapshotStore : IEnvSnapshotRepository
{
    public EnvironmentSnapshot? GetLatest(string sessionId, int compactionEpoch)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        using var conn = AppDatabase.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT snapshot_id, session_id, target_id, cwd, fingerprint_sha256, compaction_epoch,
                   skills_count, agents_md_hash, partial, rollout_seq, created_unix
              FROM agent_env_snapshots
             WHERE session_id = $sid AND compaction_epoch = $epoch
             ORDER BY created_unix DESC, rowid DESC
             LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$epoch", compactionEpoch);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadRow(reader) : null;
    }

    public EnvironmentSnapshot Record(EnvironmentSnapshot snapshot, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var nowUnix = now.ToUnixTimeSeconds();
        var record = snapshot with
        {
            SnapshotId = string.IsNullOrWhiteSpace(snapshot.SnapshotId) ? Guid.NewGuid().ToString("N")[..12] : snapshot.SnapshotId,
            CreatedUnix = snapshot.CreatedUnix > 0 ? snapshot.CreatedUnix : nowUnix,
        };

        AppDatabase.Write(conn => AppDatabase.Exec(conn, """
            INSERT INTO agent_env_snapshots(
              snapshot_id, session_id, target_id, cwd, fingerprint_sha256, compaction_epoch,
              skills_count, agents_md_hash, partial, rollout_seq, created_unix)
            VALUES($id, $sid, $tid, $cwd, $fp, $epoch, $skills, $agents, $partial, $seq, $created);
            """,
            ("$id", record.SnapshotId), ("$sid", record.SessionId), ("$tid", record.TargetId),
            ("$cwd", record.Cwd), ("$fp", record.FingerprintSha256), ("$epoch", record.CompactionEpoch),
            ("$skills", record.SkillsCount), ("$agents", record.AgentsMdHash),
            ("$partial", record.Partial ? 1 : 0), ("$seq", record.RolloutSeq), ("$created", record.CreatedUnix)));

        return record;
    }

    public IReadOnlyList<EnvironmentSnapshot> ListBySession(string sessionId, int limit = 20)
    {
        var list = new List<EnvironmentSnapshot>();
        var capped = Math.Clamp(limit, 1, 200);
        using var conn = AppDatabase.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT snapshot_id, session_id, target_id, cwd, fingerprint_sha256, compaction_epoch,
                   skills_count, agents_md_hash, partial, rollout_seq, created_unix
              FROM agent_env_snapshots
             WHERE session_id = $sid
             ORDER BY created_unix DESC, rowid DESC
             LIMIT $lim;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$lim", capped);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(ReadRow(reader));
        return list;
    }

    private static EnvironmentSnapshot ReadRow(SqliteDataReader r) => new()
    {
        SnapshotId = r.GetString(0),
        SessionId = r.GetString(1),
        TargetId = r.GetString(2),
        Cwd = r.GetString(3),
        FingerprintSha256 = r.GetString(4),
        CompactionEpoch = r.GetInt32(5),
        SkillsCount = r.GetInt32(6),
        AgentsMdHash = r.GetString(7),
        Partial = r.GetInt32(8) != 0,
        RolloutSeq = r.GetInt64(9),
        CreatedUnix = r.GetInt64(10),
    };
}
