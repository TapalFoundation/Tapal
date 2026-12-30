// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;
using System.Text.Json.Serialization;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

// App-owned input data for the shared recovery participant. These copied
// claims carry no live account, Save, restore, provider or writer authority.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SettingsIdentityUnfinishedWorkPayload(
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] SettingsIdentityUnfinishedInput CurrentInput,
    [property: JsonRequired] SettingsIdentitySubmittedSave? PriorSave);

// Preserve spelling, whitespace, HTML and invalid/null raw input. Only the
// original explicit Save owner may trim the signature and parse aliases.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SettingsIdentityUnfinishedInput(
    [property: JsonRequired] string? SettingsSection,
    [property: JsonRequired] SettingsIdentitySelectedAccount? SelectedAccount,
    [property: JsonRequired] string? SignatureHtml,
    [property: JsonRequired] string? Aliases,
    [property: JsonRequired] SettingsIdentityConfigurationObservation OriginalConfiguration)
{
    // Missing in schema1; absence remains unproven input, not empty defaults.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RecipientIdentityId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AutomaticCc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AutomaticBcc { get; init; }
}

// Original AccountNodeViewModel non-secret display claims only. A copied
// unverified incarnation, unified view or local archive supplies no authority.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SettingsIdentitySelectedAccount(
    [property: JsonRequired] string AccountId,
    [property: JsonRequired] string? AccountIncarnationId,
    [property: JsonRequired] string Name,
    [property: JsonRequired] string Provider,
    [property: JsonRequired] string Address,
    [property: JsonRequired] bool IsUnified,
    [property: JsonRequired] bool IsLocalArchive);

internal enum SettingsIdentityConfigurationObservationKind
{
    Unobserved = 0,
    ConfigurationFound = 1,
    ConfigurationMissing = 2,
    HeldForReview = 3
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SettingsIdentityConfigurationObservation(
    [property: JsonRequired] SettingsIdentityConfigurationObservationKind Kind,
    [property: JsonRequired] SettingsIdentityConfigurationSnapshot? Configuration);

// Exact non-secret subset of an actual configured account. Identity/alias
// order and null collections remain distinct; every list is copied privately.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SettingsIdentityConfigurationSnapshot(
    [property: JsonRequired] string AccountId,
    [property: JsonRequired] string? AccountIncarnationId,
    [property: JsonRequired] string ProviderProfileId,
    [property: JsonRequired] string DisplayName,
    [property: JsonRequired] string EmailAddress,
    [property: JsonRequired] IReadOnlyList<MailIdentity>? Identities,
    [property: JsonRequired] IReadOnlyList<string>? Aliases)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DocumentRevision { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<MailIdentityRecipientDefaults>? RecipientDefaults { get; init; }
}

internal enum SettingsIdentitySaveObservationKind
{
    NotInvoked = 0,
    OutcomeUnknown = 1,
    RefusedBeforeMutation = 2,
    AccountMissingReturned = 3,
    ConfigurationReturned = 4
}

// An earlier submitted input remains separate from CurrentInput. Requested
// overrides are the original Save ingress before its store's NormalizeAliases.
// ConfigurationReturned records only the actual UpdateAsync return. It is not
// a durable operation receipt; matching fresh values never authorize retry.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SettingsIdentitySubmittedSave(
    [property: JsonRequired] SettingsIdentityUnfinishedInput InputAtSubmission,
    [property: JsonRequired] AccountIdentityOverrides RequestedOverrides,
    [property: JsonRequired] SettingsIdentitySaveObservationKind Observation,
    [property: JsonRequired] SettingsIdentityConfigurationSnapshot? ReturnedConfiguration);

internal static class SettingsIdentityUnfinishedWorkContract
{
    internal const int CurrentSchemaVersion = 2;
    internal const string FileName = "settings-identity-unfinished-work.json";
    internal const string EncryptionKeyName = "tapal.settings-identity-unfinished-work.key.v1";
    internal const string EncryptionContext = "Tapal.SettingsIdentityUnfinishedWork.v1";

