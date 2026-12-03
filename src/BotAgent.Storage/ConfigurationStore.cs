using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BotAgent.Adapters.Persistence;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Ports;
using BotAgent.Services.Net;
using Microsoft.Data.Sqlite;

namespace BotAgent.Storage;

/// <summary>C3 transaction and recovery module. Host projection participates through a private typed seam.</summary>
public sealed partial class ConfigurationStore : IConfigurationChanges
{
    private const string Revision = ConfigurationContract.Revision;
    private const string LegacyRevision = ConfigurationContract.LegacyRevision;
    private const string AliasCodecRevision = ConfigurationContract.AliasCodecRevision;
    private const long LifetimeSeconds = 86400;
    private const int FutureSeconds = 300;
    private const string ReadFloorSql = "SELECT floor FROM configuration_state WHERE id=1";
    private const string SaveFloorSql = "UPDATE configuration_state SET floor=$floor WHERE id=1";
    private const string SaveVersionSql = "UPDATE configuration_state SET version=$version WHERE id=1";
    private const string PruneReceiptsSql = "DELETE FROM configuration_operations WHERE terminal=1 AND expires_unix<=$floor";
    private const string ReadOperationSql = "SELECT o.receipt,o.fingerprint,g.codec_revision,o.namespace,o.terminal FROM configuration_operations o " +
        "LEFT JOIN configuration_generations g ON g.generation=o.generation " +
        "WHERE o.authority=$a AND o.subject=$s AND o.resource=$r AND o.operation_key=$k";
    private const string InsertOperationSql = "INSERT INTO configuration_operations(authority,subject,resource,operation_key,namespace," +
        "generation,expires_unix,fingerprint,receipt,terminal) VALUES($a,$s,$r,$k,$namespace,$g,$expires,$fp,$receipt,$terminal)";
    private const string UpdateOperationSql = "UPDATE configuration_operations SET receipt=$receipt,terminal=$terminal " +
        "WHERE authority=$a AND subject=$s AND resource=$r AND operation_key=$k";
    private const string ReadGenerationSql = "SELECT hmac_key,codec_revision FROM configuration_generations WHERE generation=$generation";
    private static readonly object ActivationGate = new();
    private static ConfigurationStore? _active;
    private static int _activationInProgress;
    internal static bool RequiresCoordinatedConfigurationWrites
        => Volatile.Read(ref _activationInProgress) != 0 || Volatile.Read(ref _active) is not null;
    private static UTF8Encoding StrictUtf8 => ConfigurationIntentNormalizer.StrictUtf8;
    private static JsonSerializerOptions Codec => ConfigurationIntentNormalizer.Codec;
    private readonly IClock _time;
    private readonly ConfigurationStorageParticipant _participant;
    private readonly ConfigurationGeneration _generation;
    private readonly long _anchorFloor;
    private readonly long _anchorTicks;

    private ConfigurationStore(IClock time, ConfigurationStorageParticipant participant,
        ConfigurationGeneration generation, long floor, long ticks)
    { _time = time; _participant = participant; _generation = generation; _anchorFloor = floor; _anchorTicks = ticks; }

    internal static ConfigurationStore Activate(IClock clock, ConfigurationStorageParticipant participant)
    {
        ArgumentNullException.ThrowIfNull(clock); ArgumentNullException.ThrowIfNull(participant);
        lock (ActivationGate)
        {
            if (_active is not null)
            {
                if (!ReferenceEquals(clock, _active._time) || !ReferenceEquals(participant, _active._participant))
                    throw new InvalidOperationException("configuration_already_activated");
                return _active;
            }
            var generation = new ConfigurationGeneration(Guid.NewGuid());
            var key = RandomNumberGenerator.GetBytes(32);
            var floor = 0L;
            var ticks = clock.TickCount;
            try
            {
                Volatile.Write(ref _activationInProgress, 1);
                AppDatabase.Write(conn =>
                {
                    AppDatabase.EnsureConfigurationModule(conn);
                    floor = Math.Max(ReadLong(conn, ReadFloorSql),
                        clock.Now.ToUnixTimeSeconds());
                    if (floor < 0 || ticks < 0) throw new InvalidOperationException("configuration_clock_invalid");
                    var initialVersion = Version(conn);
                    if (participant.Initialize(conn, floor))
                    {
                        var migratedVersion = new ConfigurationVersion(checked(initialVersion.Value + 1));
                        AppDatabase.Exec(conn, SaveVersionSql, ("$version", migratedVersion.Value));
                        participant.AppendInitializationAudit(conn, initialVersion, migratedVersion);
                    }
                    AppDatabase.Exec(conn, SaveFloorSql, ("$floor", floor));
                    AppDatabase.Exec(conn, PruneReceiptsSql, ("$floor", floor));
                    AppDatabase.Exec(conn, "DELETE FROM configuration_generations WHERE generation NOT IN " +
                        "(SELECT generation FROM configuration_operations)");
                    if (ReadLong(conn, "SELECT COUNT(*) FROM configuration_generations") >= 4097)
                        throw new InvalidOperationException("configuration_generation_capacity");
                    AppDatabase.Exec(conn,
                        "INSERT INTO configuration_generations(generation,hmac_key,codec_revision) VALUES($gen,$key,$codec)",
                        ("$gen", generation.Value.ToString("N")), ("$key", key), ("$codec", AliasCodecRevision));
                });
                return _active = new(clock, participant, generation, floor, ticks);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                Volatile.Write(ref _activationInProgress, 0);
            }
        }
    }

    public ValueTask<ConfigurationReadResult> ReadAsync(ConfigurationCaller caller, ConfigurationReadKind kind,
        CancellationToken ct = default)
    {
        if (!Enum.IsDefined(kind) || !Allowed(caller, kind == ConfigurationReadKind.Overview
                ? ConfigurationAccess.ReadOverview : ConfigurationAccess.ReadEditable))
            return ValueTask.FromResult(EmptyRead(ConfigurationResultCode.Forbidden));
        ct.ThrowIfCancellationRequested();
        try
        {
            using var connection = AppDatabase.Open();
            using var transaction = connection.BeginTransaction(deferred: true);
            var version = Version(connection);
            if (!Allowed(caller, kind == ConfigurationReadKind.Overview
                    ? ConfigurationAccess.ReadOverview : ConfigurationAccess.ReadEditable))
                return ValueTask.FromResult(EmptyRead(ConfigurationResultCode.Forbidden));
            var serverTime = _time.Now.ToUnixTimeSeconds();
            var result = _participant.Read(connection, caller, kind, version, _generation,
                serverTime, LatestApply(connection)) with { Version = version, Generation = _generation,
                    ContractRevision = Revision, ServerUnixSeconds = serverTime };
            transaction.Commit();
            return ValueTask.FromResult(result);
        }
        catch (Exception) { return ValueTask.FromResult(EmptyRead(ConfigurationResultCode.StorageUnavailable)); }
    }

