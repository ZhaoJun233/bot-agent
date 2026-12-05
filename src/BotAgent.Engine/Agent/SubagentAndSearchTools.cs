using System.Text.Json;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;

namespace BotAgent.Engine.Agent;

/// <summary>
/// Built-in tools for authorized session search (<c>search_sessions</c>) and 1-layer async subagent delegation
/// (<c>spawn_agent</c>, <c>agent_control</c>). Never register spawn/control tools in subagent execution turns.
/// </summary>
public static class SubagentAndSearchTools
{
    public static IReadOnlyList<IAgentTool> CreateForSession(
        AgentSessionRecord callerSession,
        AgentAccessContext callerAccess,
        IAgentSessionRepository sessions,
        ISubagentOrchestrator? subagents = null)
    {
        ArgumentNullException.ThrowIfNull(callerSession);
        ArgumentNullException.ThrowIfNull(callerAccess);
        ArgumentNullException.ThrowIfNull(sessions);

        var tools = new List<IAgentTool>();
        if (callerSession.ScopeKind == AgentScopeKind.WorkspaceOwner
            && callerAccess.CallerScopeKind == AgentScopeKind.WorkspaceOwner
            && callerAccess.IsOwner)
        {
            tools.Add(new SearchSessionsTool(sessions, callerAccess));
        }

        if (subagents is not null
            && callerSession.ScopeKind != AgentScopeKind.Subagent
            && callerAccess.IsOwner)
        {
            tools.Add(new SpawnAgentTool(callerSession, callerAccess, subagents));
            tools.Add(new AgentControlTool(callerSession, callerAccess, subagents));
        }

        return tools;
    }

    public sealed class SearchSessionsTool(IAgentSessionRepository sessions, AgentAccessContext callerAccess) : IAgentTool
    {
        public AgentToolSchema Schema { get; } = new(
            "search_sessions",
            "Search authorized workspace:owner session rollout messages using literal substring match",
            "{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\"},\"limit\":{\"type\":\"integer\"}},\"required\":[\"query\"]}",
            Exclusive: false);

        public bool IsHighRisk => false;

        public bool TryPrepare(AgentToolCall call, ExecutionBinding binding, out string normalizedArgsJson, out string? errorCode)
        {
            normalizedArgsJson = "{}";
            if (!BuiltinExecutionTools.TryParseObject(call.ArgumentsJson, out var p))
            {
                errorCode = "invalid_arguments";
                return false;
            }
            var q = BuiltinExecutionTools.GetString(p, "query");
            if (string.IsNullOrWhiteSpace(q))
            {
                errorCode = "missing_query";
                return false;
            }
            var limit = Math.Clamp(BuiltinExecutionTools.GetInt(p, "limit", 20), 1, AgentRetentionPolicy.MaxRolloutPageLimit);
            normalizedArgsJson = JsonSerializer.Serialize(new { query = q.Trim(), limit });
            errorCode = null;
            return true;
        }

        public ValueTask<(bool Ok, string Output, bool Truncated, string? ErrorCode)> ExecuteAsync(
            AgentToolCall call, ExecutionBinding binding, CancellationToken ct)
        {
            BuiltinExecutionTools.TryParseObject(call.ArgumentsJson, out var p);
            var query = BuiltinExecutionTools.GetString(p, "query") ?? string.Empty;
            var limit = Math.Clamp(BuiltinExecutionTools.GetInt(p, "limit", 20), 1, AgentRetentionPolicy.MaxRolloutPageLimit);
            try
            {
                AgentScopeGuard.EnsureCanSearchRollout(callerAccess, AgentScopeKind.WorkspaceOwner);
                var hits = sessions.SearchRollout(callerAccess, query, null, limit);
                var payload = JsonSerializer.Serialize(new
                {
                    hits = hits.Select(h => new
                    {
                        sessionId = h.SessionId,
                        sourceSessionId = h.SourceSessionId,
                        entryId = h.EntryId,
                        seq = h.Seq,
                        snippet = h.Snippet,
                        totalChars = h.TotalChars,
                    }),
                });
                return ValueTask.FromResult((true, payload, false, (string?)null));
            }
            catch (UnauthorizedAccessException)
            {
                return ValueTask.FromResult((false, "rollout_search_scope_forbidden", false, (string?)"rollout_search_scope_forbidden"));
            }
        }
    }