    // Recovery capacity only; the original raw setters have no such editor
    // limit. Refusal preserves entered input and the previous document. No
    // truncation, normalization, file, key, provider or profile operation runs.
    internal const int MaximumRawSignatureCharacters = 262_144;
    internal const int MaximumRawAliasesCharacters = 65_536;
    internal const int MaximumOtherTextCharacters = 65_536;
    internal const int MaximumIdentityItems = 4_096;
    internal const int MaximumAliasItems = 4_096;
    internal const int MaximumCapturedTextUtf8Bytes = 512 * 1024;
    internal const int MaximumPayloadUtf8Bytes = 1024 * 1024;
    internal const int MaximumEncryptedFileBytes = 2 * MaximumPayloadUtf8Bytes;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // Pure bounded immutable capture; the genuine adapter separately owns and
    // measures encoded payload/outer-envelope bytes and conditional write tokens.
    internal static SettingsIdentityUnfinishedWorkPayload Capture(SettingsIdentityUnfinishedWorkPayload source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.SchemaVersion is not (1 or CurrentSchemaVersion))
            throw Invalid("The unfinished identity schema is unsupported. Preserve the existing document.");
        if (source.SchemaVersion == 1 && (HasRecipientDefaultsMetadata(source.CurrentInput) ||
                source.PriorSave is { } legacySave && (HasRecipientDefaultsMetadata(legacySave.InputAtSubmission) ||
                    legacySave.RequestedOverrides.RecipientIdentityId is not null || legacySave.RequestedOverrides.RecipientCc is not null ||
                    legacySave.RequestedOverrides.RecipientBcc is not null || HasRecipientDefaultsMetadata(legacySave.ReturnedConfiguration))))
            throw Invalid("The legacy identity draft contains unsupported defaults metadata. Preserve the existing document.");
        var budget = new CaptureBudget();
        var input = CaptureInput(source.CurrentInput, budget);
        var prior = source.PriorSave is { } actual ? CaptureSave(actual, budget) : null;
        if (prior is not null && !SameAccount(input.SelectedAccount, prior.InputAtSubmission.SelectedAccount))
            throw Invalid("Keep the unresolved identity draft and its earlier submission on the same captured account.");
        return source with { CurrentInput = input, PriorSave = prior };
    }

    private static bool HasRecipientDefaultsMetadata(SettingsIdentityUnfinishedInput? input) => input is not null &&
        (input.RecipientIdentityId is not null || input.AutomaticCc is not null || input.AutomaticBcc is not null ||
         HasRecipientDefaultsMetadata(input.OriginalConfiguration?.Configuration));
    private static bool HasRecipientDefaultsMetadata(SettingsIdentityConfigurationSnapshot? configuration) =>
        configuration is not null && (configuration.DocumentRevision is not null || configuration.RecipientDefaults is not null ||
            configuration.Identities?.Any(item => item.RecipientDefaultsContractVersion is not null) == true);

    // Copy the original non-secret account fields and inert defaults data, never the whole configured
    // account or any credential/provider/principal/writer-generation property.
    internal static SettingsIdentityConfigurationSnapshot? ConfigurationFrom(StoredImapSmtpAccount? source)
    {
        if (source is null) return null;
        return CaptureConfiguration(new(source.AccountId, source.AccountIncarnationId,
            source.ProviderProfileId, source.DisplayName, source.EmailAddress,
            source.Identities, source.Aliases) { RecipientDefaults = source.RecipientDefaults }, new CaptureBudget());
    }

    internal static bool EquivalentConfiguration(SettingsIdentityConfigurationSnapshot? left,
        SettingsIdentityConfigurationSnapshot? right)
    {
        if (left is null || right is null) return left is null && right is null;
        if (!Same(left.AccountId, right.AccountId) || !Same(left.AccountIncarnationId, right.AccountIncarnationId) ||
            !Same(left.ProviderProfileId, right.ProviderProfileId) || !Same(left.DisplayName, right.DisplayName) ||
            !Same(left.EmailAddress, right.EmailAddress)) return false;
        if (left.Identities is null || right.Identities is null)
        {
            if (left.Identities is not null || right.Identities is not null) return false;
        }
        else
        {
            if (left.Identities.Count != right.Identities.Count) return false;
            for (var index = 0; index < left.Identities.Count; index++)
            {
                var a = left.Identities[index]; var b = right.Identities[index];
                if (a is null || b is null)
                {
                    if (a is not null || b is not null) return false;
                    continue;
                }
                if (!Same(a.Id, b.Id) || !Same(a.AccountId, b.AccountId) ||
                    !Same(a.EmailAddress, b.EmailAddress) || !Same(a.DisplayName, b.DisplayName) ||
                    !Same(a.SignatureHtml, b.SignatureHtml) || a.RecipientDefaultsContractVersion != b.RecipientDefaultsContractVersion) return false;
            }
        }
        if (left.Aliases is null || right.Aliases is null)
        {
            if (left.Aliases is not null || right.Aliases is not null) return false;
        }
        else
        {
            if (left.Aliases.Count != right.Aliases.Count) return false;
            for (var index = 0; index < left.Aliases.Count; index++)
                if (!Same(left.Aliases[index], right.Aliases[index])) return false;
        }
        // A global read revision is not identity equality: unrelated sync can
        // change it. Explicit Apply obtains and compares its own fresh witness.
        return left.RecipientDefaults is null || right.RecipientDefaults is null
            ? left.RecipientDefaults is null && right.RecipientDefaults is null
            : left.RecipientDefaults.SequenceEqual(right.RecipientDefaults);
    }

    private static SettingsIdentityUnfinishedInput CaptureInput(SettingsIdentityUnfinishedInput source, CaptureBudget budget)
    {
        ArgumentNullException.ThrowIfNull(source);
        budget.Optional(source.SettingsSection);
        budget.Optional(source.SignatureHtml, MaximumRawSignatureCharacters);
        budget.Optional(source.Aliases, MaximumRawAliasesCharacters);
        budget.Optional(source.RecipientIdentityId);
        budget.Optional(source.AutomaticCc, DraftRequestCapture.MaximumTextCharacters);
        budget.Optional(source.AutomaticBcc, DraftRequestCapture.MaximumTextCharacters);
        SettingsIdentitySelectedAccount? selected = null;
        if (source.SelectedAccount is { } account)
        {
            budget.Text(account.AccountId, MaximumOtherTextCharacters);
            budget.Optional(account.AccountIncarnationId);
            budget.Text(account.Name, MaximumOtherTextCharacters);
            budget.Text(account.Provider, MaximumOtherTextCharacters);
            budget.Text(account.Address, MaximumOtherTextCharacters);
            selected = account with { };
        }
        ArgumentNullException.ThrowIfNull(source.OriginalConfiguration);
        var observation = source.OriginalConfiguration;
        if (!Enum.IsDefined(observation.Kind)) throw Invalid("The original identity configuration observation is unsupported.");
        var configuration = observation.Configuration is { } configured ? CaptureConfiguration(configured, budget) : null;
        if ((observation.Kind == SettingsIdentityConfigurationObservationKind.ConfigurationFound) != (configuration is not null))
            throw Invalid("Keep a found configuration distinct from unobserved, missing or held configuration.");
        if (configuration is not null && (selected is null ||
                !Same(configuration.AccountId, selected.AccountId) ||
                !Same(configuration.AccountIncarnationId, selected.AccountIncarnationId)))
            throw Invalid("The configuration observation must retain its exact selected account claim.");
        return source with { SelectedAccount = selected,
            OriginalConfiguration = observation with { Configuration = configuration } };
    }

    private static SettingsIdentitySubmittedSave CaptureSave(SettingsIdentitySubmittedSave source, CaptureBudget budget)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!Enum.IsDefined(source.Observation)) throw Invalid("The identity Save observation is unsupported.");
        var input = CaptureInput(source.InputAtSubmission, budget);
        ArgumentNullException.ThrowIfNull(source.RequestedOverrides);
        budget.Optional(source.RequestedOverrides.SignatureHtml, MaximumRawSignatureCharacters);
        budget.Optional(source.RequestedOverrides.RecipientIdentityId);
        budget.Optional(source.RequestedOverrides.RecipientCc, DraftRequestCapture.MaximumTextCharacters);
        budget.Optional(source.RequestedOverrides.RecipientBcc, DraftRequestCapture.MaximumTextCharacters);
        var aliases = CaptureAliases(source.RequestedOverrides.Aliases, budget) ??
            throw Invalid("The submitted identity request must retain its actual alias collection.");
        var request = source.RequestedOverrides with { Aliases = aliases };
        var returned = source.ReturnedConfiguration is { } configuration ? CaptureConfiguration(configuration, budget) : null;
        if ((source.Observation == SettingsIdentitySaveObservationKind.ConfigurationReturned) != (returned is not null))
            throw Invalid("Keep the genuine returned configuration distinct from every unknown or refused Save observation.");
        if (source.Observation is SettingsIdentitySaveObservationKind.OutcomeUnknown or
                SettingsIdentitySaveObservationKind.AccountMissingReturned or SettingsIdentitySaveObservationKind.ConfigurationReturned)
        {
            var selected = input.SelectedAccount;
            if (selected is null || selected.IsUnified || selected.IsLocalArchive ||
                string.IsNullOrWhiteSpace(selected.AccountId) || string.IsNullOrWhiteSpace(selected.AccountIncarnationId))
                throw Invalid("An invoked identity Save retains its original real account and verified incarnation.");
        }
        if (returned is not null && (!Same(returned.AccountId, input.SelectedAccount!.AccountId) ||
                !Same(returned.AccountIncarnationId, input.SelectedAccount.AccountIncarnationId)))
            throw Invalid("The returned configuration must belong to the original submitted account incarnation.");
        return source with { InputAtSubmission = input, RequestedOverrides = request, ReturnedConfiguration = returned };
    }

    private static SettingsIdentityConfigurationSnapshot CaptureConfiguration(
        SettingsIdentityConfigurationSnapshot source, CaptureBudget budget)
    {
        ArgumentNullException.ThrowIfNull(source);
        budget.Text(source.AccountId, MaximumOtherTextCharacters);
        budget.Optional(source.AccountIncarnationId);
        budget.Text(source.ProviderProfileId, MaximumOtherTextCharacters);
        budget.Text(source.DisplayName, MaximumOtherTextCharacters);
        budget.Text(source.EmailAddress, MaximumOtherTextCharacters);
        IReadOnlyList<MailIdentity>? identities = null;
        if (source.Identities is { } actual)
        {
            var count = actual.Count;
            if (count is < 0 or > MaximumIdentityItems) throw Invalid("The identity collection exceeds recovery capacity. Preserve the original input.");
            var copied = new MailIdentity[count];
            for (var index = 0; index < copied.Length; index++)
            {
                var item = actual[index] ?? throw Invalid("An observed identity item is missing. Preserve the original configuration.");
                budget.Text(item.Id, MaximumOtherTextCharacters);
                budget.Text(item.AccountId, MaximumOtherTextCharacters);
                budget.Text(item.EmailAddress, MaximumOtherTextCharacters);
                budget.Text(item.DisplayName, MaximumOtherTextCharacters);
                budget.Optional(item.SignatureHtml, MaximumRawSignatureCharacters);
                if (item.RecipientDefaultsContractVersion is { } version && version != MailIdentity.CurrentRecipientDefaultsContractVersion)
                    throw Invalid("The identity defaults contract is unsupported. Preserve the original input.");
                copied[index] = item with { };
            }
            identities = Array.AsReadOnly(copied);
        }
        budget.Optional(source.DocumentRevision);
        IReadOnlyList<MailIdentityRecipientDefaults>? defaults = null;
        if (source.RecipientDefaults is { } actualDefaults)
        {
            if (actualDefaults.Count > MailIdentityRecipientDefaults.MaximumRecipientDefaultsItems) throw Invalid("The defaults collection exceeds recovery capacity. Preserve the original input.");
            var copied = new MailIdentityRecipientDefaults[actualDefaults.Count];
            var identitiesSeen = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < copied.Length; index++)
            {
                var item = actualDefaults[index] ?? throw Invalid("The defaults observation is incomplete.");
                if (item.SchemaVersion != 1 || !identitiesSeen.Add(item.IdentityId)) throw Invalid("The defaults schema or identity collection is unsupported. Preserve the original input.");
                foreach (var text in new[] { item.AccountIncarnationId, item.IdentityId, item.IdentityIncarnationId,
                    item.Revision, item.EmailAddress }) budget.Text(text, MaximumOtherTextCharacters);
                budget.Text(item.Cc, DraftRequestCapture.MaximumTextCharacters);
                budget.Text(item.Bcc, DraftRequestCapture.MaximumTextCharacters);
                copied[index] = item with { };
            }
            defaults = Array.AsReadOnly(copied);
        }
        return source with { Identities = identities, Aliases = CaptureAliases(source.Aliases, budget), RecipientDefaults = defaults };
    }

    private static IReadOnlyList<string>? CaptureAliases(IReadOnlyList<string>? source, CaptureBudget budget)
    {
        if (source is null) return null;
        var count = source.Count;
        if (count is < 0 or > MaximumAliasItems) throw Invalid("The alias collection exceeds recovery capacity. Preserve the original input.");
        var copied = new string[count];
        for (var index = 0; index < copied.Length; index++)
        {
            var item = source[index];
            budget.Text(item, MaximumOtherTextCharacters);
            copied[index] = item;
        }
        return Array.AsReadOnly(copied);
    }

    private static bool SameAccount(SettingsIdentitySelectedAccount? left, SettingsIdentitySelectedAccount? right) =>
        left is null || right is null ? left is null && right is null :
        Same(left.AccountId, right.AccountId) && Same(left.AccountIncarnationId, right.AccountIncarnationId);
    private static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.Ordinal);

    private sealed class CaptureBudget
    {
        private int remaining = MaximumCapturedTextUtf8Bytes;
        internal void Optional(string? value, int maximum = MaximumOtherTextCharacters)
        { if (value is not null) Text(value, maximum); }
        internal void Text(string value, int maximum)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (value.Length > maximum) throw Invalid("The identity input exceeds recovery capacity. Keep the original input.");
            int bytes;
            try { bytes = StrictUtf8.GetByteCount(value); }
            catch (EncoderFallbackException error)
            { throw new InvalidDataException("The identity input contains malformed Unicode. Keep its original text.", error); }
            if (bytes > remaining) throw Invalid("The identity input exceeds recovery capacity. Postpone update.");
            remaining -= bytes;
        }
    }

    private static InvalidDataException Invalid(string message) => new(message);
}
