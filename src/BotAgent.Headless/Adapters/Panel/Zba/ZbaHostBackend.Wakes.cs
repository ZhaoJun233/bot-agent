using System.Collections.Concurrent;
using System.Security.Cryptography;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Scheduler;
using BotAgent.Engine.Agent;
using BotAgent.Panel;

namespace BotAgent.Adapters.Panel.Zba;

internal sealed partial class ZbaHostBackend
{
    private IWakeEndpointRepository? _wakeRepo;
    private IWakeEventDispatcher? _wakeDispatcher;
    private readonly ConcurrentDictionary<string, ZbaWakeEndpointSummary> _wakeCreateReceipts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ZbaWakeDeleteResponse> _wakeDeleteReceipts = new(StringComparer.Ordinal);

    internal void AttachWakes(IWakeEndpointRepository? wakeRepo, IWakeEventDispatcher? wakeDispatcher)
    {
        _wakeRepo = wakeRepo;
        _wakeDispatcher = wakeDispatcher;
    }

    public ValueTask<ZbaWakeListResponse> ListWakesAsync(
        ConfigurationCaller caller, string? targetSessionId, CancellationToken ct = default)
    {
        using var scope = Authorize(caller, ConfigurationAccess.SaveConfiguration);
        ct.ThrowIfCancellationRequested();
        var repo = RequireWakeRepo();
        var sid = string.IsNullOrWhiteSpace(targetSessionId) ? null : targetSessionId.Trim();
        var items = repo.ListAll(sid).Select(ToWakeSummary).ToArray();
        return ValueTask.FromResult(new ZbaWakeListResponse(items));
    }

    public ValueTask<ZbaWakeCreateResponse> CreateWakeAsync(
        ConfigurationCaller caller, ZbaWakeCreateRequest request, string idempotencyKey, CancellationToken ct = default)
    {
        using var scope = Authorize(caller, ConfigurationAccess.SaveConfiguration);
        ct.ThrowIfCancellationRequested();
        var repo = RequireWakeRepo();

        if (_wakeCreateReceipts.TryGetValue(idempotencyKey, out var cachedSummary))
            return ValueTask.FromResult(new ZbaWakeCreateResponse(cachedSummary, string.Empty));

        if (string.IsNullOrWhiteSpace(request.TargetSessionId))
            throw new ZbaBackendException(400, "target_session_required", "目标会话 ID 不能为空。");
        if (string.IsNullOrWhiteSpace(request.DisplayName))
            throw new ZbaBackendException(400, "display_name_required", "Wake 名称不能为空。");
        if (!WakePolicy.TryParseAuthMode(request.AuthMode, out var authMode))
            throw new ZbaBackendException(400, "invalid_wake_auth_mode", "不支持的 Wake 鉴权模式。");
        if (!WakePolicy.AreThrottleParamsValid(request.RateLimitPerMin, request.CoalesceWindowMs, request.MaxBufferEvents))
            throw new ZbaBackendException(400, "invalid_wake_throttle", "限流或防洪缓冲参数超出允许范围。");

        ValidateWakeTargetSession(request.TargetSessionId.Trim(), requireActive: true);

        var endpointId = "wk-" + Guid.NewGuid().ToString("N")[..12];
        var rawSecret = GenerateHighEntropySecret();
        var now = _now();
        var nowUnix = now.ToUnixTimeSeconds();
        var displayName = request.DisplayName.Trim();
        if (displayName.Length > 80) displayName = displayName[..80];

        var created = repo.Create(new WakeEndpointConfig(
            EndpointId: endpointId,
            TargetSessionId: request.TargetSessionId.Trim(),
            DisplayName: displayName,
            SecretRef: WakePolicy.SecretRefFor(endpointId),
            SecretSha256: WakePolicy.ComputeSha256Hex(rawSecret),
            AuthMode: authMode,
            Enabled: false, // Q9: disabled by default on creation
            Throttle: new WakeEndpointThrottle(request.RateLimitPerMin, request.CoalesceWindowMs, request.MaxBufferEvents),
            Stats: new WakeEndpointStats(null, 0, nowUnix, nowUnix)),
            rawSecret,
            now);

        var summary = ToWakeSummary(created);
        _wakeCreateReceipts[idempotencyKey] = summary;
        return ValueTask.FromResult(new ZbaWakeCreateResponse(summary, rawSecret));
    }

