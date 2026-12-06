using System.Text.Json;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;

namespace BotAgent.Engine.Agent;

/// <summary>
/// Built-in Exclusive tool that switches the active execution target of an authorized owner workspace session
/// while preserving affinity on already-started process handles. Never expose to subagents.
/// </summary>
public sealed class SwitchTargetTool : IAgentTool
{
    private readonly AgentSessionRecord _callerSession;
    private readonly AgentAccessContext _callerAccess;
    private readonly IExecutionTargetRegistry _targets;
    private readonly IAgentSessionRepository _sessions;
    private readonly Func<DateTimeOffset> _now;

    public SwitchTargetTool(
        AgentSessionRecord callerSession,
        AgentAccessContext callerAccess,
        IExecutionTargetRegistry targets,
        IAgentSessionRepository sessions,
        Func<DateTimeOffset> now)
    {
        _callerSession = callerSession ?? throw new ArgumentNullException(nameof(callerSession));
        _callerAccess = callerAccess ?? throw new ArgumentNullException(nameof(callerAccess));
        _targets = targets ?? throw new ArgumentNullException(nameof(targets));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _now = now ?? throw new ArgumentNullException(nameof(now));
    }

    public AgentToolSchema Schema { get; } = new(
        "switch_target",
        "Switch the active execution target for this workspace:owner session without drifting live process handles",
        "{\"type\":\"object\",\"properties\":{\"target_id\":{\"type\":\"string\"},\"cwd\":{\"type\":\"string\"}},\"required\":[\"target_id\"]}",
        Exclusive: true);

    public bool IsHighRisk => false;

    public bool TryPrepare(AgentToolCall call, ExecutionBinding binding, out string normalizedArgsJson, out string? errorCode)
    {
        normalizedArgsJson = "{}";
        if (!IsAuthorizedOwner())
        {
            errorCode = "switch_target_forbidden";
            return false;
        }
        if (!BuiltinExecutionTools.TryParseObject(call.ArgumentsJson, out var p))
        {
            errorCode = "invalid_arguments";
            return false;
        }
        var targetId = BuiltinExecutionTools.GetString(p, "target_id");
        if (string.IsNullOrWhiteSpace(targetId))
        {
            errorCode = "missing_target_id";
            return false;
        }
        var cwd = (BuiltinExecutionTools.GetString(p, "cwd") ?? string.Empty).Trim();
        normalizedArgsJson = JsonSerializer.Serialize(new { target_id = targetId.Trim(), cwd });
        errorCode = null;
        return true;
    }

    public async ValueTask<(bool Ok, string Output, bool Truncated, string? ErrorCode)> ExecuteAsync(
        AgentToolCall call, ExecutionBinding binding, CancellationToken ct)
    {
        if (!IsAuthorizedOwner())
            return (false, "switch_target_forbidden", false, "switch_target_forbidden");

        BuiltinExecutionTools.TryParseObject(call.ArgumentsJson, out var p);
        var targetId = (BuiltinExecutionTools.GetString(p, "target_id") ?? string.Empty).Trim();
        var cwd = (BuiltinExecutionTools.GetString(p, "cwd") ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(targetId))
            return (false, "missing_target_id", false, "missing_target_id");

        if (!_targets.TryGet(targetId, out var nextTarget) || nextTarget is null)
            return (false, $"execution_target_not_found:{targetId}", false, "execution_target_not_found");

        ExecutionBinding bound;
        try
        {
            bound = await nextTarget.BindAsync(cwd, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return (false, $"execution_target_unavailable:{targetId}", false, "execution_target_unavailable");
        }

        if (!_sessions.UpdateTarget(_callerAccess, _callerSession.SessionId, bound.TargetId, bound.Cwd, _now()))
            return (false, "target_update_failed", false, "target_update_failed");

        var payload = JsonSerializer.Serialize(new
        {
            ok = true,
            targetId = bound.TargetId,
            cwd = bound.Cwd,
            shell = bound.Shell,
            targetEpoch = bound.TargetEpoch,
        });
        return (true, payload, false, null);
    }

    private bool IsAuthorizedOwner()
        => _callerSession.ScopeKind == AgentScopeKind.WorkspaceOwner
           && _callerAccess.CallerScopeKind == AgentScopeKind.WorkspaceOwner
           && _callerAccess.IsOwner;
}
