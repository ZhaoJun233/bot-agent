using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace BotAgent.Headless.Adapters.Execution;

public sealed record PairingIssuance(
    string PairingId,
    string NodeId,
    string RawToken,
    string ServerPinSha256,
    DateTimeOffset ExpiresAtUtc)
{
    public override string ToString() => "PairingIssuance";
}

public sealed record EphemeralCommandGrant(
    string GrantId,
    string NodeId,
    string TargetId,
    long TargetEpoch,
    string DispatchId,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc)
{
    public override string ToString() => "EphemeralCommandGrant";
}

/// <summary>
/// Pure in-memory store for Phase E Server Pin, single-use pairing secrets, and 32-byte per-command
/// ephemeral Bearer tokens. Raw tokens are returned once at mint time and never retained or logged.
/// </summary>
internal sealed class ExecutionNodeTokenStore
{
    private sealed class PairingEntry
    {
        public required string PairingId { get; init; }
        public required string NodeId { get; init; }
        public required byte[] TokenHash { get; init; }
        public required DateTimeOffset ExpiresAtUtc { get; init; }
        public bool Consumed;
    }

    private sealed class GrantEntry
    {
        public required EphemeralCommandGrant Grant { get; init; }
        public required byte[] TokenHash { get; init; }
        public bool Revoked;
    }

    private readonly Func<DateTimeOffset> _now;
    private readonly Func<string, bool> _matchesZbaToken;
    private readonly byte[] _serverPinBytes;
    private readonly Lock _pairingGate = new();
    private readonly List<PairingEntry> _pairings = [];
    private readonly ConcurrentDictionary<string, GrantEntry> _grants = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _dispatchToGrantId = new(StringComparer.Ordinal);

    internal ExecutionNodeTokenStore(
        Func<DateTimeOffset> now,
        Func<string, bool>? matchesZbaToken = null,
        string? configuredServerPin = null)
    {
        _now = now ?? throw new ArgumentNullException(nameof(now));
        _matchesZbaToken = matchesZbaToken ?? (_ => false);
        ServerPinSha256 = DeriveServerPinSha256(configuredServerPin);
        _serverPinBytes = Encoding.UTF8.GetBytes(ServerPinSha256);
    }

    internal string ServerPinSha256 { get; }