    public ValueTask<ConfigurationSaveResult> SaveAsync(ConfigurationCaller caller, ConfigurationSaveRequest request,
        CancellationToken ct = default)
        => SaveCore(caller, request, ConfigurationStorageProfile.Strict, ct);

    internal ValueTask<ConfigurationSaveResult> SaveLegacyAsync(ConfigurationCaller caller,
        ConfigurationOperationKey key, ConfigurationPatch changes, ImmutableArray<SecretEdit> secrets,
        CancellationToken ct = default)
        => SaveCore(caller, new ConfigurationSaveRequest(Revision, new(0), key, changes, secrets),
            ConfigurationStorageProfile.Legacy, ct);

    internal async ValueTask<LegacySaveOutcome> SaveLegacyWithMoodAsync(ConfigurationCaller caller,
        ConfigurationOperationKey key, ConfigurationPatch changes, ImmutableArray<SecretEdit> secrets,
        FieldEdit<string> mood, CancellationToken ct = default, ConfigurationVersion? expectedVersion = null)
    {
        // 旧面板入口可以带上它读到的版本（#132）：带版本时按 Strict 同口径校验，不带版本时保持原有 last-write-wins
        // 行为、但调用方会在回执里标 legacy_unverified，让「这次保存没有并发保护」这件事可被看见。
        var result = await SaveCore(caller, new(Revision, new(0), key, changes, secrets),
            ConfigurationStorageProfile.Legacy, ct, mood, expectedVersion);
        if (result.Code is not (ConfigurationResultCode.Ok or ConfigurationResultCode.NoChanges))
            return new(result, ImmutableArray<LegacyActionResult>.Empty);
        // This only reads the reservation. The trusted Host separately decides first-request execution.
        var found = await FindLegacyAsync(caller, key, CancellationToken.None);
        return new(result, found.ConfigurationResult.Code == ConfigurationResultCode.Ok
            ? found.LegacyActionResults : ImmutableArray.Create(MoodResult(LegacyActionState.Unknown, "storage_unavailable")));
    }

    internal ValueTask<LegacyFindOutcome> FindLegacyAsync(ConfigurationCaller caller,
        ConfigurationOperationKey key, CancellationToken ct = default)
    {
        var empty = ImmutableArray<LegacyActionResult>.Empty;
        if (!Allowed(caller, ConfigurationAccess.SaveConfiguration))
            return ValueTask.FromResult(new LegacyFindOutcome(new(ConfigurationResultCode.Forbidden, null), empty));
        if (!ValidKey(key))
            return ValueTask.FromResult(new LegacyFindOutcome(new(ConfigurationResultCode.ValidationFailed, null), empty));
        ct.ThrowIfCancellationRequested();
        var result = new LegacyFindOutcome(new(ConfigurationResultCode.StorageUnavailable, null), empty);
        try
        {
            AppDatabase.Write(conn =>
            {
                if (!Allowed(caller, ConfigurationAccess.SaveConfiguration))
                { result = new(new(ConfigurationResultCode.Forbidden, null), empty); return; }
                var code = Govern(conn, key, out _);
                var receipt = ReadReceipt(conn, caller, key, out var fingerprint);
                if (fingerprint is not null) CryptographicOperations.ZeroMemory(fingerprint);
                if (code == ConfigurationResultCode.KeyExpired)
                { result = new(new(code, null), empty); return; }
                if (receipt is null)
                {
                    result = new(new(key.Generation != _generation ? ConfigurationResultCode.KeyGenerationMismatch
                        : code == ConfigurationResultCode.Ok ? ConfigurationResultCode.NotFound : code, null), empty);
                    return;
                }
                if (LegacyReceipt(receipt))
                {
                    result = new(new(ConfigurationResultCode.LegacyNeedsReview, null), empty);
                    return;
                }
                var action = ReadMoodReceipt(conn, caller, key, out var actionFingerprint);
                if (actionFingerprint is not null) CryptographicOperations.ZeroMemory(actionFingerprint);
                result = new(new(ConfigurationResultCode.Ok, receipt), action is null ? empty : ImmutableArray.Create(action));
            });
        }
        catch (Exception) { result = new(new(ConfigurationResultCode.StorageUnavailable, null), empty); }
        return ValueTask.FromResult(result);
    }

