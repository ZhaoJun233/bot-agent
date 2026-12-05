using System.Security.Cryptography;
using System.Text;

namespace BotAgent.Domain.Agent;

/// <summary>Authentication modes supported by controlled external wake endpoints (Phase D / Q9).</summary>
public enum WakeAuthMode
{
    Bearer = 0,
    HmacSha256 = 1,
}

public enum WakeBatchState
{
    Buffered = 0,
    Accepted = 1,
    Handled = 2,
    Rejected = 3,
    Dropped = 4,
}

public sealed record WakeEndpointThrottle(
    int RateLimitPerMin,
    int CoalesceWindowMs,
    int MaxBufferEvents);

public sealed record WakeEndpointStats(
    long? LastTriggeredUnix,
    long DroppedEventsTotal,
    long CreatedUnix,
    long UpdatedUnix);

public sealed record WakeEndpointConfig(
    string EndpointId,
    string TargetSessionId,
    string DisplayName,
    string SecretRef,
    string SecretSha256,
    WakeAuthMode AuthMode,
    bool Enabled,
    WakeEndpointThrottle Throttle,
    WakeEndpointStats Stats);

public sealed record WakeBatchRecord(
    string BatchId,
    string EndpointId,
    string TargetSessionId,
    string ContentDigest,
    int EventCount,
    bool FloodCollapsed,
    WakeBatchState State,
    string? WakeupInputId,
    long CreatedUnix,
    long UpdatedUnix);

/// <summary>Bounded quotas, cryptographic hashing/comparison, and safe masking for Wake endpoints (Q9).</summary>
public static class WakePolicy
{
    public const int MinRateLimitPerMin = 1;
    public const int MaxRateLimitPerMin = 120;
    public const int DefaultRateLimitPerMin = 10;

    public const int MinCoalesceWindowMs = 0;
    public const int MaxCoalesceWindowMs = 60000;
    public const int DefaultCoalesceWindowMs = 3000;

    public const int MinBufferEvents = 1;
    public const int MaxBufferEvents = 256;
    public const int DefaultBufferEvents = 32;

    public const int MaxPayloadBytes = 65536;
    public const long HmacReplayWindowSeconds = 300;
    public const int BatchRetentionDays = 7;
    public const int MaxRetainedBatchesPerEndpoint = 500;

    public static string ToDb(WakeAuthMode mode) => mode switch
    {
        WakeAuthMode.Bearer => "bearer",
        WakeAuthMode.HmacSha256 => "hmac_sha256",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "invalid_wake_auth_mode"),
    };

    public static WakeAuthMode ParseAuthMode(string? raw) => (raw ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "bearer" => WakeAuthMode.Bearer,
        "hmac_sha256" => WakeAuthMode.HmacSha256,
        _ => throw new InvalidOperationException("invalid_wake_auth_mode"),
    };

    public static bool TryParseAuthMode(string? raw, out WakeAuthMode mode)
    {
        switch ((raw ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "bearer": mode = WakeAuthMode.Bearer; return true;
            case "hmac_sha256": mode = WakeAuthMode.HmacSha256; return true;
            default: mode = default; return false;
        }
    }

    public static string ToDb(WakeBatchState state) => state switch
    {
        WakeBatchState.Buffered => "buffered",
        WakeBatchState.Accepted => "accepted",
        WakeBatchState.Handled => "handled",
        WakeBatchState.Rejected => "rejected",
        WakeBatchState.Dropped => "dropped",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "invalid_wake_batch_state"),
    };

    public static WakeBatchState ParseBatchState(string raw) => raw switch
    {
        "buffered" => WakeBatchState.Buffered,
        "accepted" => WakeBatchState.Accepted,
        "handled" => WakeBatchState.Handled,
        "rejected" => WakeBatchState.Rejected,
        "dropped" => WakeBatchState.Dropped,
        _ => throw new InvalidOperationException("invalid_wake_batch_state"),
    };

    public static bool IsValidEndpointId(string? endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId) || endpointId.Length is < 3 or > 128) return false;
        foreach (var c in endpointId)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~')) return false;
        }
        return true;
    }

    public static string SecretRefFor(string endpointId) => "wake:" + endpointId;

    public static string MaskSecretPrefix(string secretRefOrId) => "wk_****";

    public static string ComputeSha256Hex(string input)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input ?? string.Empty)));

    public static string ComputeHmacSha256Hex(string secret, string timestamp, string payload)
    {
        var key = Encoding.UTF8.GetBytes(secret ?? string.Empty);
        var message = Encoding.UTF8.GetBytes((timestamp ?? string.Empty) + "." + (payload ?? string.Empty));
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, message));
    }

    public static bool FixedTimeHexEquals(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        var normA = Encoding.UTF8.GetBytes(a.Trim().ToLowerInvariant());
        var normB = Encoding.UTF8.GetBytes(b.Trim().ToLowerInvariant());
        return normA.Length == normB.Length && CryptographicOperations.FixedTimeEquals(normA, normB);
    }

    public static WakeEndpointThrottle NormalizeThrottle(int rateLimitPerMin, int coalesceWindowMs, int maxBufferEvents)
        => new(
            Math.Clamp(rateLimitPerMin, MinRateLimitPerMin, MaxRateLimitPerMin),
            Math.Clamp(coalesceWindowMs, MinCoalesceWindowMs, MaxCoalesceWindowMs),
            Math.Clamp(maxBufferEvents, MinBufferEvents, MaxBufferEvents));

    public static bool AreThrottleParamsValid(int rateLimitPerMin, int coalesceWindowMs, int maxBufferEvents)
        => rateLimitPerMin is >= MinRateLimitPerMin and <= MaxRateLimitPerMin
           && coalesceWindowMs is >= MinCoalesceWindowMs and <= MaxCoalesceWindowMs
           && maxBufferEvents is >= MinBufferEvents and <= MaxBufferEvents;
}