    public sealed class SpawnAgentTool(
        AgentSessionRecord callerSession,
        AgentAccessContext callerAccess,
        ISubagentOrchestrator orchestrator) : IAgentTool
    {
        public AgentToolSchema Schema { get; } = new(
            "spawn_agent",
            "Spawn a single-layer asynchronous subagent under the current root session (Q7)",
            "{\"type\":\"object\",\"properties\":{\"title\":{\"type\":\"string\"},\"prompt\":{\"type\":\"string\"},\"tools\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}},\"model_profile_id\":{\"type\":\"string\"},\"inherit_context\":{\"type\":\"boolean\"}},\"required\":[\"title\",\"prompt\"]}",
            Exclusive: true);

        public bool IsHighRisk => false;

        public bool TryPrepare(AgentToolCall call, ExecutionBinding binding, out string normalizedArgsJson, out string? errorCode)
        {
            normalizedArgsJson = "{}";
            if (callerSession.ScopeKind == AgentScopeKind.Subagent || callerAccess.CallerScopeKind == AgentScopeKind.Subagent)
            {
                errorCode = "subagent_nesting_forbidden";
                return false;
            }
            if (!BuiltinExecutionTools.TryParseObject(call.ArgumentsJson, out var p))
            {
                errorCode = "invalid_arguments";
                return false;
            }
            var prompt = BuiltinExecutionTools.GetString(p, "prompt");
            if (string.IsNullOrWhiteSpace(prompt))
            {
                errorCode = "missing_prompt";
                return false;
            }
            var title = BuiltinExecutionTools.GetString(p, "title") ?? "子代理任务";
            var model = BuiltinExecutionTools.GetString(p, "model_profile_id");
            var inherit = BuiltinExecutionTools.GetBool(p, "inherit_context", false);
            var tools = ParseStringArray(p, "tools");
            normalizedArgsJson = JsonSerializer.Serialize(new
            {
                title = title.Trim(),
                prompt = prompt.Trim(),
                tools,
                model_profile_id = model,
                inherit_context = inherit,
            });
            errorCode = null;
            return true;
        }

        public async ValueTask<(bool Ok, string Output, bool Truncated, string? ErrorCode)> ExecuteAsync(
            AgentToolCall call, ExecutionBinding binding, CancellationToken ct)
        {
            if (callerSession.ScopeKind == AgentScopeKind.Subagent || callerAccess.CallerScopeKind == AgentScopeKind.Subagent)
                return (false, "subagent_nesting_forbidden", false, "subagent_nesting_forbidden");

            BuiltinExecutionTools.TryParseObject(call.ArgumentsJson, out var p);
            var title = BuiltinExecutionTools.GetString(p, "title") ?? "子代理任务";
            var prompt = BuiltinExecutionTools.GetString(p, "prompt") ?? string.Empty;
            var model = BuiltinExecutionTools.GetString(p, "model_profile_id");
            var inherit = BuiltinExecutionTools.GetBool(p, "inherit_context", false);
            var requestedTools = ParseStringArray(p, "tools");

            var (ok, link, reason) = await orchestrator.SpawnAsync(
                callerAccess, callerSession.SessionId, title, prompt, requestedTools, model, inherit, ct).ConfigureAwait(false);
            if (!ok || link is null)
                return (false, $"spawn_failed:{reason}", false, reason);

            var payload = JsonSerializer.Serialize(new
            {
                childSessionId = link.ChildSessionId,
                state = SubagentStateCodec.ToDb(link.State),
                delegatedTools = link.Delegation.DelegatedTools,
                modelProfileId = link.Delegation.ModelProfileId,
            });
            return (true, payload, false, null);
        }
    }