    internal LegacyActionResult ApplyLegacyMood(ConfigurationCaller caller, ConfigurationOperationKey key,
        FieldEdit<string> mood, MoodStore instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        if (!Allowed(caller, ConfigurationAccess.SaveConfiguration)) return MoodResult(LegacyActionState.Failed, "forbidden");
        if (!ValidKey(key)) return MoodResult(LegacyActionState.Failed, "validation_failed");
        try { mood = NormalizeMood(mood); }
        catch (ArgumentException) { return MoodResult(LegacyActionState.Failed, "validation_failed"); }
        if (mood.Kind == EditKind.Keep) return MoodResult(LegacyActionState.Failed, "validation_failed");
        var result = MoodResult(LegacyActionState.Unknown, "storage_unavailable");
        var canRun = false;
        try
        {
            AppDatabase.Write(conn =>
            {
                if (!Allowed(caller, ConfigurationAccess.SaveConfiguration))
                { result = MoodResult(LegacyActionState.Failed, "forbidden"); return; }
                var code = Govern(conn, key, out _);
                if (code != ConfigurationResultCode.Ok)
                { result = MoodResult(LegacyActionState.Failed, "operation_unavailable"); return; }
                var configuration = ReadReceipt(conn, caller, key, out var configurationFingerprint);
                try
                {
                    if (configuration is null || configurationFingerprint is null)
                    { result = MoodResult(LegacyActionState.Failed, "operation_unavailable"); return; }
                    var previous = ReadMoodReceipt(conn, caller, key, out var previousFingerprint);
                    var expected = MoodFingerprint(conn, caller, key, mood, configurationFingerprint);
                    try
                    {
                        if (previous is null || previousFingerprint is null || expected is null
                            || !CryptographicOperations.FixedTimeEquals(previousFingerprint, expected))
                        { result = MoodResult(LegacyActionState.Failed, "idempotency_conflict"); return; }
                        result = previous;
                        if (previous.State != LegacyActionState.NotStarted) return;
                        var known = configuration.Decision == ConfigurationDecision.NoChanges
                            ? configuration.CommitState == CommitState.NotCommitted
                            : configuration.CommitState == CommitState.Committed;
                        if (!known) return;
                        result = MoodResult(LegacyActionState.Unknown, "action_unknown");
                        UpdateMoodReceipt(conn, caller, key, result);
                        canRun = true;
                    }
                    finally
                    {
                        if (previousFingerprint is not null) CryptographicOperations.ZeroMemory(previousFingerprint);
                        if (expected is not null) CryptographicOperations.ZeroMemory(expected);
                    }
                }
                finally { if (configurationFingerprint is not null) CryptographicOperations.ZeroMemory(configurationFingerprint); }
            });
        }
        catch (Exception) { return MoodResult(LegacyActionState.Unknown, "storage_unavailable"); }
        if (!canRun) return result;
        // No database writer is held while acquiring MoodStore's existing gate.
        try
        {
            var observed = instance.ApplyLegacyTextObserved(mood.TryGetValue(out var text) ? text : null, _time.Now);
            result = observed.State switch
            {
                MoodStore.MoodTextWriteState.Committed or MoodStore.MoodTextWriteState.Unchanged => MoodResult(LegacyActionState.Applied),
                MoodStore.MoodTextWriteState.Failed or MoodStore.MoodTextWriteState.Rejected => MoodResult(LegacyActionState.Failed, "action_failed"),
                _ => MoodResult(LegacyActionState.Unknown, "action_unknown")
            };
            // Persist actual completion even if request authorization was revoked after the effect.
            AppDatabase.Write(conn => UpdateMoodReceipt(conn, caller, key, result));
            return result;
        }
        catch (Exception) { return MoodResult(LegacyActionState.Unknown, "storage_unavailable"); }
    }

    private static LegacyActionResult MoodResult(LegacyActionState state, string? code = null) => new("mood", state, code);
    private static FieldEdit<string> NormalizeMood(FieldEdit<string> mood)
    {
        if (mood.Kind == EditKind.Keep) return FieldEdit<string>.Keep();
        if (mood.Kind == EditKind.Clear) return FieldEdit<string>.Clear();
        if (mood.Kind != EditKind.Set || !mood.TryGetValue(out var raw) || !MoodStore.TryNormalizeText(raw, out var text))
            throw new ArgumentException("invalid_mood");
        _ = StrictUtf8.GetByteCount(text);
        return FieldEdit<string>.Set(text);
    }
    private static LegacyActionResult? ReadMoodReceipt(SqliteConnection conn, ConfigurationCaller caller,
        ConfigurationOperationKey key, out byte[]? fingerprint)
    {
        var json = ReadOperation(conn, caller, key, true, out fingerprint);
        return json is null ? null : DecodeMoodReceipt(json);
    }
    private static LegacyActionResult DecodeMoodReceipt(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("legacy_action_invalid");
        foreach (var property in root.EnumerateObject())
            if (property.Name is not ("action" or "state" or "errorCode") || !seen.Add(property.Name))
                throw new InvalidDataException("legacy_action_invalid");
        if (seen.Count != 3 || !root.GetProperty("state").TryGetInt32(out var state))
            throw new InvalidDataException("legacy_action_invalid");
        var result = JsonSerializer.Deserialize<LegacyActionResult>(json, Codec);
        if (result is null || result.Action != "mood" || !Enum.IsDefined(result.State) || (int)result.State != state
            || result.ErrorCode != (result.State switch { LegacyActionState.Unknown => "action_unknown",
                LegacyActionState.Failed => "action_failed", _ => null }))
            throw new InvalidDataException("legacy_action_invalid");
        return result;
    }
    private static void UpdateMoodReceipt(SqliteConnection conn, ConfigurationCaller caller,
        ConfigurationOperationKey key, LegacyActionResult result)
        => UpdateOperation(conn, caller, key, JsonSerializer.Serialize(result, Codec),
            result.State is LegacyActionState.Applied or LegacyActionState.Failed, true);
    private static byte[]? MoodFingerprint(SqliteConnection conn, ConfigurationCaller caller,
        ConfigurationOperationKey key, FieldEdit<string> mood, byte[] configurationFingerprint)
    {
        using var command = conn.CreateCommand();
        command.CommandText = ReadGenerationSql;
        command.Parameters.AddWithValue("$generation", key.Generation.Value.ToString("N"));
        using var reader = command.ExecuteReader();
        if (!reader.Read() || !KnownCodec(reader.GetString(1))) return null;
        var secret = (byte[])reader.GetValue(0);
        var payload = JsonSerializer.SerializeToUtf8Bytes(new object?[] { caller.AuthorityId, caller.SubjectId,
            caller.ResourceId, "legacy-mood1/1", EncodeKey(key), Convert.ToHexString(configurationFingerprint),
            (int)mood.Kind, mood.TryGetValue(out var text) ? text : null }, Codec);
        try { return HMACSHA256.HashData(secret, payload); }
        finally { CryptographicOperations.ZeroMemory(secret); CryptographicOperations.ZeroMemory(payload); }
    }