    public ValueTask<ZbaWakeEndpointSummary> UpdateWakeAsync(
        ConfigurationCaller caller, string endpointId, ZbaWakeUpdateRequest request, string idempotencyKey, CancellationToken ct = default)
    {
        using var scope = Authorize(caller, ConfigurationAccess.SaveConfiguration);
        ct.ThrowIfCancellationRequested();
        var repo = RequireWakeRepo();
        var existing = repo.GetById(endpointId) ?? throw new ZbaBackendException(404, "wake_not_found", "Wake 端点不存在。");

        WakeAuthMode? nextMode = null;
        if (request.AuthMode is not null)
        {
            if (!WakePolicy.TryParseAuthMode(request.AuthMode, out var parsedMode))
                throw new ZbaBackendException(400, "invalid_wake_auth_mode", "不支持的 Wake 鉴权模式。");
            nextMode = parsedMode;
        }

        WakeEndpointThrottle? nextThrottle = null;
        if (request.RateLimitPerMin is not null || request.CoalesceWindowMs is not null || request.MaxBufferEvents is not null)
        {
            var r = request.RateLimitPerMin ?? existing.Throttle.RateLimitPerMin;
            var c = request.CoalesceWindowMs ?? existing.Throttle.CoalesceWindowMs;
            var b = request.MaxBufferEvents ?? existing.Throttle.MaxBufferEvents;
            if (!WakePolicy.AreThrottleParamsValid(r, c, b))
                throw new ZbaBackendException(400, "invalid_wake_throttle", "限流或防洪缓冲参数超出允许范围。");
            nextThrottle = new WakeEndpointThrottle(r, c, b);
        }

        if (request.Enabled == true)
            ValidateWakeTargetSession(existing.TargetSessionId, requireActive: true);

        var updated = repo.Update(endpointId, request.DisplayName, nextMode, request.Enabled, nextThrottle, _now())
            ?? throw new ZbaBackendException(404, "wake_not_found", "Wake 端点不存在。");
        return ValueTask.FromResult(ToWakeSummary(updated));
    }

    public ValueTask<ZbaWakeDeleteResponse> DeleteWakeAsync(
        ConfigurationCaller caller, string endpointId, string idempotencyKey, CancellationToken ct = default)
    {
        using var scope = Authorize(caller, ConfigurationAccess.SaveConfiguration);
        ct.ThrowIfCancellationRequested();
        var repo = RequireWakeRepo();
        if (_wakeDeleteReceipts.TryGetValue(idempotencyKey, out var cached))
            return ValueTask.FromResult(cached);

        if (!repo.Delete(endpointId))
            throw new ZbaBackendException(404, "wake_not_found", "Wake 端点不存在。");

        var result = new ZbaWakeDeleteResponse(true, endpointId);
        _wakeDeleteReceipts[idempotencyKey] = result;
        return ValueTask.FromResult(result);
    }

    public ValueTask<ZbaWakeRotateSecretResponse> RotateWakeSecretAsync(
        ConfigurationCaller caller, string endpointId, string idempotencyKey, CancellationToken ct = default)
    {
        using var scope = Authorize(caller, ConfigurationAccess.SaveConfiguration);
        ct.ThrowIfCancellationRequested();
        var repo = RequireWakeRepo();
        var rawSecret = GenerateHighEntropySecret();
        var updated = repo.RotateSecret(endpointId, rawSecret, WakePolicy.ComputeSha256Hex(rawSecret), _now())
            ?? throw new ZbaBackendException(404, "wake_not_found", "Wake 端点不存在。");
        return ValueTask.FromResult(new ZbaWakeRotateSecretResponse(ToWakeSummary(updated), rawSecret));
    }

    public ValueTask<(int HttpStatus, string Code, string? BatchId)> TriggerWakeAsync(
        string endpointId, string rawBody, IReadOnlyDictionary<string, string> headers, CancellationToken ct = default)
    {
        if (_wakeDispatcher is null)
            return ValueTask.FromResult((503, "wakes_unavailable", (string?)null));
        return _wakeDispatcher.IngestAsync(endpointId, rawBody, headers, ct);
    }

    private IWakeEndpointRepository RequireWakeRepo()
        => _wakeRepo ?? throw new ZbaBackendException(503, "wakes_unavailable", "Wake 端点存储不可用。");

    private void ValidateWakeTargetSession(string targetSessionId, bool requireActive)
    {
        var sessionRepo = RequireAgentSessionRepo();
        var session = sessionRepo.GetSessionInternal(targetSessionId);
        if (session is null)
            throw new ZbaBackendException(404, "session_not_found", "目标会话不存在。");
        if (session.ScopeKind == AgentScopeKind.Subagent)
            throw new ZbaBackendException(403, "wake_subagent_forbidden", "禁止向子代理绑定 Wake 端点。");
        try
        {
            AgentScopeGuard.EnsureCanAccessSession(WorkspaceOwnerAccess(), session);
        }
        catch (UnauthorizedAccessException)
        {
            throw new ZbaBackendException(403, "scope_not_allowed", "Wake 端点仅允许绑定工作台根会话。");
        }
        if (requireActive && session.Status != AgentSessionStatus.Active)
            throw new ZbaBackendException(409, "session_archived", "目标会话已归档，无法启用或绑定 Wake。");
    }

    private static string GenerateHighEntropySecret()
        => "wk_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    private static ZbaWakeEndpointSummary ToWakeSummary(WakeEndpointConfig ep)
        => new(
            ep.EndpointId,
            ep.TargetSessionId,
            ep.DisplayName,
            WakePolicy.ToDb(ep.AuthMode),
            WakePolicy.MaskSecretPrefix(ep.SecretRef),
            ep.Enabled,
            ep.Throttle.RateLimitPerMin,
            ep.Throttle.CoalesceWindowMs,
            ep.Throttle.MaxBufferEvents,
            ep.Stats.LastTriggeredUnix is { } last ? DateTimeOffset.FromUnixTimeSeconds(last) : null,
            ep.Stats.DroppedEventsTotal,
            DateTimeOffset.FromUnixTimeSeconds(Math.Max(ep.Stats.CreatedUnix, 0)),
            DateTimeOffset.FromUnixTimeSeconds(Math.Max(ep.Stats.UpdatedUnix, 0)));
}
