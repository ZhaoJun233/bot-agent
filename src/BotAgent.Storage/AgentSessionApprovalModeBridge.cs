using System.Text.Json;
using BotAgent.Domain.Agent;
using Microsoft.Data.Sqlite;

namespace BotAgent.Adapters.Persistence;

/// <summary>
/// Zero-migration transactional bridge storing workspace/subagent full_access mode and global workspace default
/// inside SQLite meta without violating Schema v16 CHECK(approval_granularity IN ('tool_level', 'task_pre_gate')).
/// </summary>
internal static class AgentSessionApprovalModeBridge
{
    private const string FullAccessMetaKey = "agent_session_full_access_v1";
    private const string WorkspaceDefaultMetaKey = "agent_workspace_default_approval_v1";
    private const int MaxTrackedFullAccessSessions = 2048;

    internal static string ToPersistedColumnValue(ApprovalGranularity granularity)
        => granularity == ApprovalGranularity.FullAccess
            ? "tool_level"
            : AgentSessionCodecs.ToDbValue(granularity);

    internal static HashSet<string> LoadFullAccessIds(SqliteConnection conn)
    {
        var raw = AppDatabase.GetMetaInTransaction(conn, FullAccessMetaKey);
        return ParseIdSet(raw);
    }

    internal static void SyncFullAccessFlagInTx(
        SqliteConnection conn,
        string sessionId,
        AgentScopeKind scopeKind,
        ApprovalGranularity granularity)
    {
        if (granularity == ApprovalGranularity.FullAccess && scopeKind == AgentScopeKind.ChatAgent)
        {
            throw new UnauthorizedAccessException("full_access_workspace_only");
        }

        if (string.IsNullOrWhiteSpace(sessionId)) return;
        SyncFullAccessFlagsInTx(conn, [sessionId], granularity);
    }

    internal static void SyncFullAccessFlagsInTx(
        SqliteConnection conn,
        IReadOnlyList<string> sessionIds,
        ApprovalGranularity granularity)
    {
        if (sessionIds.Count == 0) return;

        var raw = AppDatabase.GetMetaInTransaction(conn, FullAccessMetaKey);
        var ordered = ParseOrderedIds(raw);
        var set = new HashSet<string>(ordered, StringComparer.Ordinal);
        var changed = false;

        if (granularity == ApprovalGranularity.FullAccess)
        {
            foreach (var sessionId in sessionIds)
            {
                if (string.IsNullOrWhiteSpace(sessionId) || !set.Add(sessionId)) continue;
                ordered.Add(sessionId);
                changed = true;
            }
            if (ordered.Count > MaxTrackedFullAccessSessions)
            {
                ordered.RemoveRange(0, ordered.Count - MaxTrackedFullAccessSessions);
                changed = true;
            }
        }
        else
        {
            var targets = new HashSet<string>(
                sessionIds.Where(id => !string.IsNullOrWhiteSpace(id)),
                StringComparer.Ordinal);
            if (targets.Count > 0 && ordered.RemoveAll(targets.Contains) > 0)
            {
                changed = true;
            }
        }

        if (!changed) return;

        var payload = JsonSerializer.Serialize(new { version = 1, sessionIds = ordered });
        AppDatabase.SetMetaInTransaction(conn, FullAccessMetaKey, payload);
    }

    internal static ApprovalGranularity ResolveGranularity(
        AgentScopeKind scopeKind,
        string sessionId,
        ApprovalGranularity columnValue,
        IReadOnlySet<string> fullAccessIds)
    {
        if (scopeKind == AgentScopeKind.ChatAgent)
        {
            return columnValue == ApprovalGranularity.FullAccess
                ? ApprovalGranularity.ToolLevel
                : columnValue;
        }

        if (scopeKind is AgentScopeKind.WorkspaceOwner or AgentScopeKind.Subagent
            && fullAccessIds.Contains(sessionId))
        {
            return ApprovalGranularity.FullAccess;
        }

        return columnValue;
    }

    internal static ApprovalGranularity GetWorkspaceDefault()
    {
        var raw = AppDatabase.GetMeta(WorkspaceDefaultMetaKey);
        return string.Equals(raw?.Trim(), "full_access", StringComparison.Ordinal)
            ? ApprovalGranularity.FullAccess
            : ApprovalGranularity.ToolLevel;
    }

    internal static ApprovalGranularity SetWorkspaceDefault(ApprovalGranularity nextDefault)
    {
        if (nextDefault is not (ApprovalGranularity.ToolLevel or ApprovalGranularity.FullAccess))
        {
            throw new ArgumentOutOfRangeException(nameof(nextDefault), nextDefault, "invalid_approval_mode");
        }

        AppDatabase.SetMeta(WorkspaceDefaultMetaKey, AgentSessionCodecs.ToDbValue(nextDefault));
        return nextDefault;
    }

    private static HashSet<string> ParseIdSet(string? raw)
        => new(ParseOrderedIds(raw), StringComparer.Ordinal);

    private static List<string> ParseOrderedIds(string? raw)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return result;

        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return result;
            if (!doc.RootElement.TryGetProperty("version", out var ver)
                || !ver.TryGetInt32(out var version)
                || version != 1)
            {
                return result;
            }
            if (!doc.RootElement.TryGetProperty("sessionIds", out var arr)
                || arr.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) continue;
                var sid = item.GetString();
                if (!string.IsNullOrWhiteSpace(sid) && seen.Add(sid))
                {
                    result.Add(sid);
                }
            }

            if (result.Count > MaxTrackedFullAccessSessions)
            {
                result.RemoveRange(0, result.Count - MaxTrackedFullAccessSessions);
            }
            return result;
        }
        catch (JsonException)
        {
            return new List<string>();
        }
    }
}