    private ValueTask<ConfigurationSaveResult> SaveCore(ConfigurationCaller caller, ConfigurationSaveRequest request,
        ConfigurationStorageProfile profile, CancellationToken ct, FieldEdit<string> mood = default,
        ConfigurationVersion? expectedLegacyVersion = null)
    {
        if (!Allowed(caller, ConfigurationAccess.SaveConfiguration))
            return ValueTask.FromResult(Rejected(ConfigurationResultCode.Forbidden));
        if (request is null || request.Changes is null || request.Secrets.IsDefault)
            return ValueTask.FromResult(Rejected(ConfigurationResultCode.ValidationFailed));
        if (request.ContractRevision != Revision)
            return ValueTask.FromResult(Rejected(ConfigurationResultCode.UnsupportedContractRevision));
        if (request.Secrets.Any(s => s is null || s.Kind != SecretEditKind.Keep)
            && !Allowed(caller, ConfigurationAccess.EditAllowedSecrets))
            return ValueTask.FromResult(Rejected(ConfigurationResultCode.Forbidden));
        if (!ValidKey(request.Key) || request.ExpectedVersion.Value < 0)
            return ValueTask.FromResult(Rejected(ConfigurationResultCode.ValidationFailed));
        if (ct.IsCancellationRequested) return ValueTask.FromResult(Rejected(ConfigurationResultCode.CancelledBeforeCommit));
        ConfigurationIntentNormalizer.OwnedIntent? owned = null;
        try
        {
            mood = NormalizeMood(mood);
            owned = ConfigurationIntentNormalizer.Own(request);
            var outcome = Rejected(ConfigurationResultCode.StorageUnavailable);
            var callbackComplete = false;
            try
            {
                AppDatabase.RejectNestedWrite();
                _participant.CoordinateWrite(() => AppDatabase.Write(conn =>
                {
                    if (!Allowed(caller, ConfigurationAccess.SaveConfiguration)
                        || (owned.Secrets.Any(s => s.Kind != SecretEditKind.Keep)
                            && !Allowed(caller, ConfigurationAccess.EditAllowedSecrets)))
                        outcome = Rejected(ConfigurationResultCode.Forbidden);
                    else outcome = SaveInTransaction(conn, caller, request, owned, profile, ct, mood, expectedLegacyVersion);
                    callbackComplete = true;
                }));
            }
            catch (Exception)
            {
                outcome = callbackComplete
                    ? outcome with { Code = ConfigurationResultCode.UnknownCommit,
                        Receipt = outcome.Receipt is null ? null : outcome.Receipt with
                            { CommitState = CommitState.Unknown, CommittedVersion = null, ApplyState = ApplyState.Unknown } }
                    : Rejected(ConfigurationResultCode.CommitFailed);
            }
            return ValueTask.FromResult(outcome);
        }
        catch (ConfigurationIntentNormalizer.PacingValueException ex)
        {
            return ValueTask.FromResult(new ConfigurationSaveResult(ConfigurationResultCode.ValidationFailed, false, null,
                default, ImmutableArray.Create(new FieldError(new FieldAddress(ex.Field, null), ex.Code))));
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or ObjectDisposedException or OverflowException)
        { return ValueTask.FromResult(Rejected(ConfigurationResultCode.ValidationFailed)); }
        finally { owned?.Dispose(); }
    }

    private ConfigurationSaveResult SaveInTransaction(SqliteConnection conn, ConfigurationCaller caller,
        ConfigurationSaveRequest request, ConfigurationIntentNormalizer.OwnedIntent owned, ConfigurationStorageProfile profile, CancellationToken ct,
        FieldEdit<string> mood = default, ConfigurationVersion? expectedLegacyVersion = null)
    {
        var version = Version(conn);
        var governance = Govern(conn, request.Key, out var floor);
        byte[]? protectedFingerprint = null;
        var writesStarted = false;
        byte[]? fingerprint = null;
        try
        {
            var record = ReadReceipt(conn, caller, request.Key, out protectedFingerprint);
            if (record is not null && LegacyReceipt(record))
            {
                if (protectedFingerprint is not null) CryptographicOperations.ZeroMemory(protectedFingerprint);
                return Rejected(ConfigurationResultCode.LegacyNeedsReview, version);
            }
            fingerprint = Fingerprint(conn, caller, request, owned, profile, out owned);
            if (record is not null && (fingerprint is null || protectedFingerprint is null
                    || !CryptographicOperations.FixedTimeEquals(fingerprint, protectedFingerprint)))
                return Rejected(ConfigurationResultCode.IdempotencyConflict, version);
            if (governance == ConfigurationResultCode.KeyExpired) return Rejected(governance, version);
            var previousMood = ReadMoodReceipt(conn, caller, request.Key, out var previousMoodFingerprint);
            try
            {
                if (record is not null && (mood.Kind == EditKind.Keep) != (previousMood is null))
                    return Rejected(ConfigurationResultCode.IdempotencyConflict, version);
                if (previousMood is not null)
                {
                    var expected = MoodFingerprint(conn, caller, request.Key, mood, fingerprint!);
                    try
                    {
                        if (expected is null || previousMoodFingerprint is null
                            || !CryptographicOperations.FixedTimeEquals(expected, previousMoodFingerprint))
                            return Rejected(ConfigurationResultCode.IdempotencyConflict, version);
                    }
                    finally { if (expected is not null) CryptographicOperations.ZeroMemory(expected); }
                }
            }
            finally { if (previousMoodFingerprint is not null) CryptographicOperations.ZeroMemory(previousMoodFingerprint); }
            if (record is not null)
                return new(record.Decision == ConfigurationDecision.NoChanges ? ConfigurationResultCode.NoChanges
                    : ConfigurationResultCode.Ok, true, record, version, ImmutableArray<FieldError>.Empty);
            if (request.Key.Generation != _generation)
                return Rejected(ConfigurationResultCode.KeyGenerationMismatch, version);
            if (governance != ConfigurationResultCode.Ok) return Rejected(governance, version);
            if (!HasCapacity(conn, caller, floor, mood.Kind == EditKind.Keep ? 1 : 2))
                return Rejected(ConfigurationResultCode.CapacityExceeded, version);
            if (profile == ConfigurationStorageProfile.Strict && request.ExpectedVersion != version)
                return Rejected(ConfigurationResultCode.VersionConflict, version);
            // #132：旧入口带版本时与 Strict 同口径；不带版本时保持 last-write-wins（回执由面板标 legacy_unverified）。
            if (profile != ConfigurationStorageProfile.Strict && expectedLegacyVersion is { } legacyVersion
                && legacyVersion != version)
                return Rejected(ConfigurationResultCode.VersionConflict, version);
            if (ct.IsCancellationRequested) return Rejected(ConfigurationResultCode.CancelledBeforeCommit, version);
            var mutations = owned.Secrets.Select(s => s.CredentialKey is { } key
                ? new SecretMutation(s.Slot, s.Kind) { CredentialKey = key, NormalizedValue = s.NormalizedValue }
                : s.Slot == WritableSecretSlot.ModelApiKey
                    ? s.Kind == SecretEditKind.Keep ? ConfigurationStorageBridge.ObserveModelApiKey(conn)
                        : ConfigurationStorageBridge.ProjectModelApiKeyMutation(s.Kind, s.NormalizedValue)
                    : new SecretMutation(s.Slot, s.Kind)).ToImmutableArray();
            var proposed = _participant.SecretSources(conn, mutations);
            if (proposed.IsDefault || proposed.Length != 6
                || proposed.Select(s => s.Slot).Distinct().Count() != 6)
                throw new InvalidOperationException("invalid_secret_projection");
            var prepared = _participant.Prepare(conn, owned.Patch, proposed, mutations, profile);
            if (prepared.Errors.IsDefault || prepared.DeviceKeyAssignments.IsDefault || prepared.Errors.Length > 32
                || prepared.FailureCode is not (ConfigurationResultCode.ValidationFailed or ConfigurationResultCode.LegacyNeedsReview))
                throw new InvalidOperationException("invalid_configuration_participant");
            if (prepared.Errors.Length != 0)
                return new(prepared.FailureCode, false, null, version, prepared.Errors);
            var changed = prepared.Changed || SecretsChanged(conn, owned) || ModesChanged(conn, owned);
            if (changed && version.Value == long.MaxValue)
                return Rejected(ConfigurationResultCode.ValidationFailed, version);
            var nextVersion = changed ? new ConfigurationVersion(checked(version.Value + 1)) : version;
            var receipt = new ConfigurationReceipt(request.Key, Revision,
                changed ? ConfigurationDecision.Changed : ConfigurationDecision.NoChanges, version,
                changed ? nextVersion : null, changed ? CommitState.Committed : CommitState.NotCommitted,
                ApplyState.NotStarted, ImmutableArray<ApplyStepReport>.Empty,
                changed ? prepared.DeviceKeyAssignments : ImmutableArray<DeviceKeyAssignment>.Empty);
            if (!ReceiptFits(receipt)) return Rejected(ConfigurationResultCode.CapacityExceeded, version);
            if (ct.IsCancellationRequested) return Rejected(ConfigurationResultCode.CancelledBeforeCommit, version);
            writesStarted = true;
            if (changed)
            {
                prepared.Persist(conn);
                PersistSecrets(conn, owned, floor);
                PersistModes(conn, owned);
                AppDatabase.Exec(conn, SaveVersionSql, ("$version", nextVersion.Value));
            }
            _participant.AppendAudit(conn, receipt, owned.Fields);
            InsertReceipt(conn, caller, receipt, fingerprint!);
            if (mood.Kind != EditKind.Keep)
            {
                var moodFingerprint = MoodFingerprint(conn, caller, request.Key, mood, fingerprint!)
                    ?? throw new ReceiptCodecException();
                try { InsertOperation(conn, caller, request.Key, JsonSerializer.Serialize(
                    new LegacyActionResult("mood", LegacyActionState.NotStarted, null), Codec), moodFingerprint, false, true); }
                finally { CryptographicOperations.ZeroMemory(moodFingerprint); }
            }
            return new(changed ? ConfigurationResultCode.Ok : ConfigurationResultCode.NoChanges,
                false, receipt, nextVersion, ImmutableArray<FieldError>.Empty);
        }
        catch (ConfigurationIntentNormalizer.AliasIntentException ex)
        {
            return new(ConfigurationResultCode.ValidationFailed, false, null, version,
                ImmutableArray.Create(new FieldError(new FieldAddress(ex.Field, null), ex.Code)));
        }
        // Before user writes a codec rejection may persist governance only; afterwards it must abort the TX.
        catch (ReceiptCodecException) when (!writesStarted) { return Rejected(ConfigurationResultCode.StorageUnavailable, version); }
        finally
        {
            if (fingerprint is not null) CryptographicOperations.ZeroMemory(fingerprint);
            if (protectedFingerprint is not null) CryptographicOperations.ZeroMemory(protectedFingerprint);
        }
    }

