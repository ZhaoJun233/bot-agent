extern alias StorageModule;

using BotAgent.Domain.Agent;
using Microsoft.Data.Sqlite;
using StorageDatabase = StorageModule::BotAgent.Adapters.Persistence.AppDatabase;
using StorageSecrets = StorageModule::BotAgent.Adapters.Persistence.SecretsStore;
using StorageSessionRepo = StorageModule::BotAgent.Adapters.Persistence.AgentSessionRepository;
using StorageWakeRepo = StorageModule::BotAgent.Adapters.Persistence.AgentWakeStore;

namespace BotAgent.ReviewRemediationProbe;

internal static class PhaseDWakeStorageTests
{
    public static Task RunAsync(Action<bool, string> check)
    {
        VerifyV19SchemaTriggerAndZeroPlaintext(check);
        VerifyRotateDeleteDisableAndPrune(check);
        return Task.CompletedTask;
    }

    private static void VerifyV19SchemaTriggerAndZeroPlaintext(Action<bool, string> check)
    {
        var userVersion = StorageDatabase.Scalar<long>("PRAGMA user_version;");
        var epTable = StorageDatabase.Scalar<long>(
            "SELECT COUNT(1) FROM sqlite_master WHERE type='table' AND name='agent_wake_endpoints';");
        var batchTable = StorageDatabase.Scalar<long>(
            "SELECT COUNT(1) FROM sqlite_master WHERE type='table' AND name='agent_wake_batches';");
        var trigCount = StorageDatabase.Scalar<long>(
            "SELECT COUNT(1) FROM sqlite_master WHERE type='trigger' AND name='trg_agent_wake_no_subagent';");
        check(userVersion == 20 && epTable == 1 && batchTable == 1 && trigCount == 1,
            "v20 upgrades SQLite cleanly with agent_wake_endpoints, agent_wake_batches, and trg_agent_wake_no_subagent");

        var now = new DateTimeOffset(2026, 12, 5, 14, 0, 0, TimeSpan.Zero);
        var sessions = new StorageSessionRepo();
        var wakes = new StorageWakeRepo();
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);