    internal static string DeriveServerPinSha256(string? configuredPin)
    {
        if (!string.IsNullOrWhiteSpace(configuredPin))
        {
            var trimmed = configuredPin.Trim();
            if (trimmed.Length == 64 && trimmed.All(Uri.IsHexDigit))
                return trimmed.ToLowerInvariant();
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(trimmed))).ToLowerInvariant();
        }
        Span<byte> random = stackalloc byte[32];
        RandomNumberGenerator.Fill(random);
        return Convert.ToHexString(SHA256.HashData(random)).ToLowerInvariant();
    }

    internal PairingIssuance CreatePairing(string nodeId, int ttlSeconds = 120)
    {
        var clampedTtl = Math.Clamp(ttlSeconds, 10, 900);
        var now = _now().ToUniversalTime();
        var rawToken = MintRandomBase64Url(32);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(rawToken));
        var pairingId = "pair-" + Guid.NewGuid().ToString("N")[..12];
        var expires = now.AddSeconds(clampedTtl);

        lock (_pairingGate)
        {
            PrunePairingsLocked(now);
            _pairings.Add(new PairingEntry
            {
                PairingId = pairingId,
                NodeId = nodeId,
                TokenHash = hash,
                ExpiresAtUtc = expires,
            });
        }

        return new PairingIssuance(pairingId, nodeId, rawToken, ServerPinSha256, expires);
    }

    internal bool TryConsumePairing(string nodeId, string? rawToken, string? presentedServerPin, out string? errorCode)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            errorCode = "pairing_token_invalid_or_expired";
            return false;
        }
        if (_matchesZbaToken(rawToken))
        {
            errorCode = "zba_token_forbidden_on_node";
            return false;
        }

        var pinNormalized = (presentedServerPin ?? string.Empty).Trim().ToLowerInvariant();
        var pinBytes = Encoding.UTF8.GetBytes(pinNormalized);
        if (pinBytes.Length != _serverPinBytes.Length
            || !CryptographicOperations.FixedTimeEquals(pinBytes, _serverPinBytes))
        {
            errorCode = "server_pin_mismatch";
            return false;
        }

        var presentedHash = SHA256.HashData(Encoding.UTF8.GetBytes(rawToken.Trim()));
        var now = _now().ToUniversalTime();
        lock (_pairingGate)
        {
            PrunePairingsLocked(now);
            PairingEntry? matched = null;
            foreach (var entry in _pairings)
            {
                var sameHash = CryptographicOperations.FixedTimeEquals(entry.TokenHash, presentedHash);
                if (sameHash && !entry.Consumed && entry.ExpiresAtUtc >= now
                    && string.Equals(entry.NodeId, nodeId, StringComparison.Ordinal))
                {
                    matched = entry;
                }
            }

            if (matched is null)
            {
                errorCode = "pairing_token_invalid_or_expired";
                return false;
            }

            matched.Consumed = true;
            errorCode = null;
            return true;
        }
    }

    internal int InvalidateAllPairings()
    {
        lock (_pairingGate)
        {
            var count = _pairings.Count;
            _pairings.Clear();
            return count;
        }
    }

    internal int CountActivePairings()
    {
        var now = _now().ToUniversalTime();
        lock (_pairingGate)
        {
            PrunePairingsLocked(now);
            return _pairings.Count(p => !p.Consumed && p.ExpiresAtUtc >= now);
        }
    }

    internal (EphemeralCommandGrant Grant, string RawToken) MintCommandGrant(
        string nodeId, string targetId, long targetEpoch, string dispatchId, TimeSpan ttl)
    {
        var now = _now().ToUniversalTime();
        PruneExpiredGrants(now);

        var clampedTtl = ttl < TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : ttl;
        var rawToken = MintRandomBase64Url(32);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(rawToken));
        var grantId = "egr-" + Guid.NewGuid().ToString("N")[..12];
        var grant = new EphemeralCommandGrant(grantId, nodeId, targetId, targetEpoch, dispatchId, now, now.Add(clampedTtl));
        var entry = new GrantEntry { Grant = grant, TokenHash = hash };
        _grants[grantId] = entry;
        _dispatchToGrantId[dispatchId] = grantId;
        return (grant, rawToken);
    }

    internal bool TryValidateCommandToken(
        string? rawToken,
        Func<string, long, bool> isNodeApiActive,
        out EphemeralCommandGrant? grant,
        out string? errorCode)
    {
        grant = null;
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            errorCode = "ephemeral_token_missing";
            return false;
        }
        var trimmed = rawToken.Trim();
        if (_matchesZbaToken(trimmed))
        {
            errorCode = "zba_token_forbidden_on_node";
            return false;
        }

        var now = _now().ToUniversalTime();
        var presentedHash = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
        GrantEntry? matched = null;
        foreach (var candidate in _grants.Values)
        {
            if (CryptographicOperations.FixedTimeEquals(candidate.TokenHash, presentedHash))
            {
                matched = candidate;
            }
        }

        if (matched is null || Volatile.Read(ref matched.Revoked) || matched.Grant.ExpiresAtUtc < now)
        {
            errorCode = "ephemeral_token_invalid_or_revoked";
            return false;
        }

        if (!isNodeApiActive(matched.Grant.NodeId, matched.Grant.TargetEpoch))
        {
            errorCode = "ephemeral_token_invalid_or_revoked";
            return false;
        }

        grant = matched.Grant;
        errorCode = null;
        return true;
    }

    internal bool RevokeByDispatch(string? dispatchId)
    {
        if (string.IsNullOrWhiteSpace(dispatchId)) return false;
        if (!_dispatchToGrantId.TryRemove(dispatchId, out var grantId)) return false;
        if (_grants.TryRemove(grantId, out var entry))
        {
            Volatile.Write(ref entry.Revoked, true);
            return true;
        }
        return false;
    }

    internal int RevokeByNode(string nodeId)
    {
        var count = 0;
        foreach (var pair in _grants)
        {
            if (string.Equals(pair.Value.Grant.NodeId, nodeId, StringComparison.Ordinal)
                && _grants.TryRemove(pair.Key, out var removed))
            {
                Volatile.Write(ref removed.Revoked, true);
                _dispatchToGrantId.TryRemove(removed.Grant.DispatchId, out _);
                count++;
            }
        }
        return count;
    }

    internal int RevokeByNodeEpoch(string nodeId, long targetEpoch)
    {
        var count = 0;
        foreach (var pair in _grants)
        {
            if (string.Equals(pair.Value.Grant.NodeId, nodeId, StringComparison.Ordinal)
                && pair.Value.Grant.TargetEpoch == targetEpoch
                && _grants.TryRemove(pair.Key, out var removed))
            {
                Volatile.Write(ref removed.Revoked, true);
                _dispatchToGrantId.TryRemove(removed.Grant.DispatchId, out _);
                count++;
            }
        }
        return count;
    }

    internal int RevokeAll()
    {
        var count = 0;
        foreach (var pair in _grants)
        {
            if (_grants.TryRemove(pair.Key, out var removed))
            {
                Volatile.Write(ref removed.Revoked, true);
                count++;
            }
        }
        _dispatchToGrantId.Clear();
        return count;
    }

    internal int CountActiveGrants(string? nodeId = null)
    {
        var now = _now().ToUniversalTime();
        PruneExpiredGrants(now);
        var count = 0;
        foreach (var entry in _grants.Values)
        {
            if (!Volatile.Read(ref entry.Revoked)
                && entry.Grant.ExpiresAtUtc >= now
                && (nodeId is null || string.Equals(entry.Grant.NodeId, nodeId, StringComparison.Ordinal)))
            {
                count++;
            }
        }
        return count;
    }

    private void PrunePairingsLocked(DateTimeOffset now)
    {
        _pairings.RemoveAll(p => p.Consumed && p.ExpiresAtUtc < now.AddMinutes(-5));
        if (_pairings.Count > 128)
        {
            _pairings.RemoveAll(p => p.Consumed || p.ExpiresAtUtc < now);
        }
    }

    private void PruneExpiredGrants(DateTimeOffset now)
    {
        foreach (var pair in _grants)
        {
            if (Volatile.Read(ref pair.Value.Revoked) || pair.Value.Grant.ExpiresAtUtc < now)
            {
                if (_grants.TryRemove(pair.Key, out var removed))
                {
                    _dispatchToGrantId.TryRemove(removed.Grant.DispatchId, out _);
                }
            }
        }
    }

    private static string MintRandomBase64Url(int byteCount)
    {
        var bytes = RandomNumberGenerator.GetBytes(byteCount);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