    public ValueTask<ConfigurationFindResult> FindAsync(ConfigurationCaller caller, ConfigurationOperationKey key,
        CancellationToken ct = default)
    {
        if (!Allowed(caller, ConfigurationAccess.SaveConfiguration))
            return ValueTask.FromResult(new ConfigurationFindResult(ConfigurationResultCode.Forbidden, null));
        if (!ValidKey(key)) return ValueTask.FromResult(new ConfigurationFindResult(ConfigurationResultCode.ValidationFailed, null));
        ct.ThrowIfCancellationRequested();
        var result = new ConfigurationFindResult(ConfigurationResultCode.StorageUnavailable, null);
        try
        {
            AppDatabase.Write(conn =>
            {
                if (!Allowed(caller, ConfigurationAccess.SaveConfiguration))
                { result = new(ConfigurationResultCode.Forbidden, null); return; }
                var code = Govern(conn, key, out _);
                var record = ReadReceipt(conn, caller, key, out var fingerprint);
                if (fingerprint is not null) CryptographicOperations.ZeroMemory(fingerprint);
                if (code == ConfigurationResultCode.KeyExpired) result = new(code, null);
                else if (record is not null && LegacyReceipt(record)) result = new(ConfigurationResultCode.LegacyNeedsReview, null);
                else if (record is not null) result = new(ConfigurationResultCode.Ok, record);
                else if (key.Generation != _generation) result = new(ConfigurationResultCode.KeyGenerationMismatch, null);
                else result = new(code == ConfigurationResultCode.Ok ? ConfigurationResultCode.NotFound : code, null);
            });
        }
        catch (Exception) { result = new(ConfigurationResultCode.StorageUnavailable, null); }
        return ValueTask.FromResult(result);
    }

    /// <summary>Persist an uncertain stage claim before executing any effect; an existing claim is never rerun.</summary>
    internal (bool CanRun, ConfigurationFindResult Result) TryStartApplyStep(ConfigurationCaller caller,
        ConfigurationOperationKey key, ApplyStep step)
    {
        if (!ValidKey(key) || !Enum.IsDefined(step))
            return (false, new(ConfigurationResultCode.ValidationFailed, null));
        if (!Allowed(caller, ConfigurationAccess.SaveConfiguration))
            return (false, new(ConfigurationResultCode.Forbidden, null));
        var result = new ConfigurationFindResult(ConfigurationResultCode.StorageUnavailable, null);
        var canRun = false;
        try
        {
            AppDatabase.Write(conn =>
            {
                if (!Allowed(caller, ConfigurationAccess.SaveConfiguration))
                { result = new(ConfigurationResultCode.Forbidden, null); return; }
                var receipt = ReadReceipt(conn, caller, key, out var fingerprint);
                if (fingerprint is not null) CryptographicOperations.ZeroMemory(fingerprint);
                if (receipt is null) { result = new(ConfigurationResultCode.NotFound, null); return; }
                if (LegacyReceipt(receipt)) { result = new(ConfigurationResultCode.LegacyNeedsReview, null); return; }
                if (receipt.Decision != ConfigurationDecision.Changed || receipt.CommitState != CommitState.Committed)
                { result = new(ConfigurationResultCode.ValidationFailed, receipt); return; }
                var previous = receipt.Steps.SingleOrDefault(r => r.Step == step);
                if (previous is { State: not ApplyState.NotStarted })
                { result = new(ConfigurationResultCode.Ok, receipt); return; }
                var current = receipt.CommittedVersion == Version(conn);
                var report = new ApplyStepReport(step, current ? ApplyState.Unknown : ApplyState.Failed,
                    current ? "apply_unknown" : "configuration_superseded");
                var reports = receipt.Steps.Where(r => r.Step != step).Append(report).OrderBy(r => r.Step).ToImmutableArray();
                var updated = receipt with { Steps = reports, ApplyState = AggregateApply(reports) };
                PersistApplyReceipt(conn, caller, key, updated);
                result = new(ConfigurationResultCode.Ok, updated);
                canRun = current;
            });
            return (canRun, result);
        }
        catch { return (false, new(ConfigurationResultCode.StorageUnavailable, null)); }
    }