        var root = sessions.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-d-root", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
        }, now);
        var sub = sessions.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-d-sub", ScopeKind = AgentScopeKind.Subagent, ScopeKey = "workspace:owner", ParentSessionId = root.SessionId,
        }, now);

        const string rawSecret = "wk_synthetic_high_entropy_secret_001";
        var created = wakes.Create(new WakeEndpointConfig(
            EndpointId: "wk-d-1",
            TargetSessionId: root.SessionId,
            DisplayName: "CI Build Hook",
            SecretRef: WakePolicy.SecretRefFor("wk-d-1"),
            SecretSha256: WakePolicy.ComputeSha256Hex(rawSecret),
            AuthMode: WakeAuthMode.HmacSha256,
            Enabled: false,
            Throttle: new WakeEndpointThrottle(10, 3000, 32),
            Stats: new WakeEndpointStats(null, 0, now.ToUnixTimeSeconds(), now.ToUnixTimeSeconds())),
            rawSecret, now);

        var secrets = new StorageSecrets();
        var storedSecret = secrets.Load(created.SecretRef);
        var tableDump = StorageDatabase.Query(
            "SELECT secret_ref || '|' || secret_sha256 || '|' || display_name FROM agent_wake_endpoints WHERE endpoint_id='wk-d-1';",
            r => r.GetString(0)).FirstOrDefault() ?? string.Empty;

        check(!created.Enabled
            && !tableDump.Contains(rawSecret, StringComparison.Ordinal)
            && created.SecretSha256 == WakePolicy.ComputeSha256Hex(rawSecret)
            && storedSecret == rawSecret,
            "v19 agent_wake_endpoints defaults disabled and stores only secret_ref + secret_sha256 without plaintext");

        // Trigger must abort binding wake endpoint to a subagent session
        bool subagentAborted = false;
        try
        {
            wakes.Create(new WakeEndpointConfig(
                EndpointId: "wk-d-badsub",
                TargetSessionId: sub.SessionId,
                DisplayName: "Bad Subagent Wake",
                SecretRef: WakePolicy.SecretRefFor("wk-d-badsub"),
                SecretSha256: WakePolicy.ComputeSha256Hex("wk_bad"),
                AuthMode: WakeAuthMode.Bearer,
                Enabled: false,
                Throttle: new WakeEndpointThrottle(10, 3000, 32),
                Stats: new WakeEndpointStats(null, 0, now.ToUnixTimeSeconds(), now.ToUnixTimeSeconds())),
                "wk_bad", now);
        }
        catch (SqliteException ex) when (ex.Message.Contains("wake_subagent_forbidden", StringComparison.Ordinal))
        {
            subagentAborted = true;
        }
        check(subagentAborted && wakes.GetById("wk-d-badsub") is null,
            "v19 trg_agent_wake_no_subagent aborts wake registration against subagent session");
    }

    private static void VerifyRotateDeleteDisableAndPrune(Action<bool, string> check)
    {
        var now = new DateTimeOffset(2026, 12, 5, 14, 10, 0, TimeSpan.Zero);
        var sessions = new StorageSessionRepo();
        var wakes = new StorageWakeRepo();
        var secrets = new StorageSecrets();
        var owner = new AgentAccessContext(AgentScopeKind.WorkspaceOwner, "workspace:owner", IsOwner: true);

        var root = sessions.CreateSession(owner, new AgentSessionRecord
        {
            SessionId = "s-d-root2", ScopeKind = AgentScopeKind.WorkspaceOwner, ScopeKey = "workspace:owner",
        }, now);

        var ep = wakes.Create(new WakeEndpointConfig(
            EndpointId: "wk-d-rot",
            TargetSessionId: root.SessionId,
            DisplayName: "Rotate Hook",
            SecretRef: WakePolicy.SecretRefFor("wk-d-rot"),
            SecretSha256: WakePolicy.ComputeSha256Hex("wk_old_secret"),
            AuthMode: WakeAuthMode.HmacSha256,
            Enabled: true,
            Throttle: new WakeEndpointThrottle(5, 0, 8),
            Stats: new WakeEndpointStats(null, 0, now.ToUnixTimeSeconds(), now.ToUnixTimeSeconds())),
            "wk_old_secret", now);

        const string newSecret = "wk_rotated_secret_xyz";
        var rotated = wakes.RotateSecret(ep.EndpointId, newSecret, WakePolicy.ComputeSha256Hex(newSecret), now.AddSeconds(5));
        check(rotated is not null
            && rotated.SecretSha256 == WakePolicy.ComputeSha256Hex(newSecret)
            && secrets.Load(ep.SecretRef) == newSecret,
            "v19 RotateSecret atomically updates secrets table and secret_sha256");

        var disabledCount = wakes.DisableByTargetSession(root.SessionId, now.AddSeconds(10));
        check(disabledCount == 1 && wakes.GetById(ep.EndpointId)?.Enabled == false,
            "v19 DisableByTargetSession disables active wakes on target session");

        // Q8 batch retention: old > 7d and > 500 per endpoint pruned; buffered kept
        var oldUnix = now.AddDays(-8).ToUnixTimeSeconds();
        wakes.UpsertBatch(new WakeBatchRecord("wb-old", ep.EndpointId, root.SessionId, "d0", 1, false, WakeBatchState.Accepted, "in-0", oldUnix, oldUnix), now.AddDays(-8));
        wakes.UpsertBatch(new WakeBatchRecord("wb-buf-old", ep.EndpointId, root.SessionId, "d0b", 1, false, WakeBatchState.Buffered, null, oldUnix, oldUnix), now.AddDays(-8));
        for (var i = 0; i < 505; i++)
        {
            var t = now.AddSeconds(i);
            wakes.UpsertBatch(new WakeBatchRecord($"wb-r-{i:D3}", ep.EndpointId, root.SessionId, $"d{i}", 1, false, WakeBatchState.Accepted, $"in-{i}", t.ToUnixTimeSeconds(), t.ToUnixTimeSeconds()), t);
        }
        var (_, _, _) = sessions.PruneRetention(now.AddMinutes(10));
        var remaining = wakes.ListBatches(ep.EndpointId, 200);
        var countAll = StorageDatabase.Scalar<long>($"SELECT COUNT(1) FROM agent_wake_batches WHERE endpoint_id='{ep.EndpointId}';");
        check(wakes.FindBatch("wb-old") is null
            && wakes.FindBatch("wb-buf-old") is not null
            && countAll <= 501
            && remaining.Count > 0,
            "v19 Q8 retention prunes terminal batches > 7d and > 500 per endpoint while retaining buffered rows");

        check(wakes.Delete(ep.EndpointId) && wakes.GetById(ep.EndpointId) is null && secrets.Load(ep.SecretRef) is null,
            "v19 Delete removes wake endpoint, cascades batches, and revokes secret");
    }
}
