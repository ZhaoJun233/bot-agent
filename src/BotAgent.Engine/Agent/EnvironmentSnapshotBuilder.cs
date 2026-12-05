using System.Runtime.InteropServices;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;

namespace BotAgent.Engine.Agent;

/// <summary>
/// Computes deterministic EnvironmentSnapshot fingerprints at activation, target/cwd changes,
/// and Compaction epoch boundaries; only appends a rollout entry when the fingerprint changes.
/// </summary>
public sealed class EnvironmentSnapshotBuilder
{
    private readonly IEnvSnapshotRepository _snapshots;
    private readonly IAgentSessionRepository _sessions;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<IReadOnlyList<string>> _allowlistedRoots;

    public EnvironmentSnapshotBuilder(
        IEnvSnapshotRepository snapshots,
        IAgentSessionRepository sessions,
        Func<DateTimeOffset> now,
        Func<IReadOnlyList<string>>? allowlistedRoots = null)
    {
        _snapshots = snapshots ?? throw new ArgumentNullException(nameof(snapshots));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _now = now ?? throw new ArgumentNullException(nameof(now));
        _allowlistedRoots = allowlistedRoots ?? (() => Array.Empty<string>());
    }

    public async ValueTask<(EnvironmentSnapshot Snapshot, bool Changed)> EnsureFreshSnapshotAsync(
        AgentSessionRecord session,
        string runId,
        IExecutionTarget target,
        ExecutionBinding binding,
        IReadOnlyList<string> allowedTools,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(binding);

        var roots = _allowlistedRoots();
        var discovery = await target.DiscoverWorkspaceAsync(binding, roots, ct).ConfigureAwait(false);
        var osDesc = (target is IExecutionTargetMetadata meta && !string.IsNullOrWhiteSpace(meta.OsDescription)
            ? meta.OsDescription
            : RuntimeInformation.OSDescription).Trim();
        var fingerprint = EnvironmentSnapshot.ComputeFingerprintSha256(
            binding.TargetId,
            binding.Cwd,
            osDesc,
            binding.Shell,
            allowedTools,
            discovery.Skills,
            discovery.AgentsMdHash,
            session.CompactionEpoch);

        var latest = _snapshots.GetLatest(session.SessionId, session.CompactionEpoch);
        if (latest is not null && string.Equals(latest.FingerprintSha256, fingerprint, StringComparison.Ordinal))
        {
            return (latest, false);
        }

        var now = _now();
        var promptBlock = EnvironmentSnapshot.RenderPromptBlock(
            binding, osDesc, allowedTools, discovery.Skills,
            discovery.AgentsMdEscaped, discovery.Partial, discovery.ReasonCode);

        var rolloutEntry = _sessions.AppendRollout(session.SessionId, new AgentRolloutEntry
        {
            SessionId = session.SessionId,
            EntryId = Guid.NewGuid().ToString("N"),
            Kind = AgentRolloutKind.EnvSnapshot,
            Role = AgentRolloutRole.System,
            RunId = runId,
            ContentText = promptBlock,
            PayloadJson = binding.ToJson(),
            CompactionEpoch = session.CompactionEpoch,
            SourceSessionId = session.SessionId,
        }, now);

        var saved = _snapshots.Record(new EnvironmentSnapshot
        {
            SnapshotId = "env-" + Guid.NewGuid().ToString("N")[..12],
            SessionId = session.SessionId,
            TargetId = binding.TargetId,
            Cwd = binding.Cwd,
            FingerprintSha256 = fingerprint,
            CompactionEpoch = session.CompactionEpoch,
            SkillsCount = discovery.Skills.Count,
            AgentsMdHash = discovery.AgentsMdHash,
            Partial = discovery.Partial,
            RolloutSeq = rolloutEntry.Seq,
            CreatedUnix = now.ToUnixTimeSeconds(),
        }, now);

        return (saved, true);
    }
}