    /// <summary>Record actual post-commit stages; this never runs a stage or repeats configuration writes.</summary>
    internal ConfigurationFindResult RecordApply(ConfigurationCaller caller, ConfigurationOperationKey key,
        ImmutableArray<ApplyStepReport> reports)
    {
        var allowedErrors = new HashSet<string>(new[] { "apply_failed", "restart_required", "apply_unknown",
            "storage_unavailable", "projection_unavailable", "configuration_superseded", "model_projection_rebuild_failed" }, StringComparer.Ordinal);
        if (!ValidKey(key) || reports.IsDefault || reports.Length > 8
            || reports.Any(r => r is null || !Enum.IsDefined(r.Step) || !Enum.IsDefined(r.State)
                || (r.ErrorCode is not null && !allowedErrors.Contains(r.ErrorCode)))
            || reports.Select(r => r.Step).Distinct().Count() != reports.Length)
            return new(ConfigurationResultCode.ValidationFailed, null);
        var result = new ConfigurationFindResult(ConfigurationResultCode.StorageUnavailable, null);
        try
        {
            AppDatabase.Write(conn =>
            {
                var receipt = ReadReceipt(conn, caller, key, out var fingerprint);
                if (fingerprint is not null) CryptographicOperations.ZeroMemory(fingerprint);
                if (receipt is null) { result = new(ConfigurationResultCode.NotFound, null); return; }
                if (LegacyReceipt(receipt)) { result = new(ConfigurationResultCode.LegacyNeedsReview, null); return; }
                if (receipt.Decision != ConfigurationDecision.Changed || receipt.CommitState != CommitState.Committed)
                { result = new(ConfigurationResultCode.ValidationFailed, receipt); return; }
                if (reports.Any(report => report.State == ApplyState.NotStarted && receipt.Steps.Any(previous =>
                    previous.Step == report.Step && previous.State != ApplyState.NotStarted)))
                { result = new(ConfigurationResultCode.ValidationFailed, receipt); return; }
                var combined = receipt.Steps.Concat(reports).GroupBy(r => r.Step).Select(g => g.Last())
                    .OrderBy(r => r.Step).ToImmutableArray();
                var state = AggregateApply(combined);
                var updated = receipt with { Steps = combined, ApplyState = state };
                PersistApplyReceipt(conn, caller, key, updated);
                result = new(ConfigurationResultCode.Ok, updated);
            });
        }
        catch (Exception) { result = new(ConfigurationResultCode.StorageUnavailable, null); }
        return result;
    }

    private static void PersistApplyReceipt(SqliteConnection connection, ConfigurationCaller caller,
        ConfigurationOperationKey key, ConfigurationReceipt receipt)
    {
        // An aggregate failure/restart does not finish other pending stages.
        var terminal = receipt.Steps.Length == 8 && receipt.Steps.All(r =>
            r.State is ApplyState.Applied or ApplyState.Failed or ApplyState.RestartRequired);
        UpdateOperation(connection, caller, key, JsonSerializer.Serialize(receipt, Codec), terminal, false);
    }

    private static ApplyState AggregateApply(ImmutableArray<ApplyStepReport> steps)
    {
        if (steps.Any(s => s.State == ApplyState.Unknown)) return ApplyState.Unknown;
        if (steps.Any(s => s.State == ApplyState.Failed)) return ApplyState.Failed;
        if (steps.Any(s => s.State == ApplyState.RestartRequired)) return ApplyState.RestartRequired;
        if (steps.Length == 8 && steps.All(s => s.State == ApplyState.Applied)) return ApplyState.Applied;
        return steps.Any(s => s.State is ApplyState.Applied or ApplyState.PartiallyApplied)
            ? ApplyState.PartiallyApplied : ApplyState.NotStarted;
    }

    private ConfigurationResultCode Govern(SqliteConnection conn, ConfigurationOperationKey key, out long floor)
    {
        floor = ReadLong(conn, ReadFloorSql);
        var now = _time.Now.ToUnixTimeSeconds();
        var ticks = _time.TickCount;
        var regression = ticks < _anchorTicks;
        try
        {
            if (!regression) floor = Math.Max(floor, checked(_anchorFloor + checked(ticks - _anchorTicks) / 1000));
            floor = Math.Max(floor, now);
            AppDatabase.Exec(conn, SaveFloorSql, ("$floor", floor));
            if (floor >= checked(key.IssuedUnixSeconds + LifetimeSeconds)) return ConfigurationResultCode.KeyExpired;
            if (regression || checked(floor - now) > FutureSeconds) return ConfigurationResultCode.ClockRegression;
            if (key.IssuedUnixSeconds > checked(floor + FutureSeconds)) return ConfigurationResultCode.ValidationFailed;
            return ConfigurationResultCode.Ok;
        }
        catch (OverflowException) { return ConfigurationResultCode.ClockRegression; }
    }

