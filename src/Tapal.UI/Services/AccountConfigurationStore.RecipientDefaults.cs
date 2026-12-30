// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;

namespace Tapal.App.Services;

public sealed partial class AccountConfigurationStore
{
    // Pure data checks only. Saved incarnation claims are never source/writer
    // authority, including after supported profile transfer.
    private static bool HasSupportedRecipientDefaultsContract(StoredImapSmtpAccount account) =>
        account.Identities is { Count: > 0 } identities &&
        identities.All(item => item is not null && (item.RecipientDefaultsContractVersion is null ||
            item.RecipientDefaultsContractVersion == MailIdentity.CurrentRecipientDefaultsContractVersion)) &&
        identities.Any(item => item.RecipientDefaultsContractVersion == MailIdentity.CurrentRecipientDefaultsContractVersion);

    private static bool RecipientDefaultsAreValid(StoredImapSmtpAccount account)
    {
        if (account.Identities?.Any(item => item is null || item.RecipientDefaultsContractVersion is { } version &&
                version != MailIdentity.CurrentRecipientDefaultsContractVersion) == true) return false;
        var hasContract = HasSupportedRecipientDefaultsContract(account);
        if (account.RecipientDefaults is not { } defaults) return !hasContract;
        // Non-null defaults require the critical nested contract. The old
        // schema2 reader refuses this member before it can mutate aliases and
        // preserve unrecognized top-level defaults as extension data.
        if (!hasContract) return false;
        // The explicit defaults editor shares the existing identity recovery
        // item capacity; never grow an unbounded per-record identity index.
        if (defaults.Count > MailIdentityRecipientDefaults.MaximumRecipientDefaultsItems) return false;
        var addresses = RecipientIdentityAddresses(account);
        if (addresses is null) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in defaults)
        {
            if (item is null || !MailRecipientInput.IsValidDefaultsEntry(item) || !seen.Add(item.IdentityId) ||
                !addresses.TryGetValue(item.IdentityId, out var address) ||
                !string.Equals(address, item.EmailAddress, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    private static Dictionary<string, string?>? RecipientIdentityAddresses(StoredImapSmtpAccount account)
    {
        var identities = account.Identities; var aliases = account.Aliases;
        if (identities is { Count: > MailIdentityRecipientDefaults.MaximumRecipientDefaultsItems } ||
            aliases is { Count: > SettingsIdentityUnfinishedWorkContract.MaximumAliasItems } ||
            aliases?.Any(item => item is null) == true) return null;
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        void Add(string id, string address)
        {
            if (!result.TryAdd(id, address)) result[id] = null; // Duplicate IDs are ambiguous.
        }
        if (identities is { Count: > 0 })
        {
            foreach (var identity in identities)
            {
                if (identity is null || identity.Id is null || identity.EmailAddress is null) return null;
                Add(identity.Id, identity.EmailAddress);
            }
        }
        else Add($"{account.AccountId}:primary", account.EmailAddress);
        foreach (var alias in MailRecipientInput.NormalizeAliases(aliases ?? [], account.EmailAddress))
            Add($"{account.AccountId}:alias:{alias.ToLowerInvariant()}", alias);
        return result;
    }

    internal static string? RecipientIdentityAddress(StoredImapSmtpAccount account, string identityId) =>
        RecipientIdentityAddresses(account) is { } addresses && addresses.TryGetValue(identityId, out var address) ? address : null;

    internal static MailIdentityRecipientDefaults? FindRecipientDefaults(StoredImapSmtpAccount account, string identityId) =>
        account.RecipientDefaults?.SingleOrDefault(item => string.Equals(item.IdentityId, identityId, StringComparison.Ordinal));

    internal static bool RecipientDefaultsMatch(StoredImapSmtpAccount account,
        string identityId, string emailAddress, MailIdentityRecipientDefaults? defaults) =>
        defaults is null || HasSupportedRecipientDefaultsContract(account) && defaults.SchemaVersion == 1 &&
        string.Equals(defaults.AccountIncarnationId, account.AccountIncarnationId, StringComparison.Ordinal) &&
        string.Equals(defaults.IdentityId, identityId, StringComparison.Ordinal) &&
        string.Equals(defaults.EmailAddress, emailAddress, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(RecipientIdentityAddress(account, identityId), emailAddress, StringComparison.OrdinalIgnoreCase);

    // Called only by the original identity Save callback under its locked exact
    // document-revision comparison. Old entries survive only for actual identities.
    internal static IReadOnlyList<MailIdentityRecipientDefaults> ApplyRecipientDefaults(
        StoredImapSmtpAccount original, StoredImapSmtpAccount proposed,
        string identityId, string emailAddress, string cc, string bcc)
    {
        if (string.IsNullOrWhiteSpace(proposed.AccountIncarnationId) ||
            !string.Equals(RecipientIdentityAddress(proposed, identityId), emailAddress, StringComparison.OrdinalIgnoreCase) ||
            !MailRecipientInput.AreValidDefaults(cc, bcc))
            throw new AccountIdentitySettingsChangedException();
        var previous = FindRecipientDefaults(original, identityId);
        var incarnation = RecipientDefaultsMatch(original, identityId, emailAddress, previous)
            ? previous?.IdentityIncarnationId ?? Guid.NewGuid().ToString("N")
            : Guid.NewGuid().ToString("N");
        var addresses = RecipientIdentityAddresses(proposed) ?? throw new AccountIdentitySettingsChangedException();
        var result = (original.RecipientDefaults ?? [])
            .Where(item => !string.Equals(item.IdentityId, identityId, StringComparison.Ordinal) &&
                addresses.TryGetValue(item.IdentityId, out var address) &&
                string.Equals(address, item.EmailAddress, StringComparison.OrdinalIgnoreCase)).ToList();
        // An unrelated signature/alias Save must not invent a recipient change.
        // A real A→B→A edit still rotates because the stored cohort is different.
        result.Add(previous is not null && RecipientDefaultsMatch(proposed, identityId, emailAddress, previous) &&
            previous.IdentityIncarnationId == incarnation && previous.EmailAddress == emailAddress &&
            previous.Cc == cc && previous.Bcc == bcc ? previous :
            new(1, proposed.AccountIncarnationId, identityId, incarnation,
                Guid.NewGuid().ToString("N"), emailAddress, cc, bcc));
        return Array.AsReadOnly(result.ToArray());
    }
}