    public sealed class AgentControlTool(
        AgentSessionRecord callerSession,
        AgentAccessContext callerAccess,
        ISubagentOrchestrator orchestrator) : IAgentTool
    {
        public AgentToolSchema Schema { get; } = new(
            "agent_control",
            "List, send input to, steer, stop, or archive child subagents owned by this root session",
            "{\"type\":\"object\",\"properties\":{\"action\":{\"type\":\"string\"},\"child_session_id\":{\"type\":\"string\"},\"text\":{\"type\":\"string\"}},\"required\":[\"action\"]}",
            Exclusive: true);

        public bool IsHighRisk => false;

        public bool TryPrepare(AgentToolCall call, ExecutionBinding binding, out string normalizedArgsJson, out string? errorCode)
        {
            normalizedArgsJson = "{}";
            if (callerSession.ScopeKind == AgentScopeKind.Subagent || callerAccess.CallerScopeKind == AgentScopeKind.Subagent)
            {
                errorCode = "subagent_nesting_forbidden";
                return false;
            }
            if (!BuiltinExecutionTools.TryParseObject(call.ArgumentsJson, out var p))
            {
                errorCode = "invalid_arguments";
                return false;
            }
            var action = (BuiltinExecutionTools.GetString(p, "action") ?? string.Empty).Trim().ToLowerInvariant();
            if (action is not ("list" or "send" or "followup" or "steer" or "stop" or "archive"))
            {
                errorCode = "invalid_action";
                return false;
            }
            var childId = BuiltinExecutionTools.GetString(p, "child_session_id");
            if (action != "list" && string.IsNullOrWhiteSpace(childId))
            {
                errorCode = "missing_child_session_id";
                return false;
            }
            var text = BuiltinExecutionTools.GetString(p, "text");
            normalizedArgsJson = JsonSerializer.Serialize(new { action, child_session_id = childId, text });
            errorCode = null;
            return true;
        }

        public async ValueTask<(bool Ok, string Output, bool Truncated, string? ErrorCode)> ExecuteAsync(
            AgentToolCall call, ExecutionBinding binding, CancellationToken ct)
        {
            if (callerSession.ScopeKind == AgentScopeKind.Subagent || callerAccess.CallerScopeKind == AgentScopeKind.Subagent)
                return (false, "subagent_nesting_forbidden", false, "subagent_nesting_forbidden");

            BuiltinExecutionTools.TryParseObject(call.ArgumentsJson, out var p);
            var action = (BuiltinExecutionTools.GetString(p, "action") ?? string.Empty).Trim().ToLowerInvariant();
            if (action == "list")
            {
                var items = orchestrator.ListByParent(callerAccess, callerSession.SessionId);
                var json = JsonSerializer.Serialize(items.Select(l => new
                {
                    childSessionId = l.ChildSessionId,
                    title = l.Title,
                    state = SubagentStateCodec.ToDb(l.State),
                    lastReportSeq = l.Progress.LastReportSeq,
                }));
                return (true, json, false, null);
            }

            var childId = BuiltinExecutionTools.GetString(p, "child_session_id") ?? string.Empty;
            var text = BuiltinExecutionTools.GetString(p, "text");
            var ok = await orchestrator.ControlAsync(
                callerAccess, callerSession.SessionId, childId, action, text, ct).ConfigureAwait(false);
            return ok
                ? (true, JsonSerializer.Serialize(new { ok = true, childSessionId = childId, action }), false, null)
                : (false, "subagent_control_failed", false, "subagent_control_failed");
        }
    }

    private static string[]? ParseStringArray(IReadOnlyDictionary<string, JsonElement> props, string key)
    {
        if (!props.TryGetValue(key, out var val) || val.ValueKind != JsonValueKind.Array)
            return null;
        var list = new List<string>();
        foreach (var item in val.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                list.Add(item.GetString()!.Trim());
        }
        return list.Count == 0 ? null : list.ToArray();
    }
}
