extern alias StorageModule;

using System.Collections.Immutable;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Model;
using BotAgent.Services;
using Microsoft.Data.Sqlite;
using StorageConfiguration = StorageModule::BotAgent.Storage;

namespace BotAgent.Adapters.Persistence;

/// <summary>
/// Registered model-provider configuration planner: primary metadata projection, create/update/delete planning,
/// SSRF-checked endpoint authorization, and fixed/registered credential fact resolution inside a DB transaction.
/// </summary>
internal sealed class RegisteredProviderConfigurationPlanner(
    bool primaryRequiresCredential,
    string modelFallback,
    string baseUrlFallback)
{
    private readonly bool _primaryRequiresCredential = primaryRequiresCredential;
    private readonly string _modelFallback = modelFallback;
    private readonly string _baseUrlFallback = baseUrlFallback;

    internal readonly record struct PrimaryCredentialFacts(
        bool Known, bool Configured, bool KeyUsable, CredentialSource Source);

    internal static IReadOnlyDictionary<string, PrimaryCredentialFacts> ObserveRegisteredCredentialFacts(
        SqliteConnection connection,
        ImmutableArray<StorageConfiguration.SecretMutation> proposedMutations,
        IReadOnlyList<PersistedModelProvider> providers,
        RegisteredConfigurationChanges? registeredEdits = null)
    {
        var facts = new Dictionary<string, PrimaryCredentialFacts>(StringComparer.Ordinal);
        foreach (var mutation in proposedMutations)
        {
            if (mutation.CredentialKey is not { } key || !Enum.IsDefined(mutation.Kind)) continue;
            // Delete 之后引用仍在，但行已经没了：configured=false 正是要报给用户的结论。
            var configured = mutation.Kind != SecretEditKind.Delete
                && !string.IsNullOrWhiteSpace(mutation.NormalizedValue);
            facts[ModelCredentialStore.Name(key)] = new(true, configured,
                configured && IsUsableKeyValue(mutation.NormalizedValue), CredentialSource.Database);
        }
        void ObserveStored(ModelCredentialKey key)
        {
            var name = ModelCredentialStore.Name(key);
            if (facts.ContainsKey(name)) return;
            var stored = ModelCredentialStore.LoadInTransaction(connection, key);
            facts[name] = new(true, !string.IsNullOrWhiteSpace(stored), IsUsableKeyValue(stored), CredentialSource.Database);
        }
        foreach (var provider in providers)
        {
            if (ModelProviderStore.TryGetRegisteredCredentialKey(provider.SecretKeyRef, out var key))
                ObserveStored(key);
        }
        foreach (var edit in registeredEdits?.Providers ?? ImmutableArray<ProviderEdit>.Empty)
        {
            if (edit.Operation != ProviderEditOperation.Delete
                && edit.Changes.Credential.Kind == CredentialBindingEditKind.UseRegisteredModelCredential
                && edit.Changes.Credential.TryGetRegisteredKey(out var key))
                ObserveStored(key);
        }
        return facts;
    }

    internal (ImmutableArray<ModelProviderDefinition> MetadataWrites, ImmutableArray<string> Deletions,
        ImmutableArray<FieldError> Errors, ImmutableDictionary<string, int> FieldModes, bool FieldModesChanged)
        PrepareRegisteredProviders(
        SqliteConnection connection, IReadOnlyList<PersistedModelProvider> prior,
        RegisteredConfigurationChanges? edits, ModelProviderDefinition? primaryProjection, AppSettings current,
        StorageConfiguration.SecretMutation modelMutation, SecretMetadata proposedMain,
        IReadOnlyDictionary<string, PrimaryCredentialFacts> registeredFacts)
    {
        var oldModes = ModelProviderStore.LoadFieldModesInTransaction(connection);
        var modes = oldModes.ToBuilder();
        var final = prior.ToDictionary(provider => provider.Id, Definition, StringComparer.Ordinal);
        if (primaryProjection is not null) final[primaryProjection.Id] = primaryProjection;
        var errors = ImmutableArray.CreateBuilder<FieldError>();
        var deletions = ImmutableArray.CreateBuilder<string>();
        var creations = ImmutableArray.CreateBuilder<ModelProviderDefinition>();
        foreach (var edit in edits?.Providers ?? ImmutableArray<ProviderEdit>.Empty)
        {
            var address = new ConfigurationObjectAddress.Provider(edit.Key);
            if (edit.Operation == ProviderEditOperation.Delete)
            {
                if (!final.ContainsKey(edit.Key.Value))
                    errors.Add(Error(ConfigurationFieldId.RegisteredProviders, "registration_required", address));
                else
                {
                    final.Remove(edit.Key.Value);
                    deletions.Add(edit.Key.Value);
                    modes.Remove(edit.Key.Value);
                }
                continue;
            }
            if (edit.Operation == ProviderEditOperation.Create)
            {
                if (final.ContainsKey(edit.Key.Value))
                {
                    errors.Add(Error(ConfigurationFieldId.RegisteredProviders, "provider_already_registered", address));
                    continue;
                }
                var created = BuildCreatedProvider(connection, registeredFacts, edit, address, errors);
                final[created.Id] = created;
                creations.Add(created);
                continue;
            }
            if (!final.TryGetValue(edit.Key.Value, out var original))
            {
                errors.Add(Error(ConfigurationFieldId.RegisteredProviders, "registration_required", address));
                continue;
            }
            final[original.Id] = ApplyUpdatedProvider(connection, prior, registeredFacts, modes, edit, original, address, errors);
        }
        var facts = ObserveProposedHotSaveProviderFacts(modelMutation, proposedMain, current);
        foreach (var provider in final.Values)
            ValidateFinalProvider(provider, facts, registeredFacts, errors);
        var writes = prior.Where(provider => final.TryGetValue(provider.Id, out var next) && next != Definition(provider))
            .Select(provider => final[provider.Id]).Concat(creations).ToImmutableArray();
        var nextModes = modes.ToImmutable();
        var modeChanged = nextModes.Count != oldModes.Count
            || nextModes.Any(entry => !oldModes.TryGetValue(entry.Key, out var bits) || bits != entry.Value);
        return (writes, deletions.ToImmutable(), errors.Take(32).ToImmutableArray(), nextModes, modeChanged);

        static ModelProviderDefinition Definition(PersistedModelProvider provider)
            => new(provider.Id, provider.Priority, provider.Name, provider.BaseUrl, provider.ModelName,
                provider.SecretKeyRef, provider.IsEnabled, provider.Protocol, provider.Options);
    }

    internal static bool IsAuthorizedModelEndpoint(string endpoint, string currentEndpoint,
        IReadOnlyList<PersistedModelProvider> registeredProviders)
    {
        if (!TryModelEndpoint(endpoint, out var requested)) return false;
        if (TryModelEndpoint(currentEndpoint, out var current)
            && string.Equals(requested.AbsoluteUri, current.AbsoluteUri, StringComparison.Ordinal))
            return true; // No new destination: preserve the existing endpoint's compatibility.
        if (!BotAgent.Services.Net.SafeUrl.TryValidate(endpoint, false, out _, out _)) return false;
        return registeredProviders.Any(provider => TryModelEndpoint(provider.BaseUrl, out var registered)
            && string.Equals(requested.AbsoluteUri, registered.AbsoluteUri, StringComparison.Ordinal));
    }

    internal ModelProviderDefinition? PrimaryProjection(PersistedModelProvider? primary, AppSettings candidate,
        ConfigurationPatch intent, SecretEditKind credentialEdit, SecretMetadata credential)
    {
        if (primary is null) return null; // Legacy keeps its historical unregistered startup state.
        var model = intent.Model?.Model.Kind switch
        {
            EditKind.Clear => _modelFallback,
            EditKind.Set => candidate.Model,
            _ => primary.ModelName,
        };
        var baseUrl = intent.Model?.ModelBaseUrl.Kind switch
        {
            EditKind.Clear => _baseUrlFallback,
            EditKind.Set => candidate.ModelBaseUrl,
            _ => primary.BaseUrl,
        };
        var secretRef = primary.SecretKeyRef;
        if (secretRef is "secret:apiKey" or "env:BOTAGENT_API_KEY")
        {
            secretRef = credentialEdit switch
            {
                SecretEditKind.Replace => "secret:apiKey",
                SecretEditKind.Delete => credential.Source == CredentialSource.Environment
                    ? "env:BOTAGENT_API_KEY" : "secret:apiKey",
                _ => secretRef,
            };
        }
        if (model == primary.ModelName && baseUrl == primary.BaseUrl && secretRef == primary.SecretKeyRef) return null;
        return new(primary.Id, primary.Priority, primary.Name, baseUrl, model, secretRef, primary.IsEnabled,
            primary.Protocol, primary.Options);
    }

    internal static ImmutableArray<FieldError>.Builder ValidateProviderOperations(ConfigurationPatch intent,
        IReadOnlyList<PersistedModelProvider> registered,
        StorageConfiguration.ConfigurationStorageProfile profile)
    {
        var errors = ImmutableArray.CreateBuilder<FieldError>();
        foreach (var edit in intent.Registered?.Providers ?? ImmutableArray<ProviderEdit>.Empty)
        {
            if (edit.Operation == ProviderEditOperation.Update) continue;
            var address = new ConfigurationObjectAddress.Provider(edit.Key);
            if (profile != StorageConfiguration.ConfigurationStorageProfile.Strict)
            {
                errors.Add(Error(ConfigurationFieldId.RegisteredProviders, "adapter_unavailable", address));
                continue;
            }
            var exists = registered.Any(provider => string.Equals(provider.Id, edit.Key.Value, StringComparison.Ordinal));
            if (edit.Key.Value == "primary")
                errors.Add(Error(ConfigurationFieldId.RegisteredProviders, "field_read_only", address));
            else if (edit.Operation == ProviderEditOperation.Create && exists)
                errors.Add(Error(ConfigurationFieldId.RegisteredProviders, "provider_already_registered", address));
            else if (edit.Operation == ProviderEditOperation.Delete && !exists)
                errors.Add(Error(ConfigurationFieldId.RegisteredProviders, "registration_required", address));
        }
        return errors;
    }

    internal static bool IsPrimaryAliasMarker(ProviderEdit provider)
        => provider.Key.Value == "primary" && provider.Changes.NameRaw.Kind == EditKind.Keep
            && provider.Changes.Priority.Kind == EditKind.Keep && provider.Changes.BaseUrl.Kind == EditKind.Keep
            && provider.Changes.ModelName.Kind == EditKind.Keep && provider.Changes.Enabled.Kind == EditKind.Keep
            && provider.Changes.Credential.Kind == CredentialBindingEditKind.KeepExisting
            // 协议/选项与基础字段同级：带协议变更的“别名”不是空标记。
            && provider.Changes.Protocol.Kind == EditKind.Keep && provider.Changes.Options.Kind == EditKind.Keep;

    private static ModelProviderDefinition BuildCreatedProvider(
        SqliteConnection connection,
        IReadOnlyDictionary<string, PrimaryCredentialFacts> registeredFacts,
        ProviderEdit edit,
        ConfigurationObjectAddress.Provider address,
        ImmutableArray<FieldError>.Builder errors)
    {
        var createdChange = edit.Changes;
        // 新建永远以停用落地：启用是另一次显式保存，避免"建好即路由"。
        if (createdChange.Enabled.Kind == EditKind.Set && createdChange.Enabled.TryGetValue(out var wanted) && wanted)
            errors.Add(Error(ConfigurationFieldId.RegisteredProviders, "provider_create_must_be_disabled", address));
        if (!createdChange.NameRaw.TryGetValue(out var createdName) || string.IsNullOrWhiteSpace(createdName))
            errors.Add(Error(ConfigurationFieldId.RegisteredProviders, "provider_metadata_required", address));
        var createdRef = createdChange.Credential.Kind switch
        {
            CredentialBindingEditKind.UsePrimaryModelCredential => ModelProviderStore.PrimaryModelCredentialReference,
            CredentialBindingEditKind.UseRegisteredModelCredential => RegisteredReference(createdChange.Credential),
            CredentialBindingEditKind.Unconfigured => ModelProviderStore.UnconfiguredModelCredentialReference,
            _ => null,
        };
        if (createdRef is null)
            errors.Add(Error(ConfigurationFieldId.RegisteredProviders, "credential_required", address));
        else if (createdRef.StartsWith(ModelProviderStore.RegisteredCredentialPrefix, StringComparison.Ordinal)
            && ModelProviderStore.TryGetRegisteredCredentialKey(createdRef, out var createdKey)
            && !HasProposedRegisteredCredential(connection, registeredFacts, createdRef, createdKey))
            errors.Add(Error(ConfigurationFieldId.RegisteredProviders, "credential_required", address));
        return new(edit.Key.Value,
            createdChange.Priority.TryGetValue(out var createdPriority) ? createdPriority : 0,
            createdName?.Trim() ?? string.Empty,
            Text(createdChange.BaseUrl, string.Empty), Text(createdChange.ModelName, string.Empty),
            createdRef ?? ModelProviderStore.UnconfiguredModelCredentialReference,
            false,
            createdChange.Protocol.TryGetValue(out var createdProtocol) ? createdProtocol : ModelProtocol.OpenAiChat,
            createdChange.Options.TryGetValue(out var createdOptions) ? createdOptions : null);
    }

    private static ModelProviderDefinition ApplyUpdatedProvider(
        SqliteConnection connection,
        IReadOnlyList<PersistedModelProvider> prior,
        IReadOnlyDictionary<string, PrimaryCredentialFacts> registeredFacts,
        ImmutableDictionary<string, int>.Builder modes,
        ProviderEdit edit,
        ModelProviderDefinition original,
        ConfigurationObjectAddress.Provider address,
        ImmutableArray<FieldError>.Builder errors)
    {
        var change = edit.Changes;
        if (edit.Key.Value == "primary" && (change.Priority.Kind != EditKind.Keep || change.Enabled.Kind != EditKind.Keep))
            errors.Add(Error(ConfigurationFieldId.RegisteredProviders, "field_read_only", address));
        var nextRef = change.Credential.Kind switch
        {
            CredentialBindingEditKind.UsePrimaryModelCredential => ModelProviderStore.PrimaryModelCredentialReference,
            CredentialBindingEditKind.Unconfigured => ModelProviderStore.UnconfiguredModelCredentialReference,
            CredentialBindingEditKind.UseRegisteredModelCredential => RegisteredReference(change.Credential),
            _ => original.SecretKeyRef,
        };
        if (nextRef is not null && nextRef.StartsWith(ModelProviderStore.RegisteredCredentialPrefix, StringComparison.Ordinal)
            && ModelProviderStore.TryGetRegisteredCredentialKey(nextRef, out var referenced)
            && !HasProposedRegisteredCredential(connection, registeredFacts, nextRef, referenced))
            errors.Add(Error(ConfigurationFieldId.RegisteredProviders, "credential_required", address));
        var next = original with
        {
            Name = Text(change.NameRaw, original.Name),
            BaseUrl = Text(change.BaseUrl, original.BaseUrl),
            ModelName = Text(change.ModelName, original.ModelName),
            Priority = change.Priority.TryGetValue(out var priority) ? priority : original.Priority,
            IsEnabled = change.Enabled.TryGetValue(out var enabled) ? enabled : original.IsEnabled,
            SecretKeyRef = nextRef ?? original.SecretKeyRef,
            Protocol = change.Protocol.TryGetValue(out var protocol) ? protocol : original.Protocol,
            Options = change.Options.Kind == EditKind.Keep ? original.Options
                : change.Options.TryGetValue(out var options) ? options : null,
        };
        var bits = modes.TryGetValue(original.Id, out var existingBits) ? existingBits : 0;
        if (change.NameRaw.Kind != EditKind.Keep) bits |= 1;
        if (original.Id != "primary" && change.BaseUrl.Kind != EditKind.Keep) bits |= 2;
        if (original.Id != "primary" && change.ModelName.Kind != EditKind.Keep) bits |= 4;
        if (bits != existingBits) modes[original.Id] = bits;
        if (change.BaseUrl.Kind != EditKind.Keep && !IsAuthorizedModelEndpoint(next.BaseUrl, original.BaseUrl, prior))
            errors.Add(Error(ConfigurationFieldId.RegisteredProviders, "endpoint_authorization_required", address));
        return next;
    }

    private void ValidateFinalProvider(
        ModelProviderDefinition provider,
        (PrimaryCredentialFacts Database, PrimaryCredentialFacts LegacyEnvironment, PrimaryCredentialFacts LivePrimary) facts,
        IReadOnlyDictionary<string, PrimaryCredentialFacts> registeredFacts,
        ImmutableArray<FieldError>.Builder errors)
    {
        var address = new ConfigurationObjectAddress.Provider(new ProviderKey(provider.Id));
        if (string.IsNullOrWhiteSpace(provider.BaseUrl) || string.IsNullOrWhiteSpace(provider.ModelName))
            errors.Add(Error(ConfigurationFieldId.RegisteredProviders, "provider_metadata_required", address));
        else if (!TryModelEndpoint(provider.BaseUrl, out _))
            errors.Add(Error(ConfigurationFieldId.RegisteredProviders, "provider_endpoint_invalid", address));
        if (!provider.IsEnabled || provider.Id == "primary" && !_primaryRequiresCredential
            || provider.Protocol == ModelProtocol.Ollama && provider.SecretKeyRef == ModelProviderStore.UnconfiguredModelCredentialReference) return;
        var credential = ResolveBindingFacts(provider.SecretKeyRef, facts, registeredFacts);
        if (!credential.Known || !credential.Configured || !credential.KeyUsable)
            errors.Add(Error(provider.Id == "primary" ? ConfigurationFieldId.AllowedSecretEdits : ConfigurationFieldId.RegisteredProviders,
                credential.Known ? "credential_required" : "credential_facts_unknown",
                provider.Id == "primary" ? new ConfigurationObjectAddress.Secret(WritableSecretSlot.ModelApiKey) : address));
    }

    private static (PrimaryCredentialFacts Database, PrimaryCredentialFacts LegacyEnvironment, PrimaryCredentialFacts LivePrimary)
        ObserveProposedHotSaveProviderFacts(StorageConfiguration.SecretMutation modelMutation,
            SecretMetadata proposedMain, AppSettings current)
    {
        if (modelMutation.Slot != WritableSecretSlot.ModelApiKey || !modelMutation.FactsKnown
            || modelMutation.DatabaseKeyUsable && !modelMutation.DatabaseConfigured
            || !Enum.IsDefined(modelMutation.Kind) || !Enum.IsDefined(proposedMain.Source))
            return default;
        var database = new PrimaryCredentialFacts(true, modelMutation.DatabaseConfigured,
            modelMutation.DatabaseKeyUsable,
            modelMutation.DatabaseConfigured ? CredentialSource.Database : CredentialSource.None);
        var environment = BotConfig.FixedModelEnvironmentKey();
        var main = modelMutation.Kind switch
        {
            SecretEditKind.Replace => database,
            SecretEditKind.Delete => ProjectPrimaryKeyFacts(environment ?? string.Empty, proposedMain.Source),
            _ => ProjectPrimaryKeyFacts(current.ApiKey, proposedMain.Source),
        };
        var legacy = !string.IsNullOrWhiteSpace(environment)
            ? ProjectPrimaryKeyFacts(environment, CredentialSource.Environment) : main;
        return (database, legacy, main);
    }

    private static PrimaryCredentialFacts ResolveBindingFacts(string reference,
        (PrimaryCredentialFacts Database, PrimaryCredentialFacts LegacyEnvironment, PrimaryCredentialFacts LivePrimary) facts,
        IReadOnlyDictionary<string, PrimaryCredentialFacts> registeredFacts)
        => registeredFacts.TryGetValue(reference, out var registered) ? registered
            : ProjectProviderBindingFacts(reference, facts);

    private static PrimaryCredentialFacts ProjectProviderBindingFacts(string reference,
        (PrimaryCredentialFacts Database, PrimaryCredentialFacts LegacyEnvironment, PrimaryCredentialFacts LivePrimary) facts)
        => reference switch
        {
            "secret:apiKey" => facts.Database,
            "env:BOTAGENT_API_KEY" => facts.LegacyEnvironment,
            ModelProviderStore.PrimaryModelCredentialReference => facts.LivePrimary,
            ModelProviderStore.UnconfiguredModelCredentialReference => new(true, false, false, CredentialSource.None),
            _ => default,
        };

    private static bool HasProposedRegisteredCredential(
        SqliteConnection connection,
        IReadOnlyDictionary<string, PrimaryCredentialFacts> registeredFacts,
        string reference,
        ModelCredentialKey key)
        => registeredFacts.TryGetValue(reference, out var fact)
            ? fact.Configured && fact.KeyUsable
            : IsUsableKeyValue(ModelCredentialStore.LoadInTransaction(connection, key));

    private static bool IsUsableKeyValue(string? value)
        => !string.IsNullOrWhiteSpace(value)
            && !value!.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static PrimaryCredentialFacts ProjectPrimaryKeyFacts(string? value, CredentialSource source)
    {
        var configured = !string.IsNullOrWhiteSpace(value);
        var usable = configured && !value!.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        return new(true, configured, usable, configured ? source : CredentialSource.None);
    }

    private static string? RegisteredReference(CredentialBindingEdit credential)
        => credential.TryGetRegisteredKey(out var key)
            ? ModelProviderStore.RegisteredCredentialPrefix + key.Value
            : null;

    private static bool TryModelEndpoint(string endpoint, out Uri uri)
    {
        uri = null!;
        return endpoint.Length <= 2048 && Uri.TryCreate(endpoint, UriKind.Absolute, out uri!)
            && (uri.Scheme is "http" or "https") && uri.UserInfo.Length == 0;
    }

    private static string Text(FieldEdit<string> edit, string original)
        => edit.Kind == EditKind.Clear ? string.Empty : edit.TryGetValue(out var value) ? value.Trim() : original;

    private static FieldError Error(ConfigurationFieldId id, string code, ConfigurationObjectAddress? target = null)
        => new(new(id, target), code);
}