    private bool Allowed(ConfigurationCaller? caller, ConfigurationAccess access)
    {
        if (caller is null || caller.ResourceId != "bot" || string.IsNullOrWhiteSpace(caller.AuthorityId)
            || string.IsNullOrWhiteSpace(caller.SubjectId) || (caller.Access & access) != access) return false;
        try { return _participant.Reauthorize(caller, access); }
        catch (Exception) { return false; }
    }
    private static bool ValidKey(ConfigurationOperationKey key)
        => key.Generation.Value != Guid.Empty && key.Nonce != Guid.Empty && key.IssuedUnixSeconds >= 0
            && key.IssuedUnixSeconds <= long.MaxValue - LifetimeSeconds;
    internal static ConfigurationVersion Version(SqliteConnection conn)
        => new(ReadLong(conn, "SELECT version FROM configuration_state WHERE id=1"));
    private static long ReadLong(SqliteConnection conn, string sql)
    { using var command = conn.CreateCommand(); command.CommandText = sql; return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture); }
    private static string EncodeKey(ConfigurationOperationKey key)
        => $"cfg1:{key.Generation.Value:N}:{key.IssuedUnixSeconds.ToString(CultureInfo.InvariantCulture)}:{key.Nonce:N}";
    private static ConfigurationSaveResult Rejected(ConfigurationResultCode code, ConfigurationVersion version = default)
        => new(code, false, null, version, ImmutableArray<FieldError>.Empty);
    private ConfigurationReadResult EmptyRead(ConfigurationResultCode code)
        => new(code, default, default, Revision, 0, null,
            ImmutableArray<SecretMetadata>.Empty, ImmutableArray<FieldDescriptor>.Empty, ApplyState.Unknown);

    private static ConfigurationReceipt? ReadReceipt(SqliteConnection conn, ConfigurationCaller caller,
        ConfigurationOperationKey key, out byte[]? fingerprint)
    {
        var json = ReadOperation(conn, caller, key, false, out fingerprint);
        return json is null ? null : JsonSerializer.Deserialize<ConfigurationReceipt>(json, Codec)
            ?? throw new InvalidDataException("configuration_receipt_invalid");
    }
    private static string? ReadOperation(SqliteConnection conn, ConfigurationCaller caller,
        ConfigurationOperationKey key, bool mood, out byte[]? fingerprint)
    {
        using var command = conn.CreateCommand();
        command.CommandText = ReadOperationSql;
        Scope(command, caller, key, mood);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) { fingerprint = null; return null; }
        if (reader.IsDBNull(2) || !KnownCodec(reader.GetString(2))) throw new ReceiptCodecException();
        if (reader.GetString(3) != (mood ? "legacy-mood1" : "cfg1")) throw new ReceiptCodecException();
        var json = reader.GetString(0);
        if (mood && (DecodeMoodReceipt(json).State is LegacyActionState.Applied or LegacyActionState.Failed)
            != (reader.GetInt32(4) == 1)) throw new InvalidDataException("legacy_action_invalid");
        fingerprint = ((byte[])reader["fingerprint"]).ToArray();
        return json;
    }
    private static void Scope(SqliteCommand command, ConfigurationCaller caller, ConfigurationOperationKey key, bool mood = false)
    {
        command.Parameters.AddWithValue("$a", caller.AuthorityId);
        command.Parameters.AddWithValue("$s", caller.SubjectId);
        command.Parameters.AddWithValue("$r", caller.ResourceId);
        command.Parameters.AddWithValue("$k", mood ? "mood1:" + EncodeKey(key)[5..] : EncodeKey(key));
    }
    private static void InsertReceipt(SqliteConnection conn, ConfigurationCaller caller,
        ConfigurationReceipt receipt, byte[] fingerprint)
        => InsertOperation(conn, caller, receipt.Key, JsonSerializer.Serialize(receipt, Codec), fingerprint,
            receipt.Decision == ConfigurationDecision.NoChanges, false);
    private static void InsertOperation(SqliteConnection conn, ConfigurationCaller caller, ConfigurationOperationKey key,
        string json, byte[] fingerprint, bool terminal, bool mood)
    {
        using var command = conn.CreateCommand();
        command.CommandText = InsertOperationSql;
        Scope(command, caller, key, mood);
        command.Parameters.AddWithValue("$namespace", mood ? "legacy-mood1" : "cfg1");
        command.Parameters.AddWithValue("$g", key.Generation.Value.ToString("N"));
        command.Parameters.AddWithValue("$expires", checked(key.IssuedUnixSeconds + LifetimeSeconds));
        command.Parameters.AddWithValue("$fp", fingerprint);
        command.Parameters.AddWithValue("$receipt", json);
        command.Parameters.AddWithValue("$terminal", terminal ? 1 : 0);
        command.ExecuteNonQuery();
    }
    private static void UpdateOperation(SqliteConnection conn, ConfigurationCaller caller, ConfigurationOperationKey key,
        string json, bool terminal, bool mood)
    {
        using var command = conn.CreateCommand();
        command.CommandText = UpdateOperationSql;
        Scope(command, caller, key, mood);
        command.Parameters.AddWithValue("$receipt", json);
        command.Parameters.AddWithValue("$terminal", terminal ? 1 : 0);
        if (command.ExecuteNonQuery() != 1) throw new InvalidDataException("configuration_receipt_missing");
    }
    private static bool HasCapacity(SqliteConnection conn, ConfigurationCaller caller, long floor, int required = 1)
    {
        AppDatabase.Exec(conn, PruneReceiptsSql, ("$floor", floor));
        using var command = conn.CreateCommand();
        command.CommandText = "SELECT COUNT(*),COALESCE(SUM(authority=$a AND subject=$s AND resource=$r),0) FROM configuration_operations";
        command.Parameters.AddWithValue("$a", caller.AuthorityId); command.Parameters.AddWithValue("$s", caller.SubjectId);
        command.Parameters.AddWithValue("$r", caller.ResourceId);
        using var reader = command.ExecuteReader();
        return reader.Read() && reader.GetInt64(0) <= 4096 - required && reader.GetInt64(1) <= 256 - required;
    }
    private static bool ReceiptFits(ConfigurationReceipt receipt)
    {
        if (receipt.DeviceKeyAssignments.Length > 128 || receipt.DeviceKeyAssignments.Any(a => a.Key.Value == Guid.Empty || a.InputOrdinal < 0)
            || receipt.DeviceKeyAssignments.Select(a => a.InputOrdinal).Distinct().Count() != receipt.DeviceKeyAssignments.Length
            || receipt.DeviceKeyAssignments.Select(a => a.Key).Distinct().Count() != receipt.DeviceKeyAssignments.Length) return false;
        var worst = receipt with { ApplyState = ApplyState.PartiallyApplied,
            Steps = Enum.GetValues<ApplyStep>().Select(step => new ApplyStepReport(step, ApplyState.PartiallyApplied,
                new string('x', 64))).ToImmutableArray() };
        return JsonSerializer.SerializeToUtf8Bytes(worst, Codec).Length <= 8192;
    }
    private static ApplyState LatestApply(SqliteConnection conn)
    {
        using var command = conn.CreateCommand();
        command.CommandText = "SELECT receipt FROM configuration_operations WHERE namespace='cfg1' AND json_extract(receipt,'$.decision')=0 " +
            "ORDER BY rowid DESC LIMIT 1";
        var json = command.ExecuteScalar() as string;
        return json is null ? ApplyState.NotStarted
            : JsonSerializer.Deserialize<ConfigurationReceipt>(json, Codec)?.ApplyState ?? ApplyState.Unknown;
    }
    private static bool SecretsChanged(SqliteConnection conn, ConfigurationIntentNormalizer.OwnedIntent owned)
    {
        foreach (var secret in owned.Secrets.Where(s => s.Kind != SecretEditKind.Keep))
        {
            var current = secret.CredentialKey is { } key
                ? ModelCredentialStore.LoadInTransaction(conn, key)
                : SecretsStore.LoadInTransaction(conn, secret.Slot);
            if (!string.Equals(current, secret.NormalizedValue, StringComparison.Ordinal))
                return true;
            if (secret.Slot == WritableSecretSlot.FeishuVerificationToken)
            {
                var expected = secret.Kind == SecretEditKind.Delete ? "deleted" : "initialized";
                if (!string.Equals(AppDatabase.GetMetaInTransaction(conn, "verification_token_initialized"), expected, StringComparison.Ordinal)) return true;
            }
        }
        return false;
    }
    private static void PersistSecrets(SqliteConnection conn, ConfigurationIntentNormalizer.OwnedIntent owned, long now)
    {
        foreach (var edit in owned.Secrets)
        {
            if (edit.Kind == SecretEditKind.Keep) continue;
            if (edit.CredentialKey is { } key) ModelCredentialStore.SaveInTransaction(conn, key, edit.NormalizedValue, now);
            else SecretsStore.SaveInTransaction(conn, edit.Slot, edit.NormalizedValue, now);
        }
    }
    private static byte[]? Fingerprint(SqliteConnection conn, ConfigurationCaller caller,
        ConfigurationSaveRequest request, ConfigurationIntentNormalizer.OwnedIntent owned,
        ConfigurationStorageProfile profile, out ConfigurationIntentNormalizer.OwnedIntent effective)
    {
        effective = owned;
        using var command = conn.CreateCommand();
        command.CommandText = ReadGenerationSql;
        command.Parameters.AddWithValue("$generation", request.Key.Generation.Value.ToString("N"));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        if (!KnownCodec(reader.GetString(1))) throw new ReceiptCodecException();
        var hmac = (byte[])reader.GetValue(0);
        byte[]? payload = null;
        using var buffer = new MemoryStream();
        try
        {
            // Interpretation belongs to the receipt's generation, never the current process default.
            if (profile == ConfigurationStorageProfile.Strict && reader.GetString(1) == AliasCodecRevision)
                effective = ConfigurationIntentNormalizer.CanonicalizePrimaryAliases(owned);
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartArray();
                writer.WriteStringValue(caller.AuthorityId); writer.WriteStringValue(caller.SubjectId);
                writer.WriteStringValue(caller.ResourceId); writer.WriteStringValue("cfg1");
                writer.WriteStringValue(request.ContractRevision);
                // Keep the original strict encoding stable for retained receipts.
                if (profile == ConfigurationStorageProfile.Strict) writer.WriteNumberValue(request.ExpectedVersion.Value);
                else
                {
                    writer.WriteStringValue("Legacy");
                    writer.WriteStringValue("NoExpectedVersion");
                }
                JsonSerializer.Serialize(writer, effective.FingerprintPatch ?? effective.Patch, Codec);
                foreach (var secret in owned.Secrets)
                {
                    // 已登记凭据没有槽位，写成名字，否则两条同名不同内容的凭据会撞成同一个指纹。
                    if (secret.CredentialKey is { } key) writer.WriteStringValue(ModelCredentialStore.Name(key));
                    else writer.WriteNumberValue((int)secret.Slot);
                    writer.WriteNumberValue((int)secret.Kind); writer.WriteStringValue(secret.NormalizedValue);
                }
                writer.WriteEndArray();
            }
            payload = buffer.ToArray();
            return HMACSHA256.HashData(hmac, payload);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(hmac);
            if (payload is not null) CryptographicOperations.ZeroMemory(payload);
            if (buffer.TryGetBuffer(out var contents)) CryptographicOperations.ZeroMemory(contents.AsSpan());
        }
    }

    private static bool KnownCodec(string revision) => revision is Revision or LegacyRevision or AliasCodecRevision;
    private static bool LegacyReceipt(ConfigurationReceipt receipt)
        => string.Equals(receipt.ContractRevision, LegacyRevision, StringComparison.Ordinal);
    private sealed class ReceiptCodecException : Exception;

    internal static PolicyTarget FreezeTarget(PolicyTarget target) => ConfigurationIntentNormalizer.FreezeTarget(target);
    internal static string TargetOrder(PolicyTarget target) => ConfigurationIntentNormalizer.TargetOrder(target);
    internal static PlatformPolicyConfiguration FreezePolicy(PlatformPolicyConfiguration policy)
        => ConfigurationIntentNormalizer.FreezePolicy(policy);

    private static bool ModesChanged(SqliteConnection conn, ConfigurationIntentNormalizer.OwnedIntent owned)
    {
        foreach (var (field, mode) in owned.Modes)
        {
            var current = ConfigurationStorageBridge.ReadFieldState(conn, field, legacyPropertyPresent: false);
            if (!current.Tracked || current.UserMode != mode) return true;
        }
        return false;
    }

    private static void PersistModes(SqliteConnection conn, ConfigurationIntentNormalizer.OwnedIntent owned)
        => PersistModes(conn, owned.Modes);

    private static void PersistModes(SqliteConnection conn, IEnumerable<(ConfigurationFieldId Field, UserValueKind Mode)> modes)
    {
        foreach (var (field, mode) in modes)
            AppDatabase.Exec(conn, "INSERT INTO configuration_field_modes(field_id,user_mode) VALUES($field,$mode) " +
                "ON CONFLICT(field_id) DO UPDATE SET user_mode=excluded.user_mode", ("$field", (int)field), ("$mode", (int)mode));
    }
}
