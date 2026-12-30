using System.Text.Json;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record LocalIdentityProfile(
    string AccountId,
    IReadOnlyList<MailIdentity> Identities);

public enum LocalImportIdentityRollbackDisposition
{
    Removed,
    AlreadyMissing,
    PreservedChanged,
    PreservedUnverified
}

public sealed class LocalIdentityStore
{
    public static PreferenceContract<LocalIdentityProfile[]> Contract { get; } =
        new(
            "local-import-identities",
            [],
            PreferenceScope.Identity,
            PreferenceCommitMode.ExplicitApply,
            PreferencePersistenceKind.EncryptedLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.Redacted,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport,
            "Local import identities changed",
            PreferenceDataKind.IdentityConfiguration);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly EncryptedPrivateJsonFileStore fileStore;
    private readonly string path;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public LocalIdentityStore(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "local-identities.json");
        fileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            path,
            "tapal.local-identities.key.v1",
            "Tapal.LocalIdentities.v1",
            actualProfileOwner: this);
    }

    public Task<IReadOnlyList<LocalIdentityProfile>> ListAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ListAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<LocalIdentityProfile>> ListAsyncProfileDocumentCore1(CancellationToken cancellationToken)
    {
        await using var ownership = await MailRuleDocumentLease.AcquireAsync(path, cancellationToken, this);
        using var profileDocumentExecution = ownership.EnterProfileExecution();
        try
        {
            return await LoadCoreAsync(cancellationToken);
        }
        catch (Exception documentBodyFailure)
        {
            ownership.RecordBodyFailure(documentBodyFailure);
            throw;
        }
    }

    private async Task<IReadOnlyList<LocalIdentityProfile>> LoadCoreAsync(CancellationToken cancellationToken)
    {
        return await fileStore.LoadAsync<LocalIdentityProfile[]>(
                   AppJsonSerializer.TypeInfo<LocalIdentityProfile[]>(JsonOptions),
                   IsValidDocument,
                   cancellationToken) ?? [];
    }

    private static bool IsValidDocument(LocalIdentityProfile[] profiles)
    {
        var accountIds = new HashSet<string>(StringComparer.Ordinal);
        // Validate before the encrypted file helper migrates a legacy document.
        // An ambiguous source must remain unchanged for explicit recovery.
        return profiles.All(profile =>
            profile is not null && IsValidProfile(profile) && accountIds.Add(profile.AccountId));
    }

    private static bool IsValidProfile(LocalIdentityProfile? profile) =>
        profile is not null && !string.IsNullOrWhiteSpace(profile.AccountId) &&
        profile.Identities is not null;

    public Task SaveAsync(LocalIdentityProfile profile, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore2(profile, cancellationToken), cancellationToken);

    private async Task SaveAsyncProfileDocumentCore2(LocalIdentityProfile profile, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!IsValidProfile(profile))
            throw new ArgumentException("The local identity profile has no account or identities.", nameof(profile));
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var ownership = await MailRuleDocumentLease.AcquireAsync(path, cancellationToken, this);
            using var profileDocumentExecution = ownership.EnterProfileExecution();
        try
        {
                var profiles = (await LoadCoreAsync(cancellationToken)).ToList();
                var index = profiles.FindIndex(item => item.AccountId == profile.AccountId);
                if (index >= 0)
                {
                    profiles[index] = profile;
                }
                else
                {
                    profiles.Add(profile);
                }

                await fileStore.SaveAsync(
                    profiles.OrderBy(item => item.AccountId).ToArray(),
                    AppJsonSerializer.TypeInfo<LocalIdentityProfile[]>(JsonOptions),
                    cancellationToken);
        }
        catch (Exception documentBodyFailure)
        {
            ownership.RecordBodyFailure(documentBodyFailure);
            throw;
        }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    /// <summary>Publishes an import profile only if its observed account profile is still current.</summary>
    public Task<bool> TrySaveIfAccountUnchangedAsync(LocalIdentityProfile? expected,
        LocalIdentityProfile proposed, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => TrySaveIfAccountUnchangedAsyncProfileDocumentCore3(expected, proposed, cancellationToken), cancellationToken);

    private async Task<bool> TrySaveIfAccountUnchangedAsyncProfileDocumentCore3(LocalIdentityProfile? expected,
        LocalIdentityProfile proposed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(proposed);
        if (!IsValidProfile(proposed))
            throw new ArgumentException("The local identity profile has no account or identities.", nameof(proposed));
        if (expected is not null && !string.Equals(expected.AccountId, proposed.AccountId, StringComparison.Ordinal))
            throw new ArgumentException("The expected and proposed profiles belong to different accounts.", nameof(expected));
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var ownership = await MailRuleDocumentLease.AcquireAsync(path, cancellationToken, this);
            using var profileDocumentExecution = ownership.EnterProfileExecution();
        try
        {
                var profiles = (await LoadCoreAsync(cancellationToken)).ToList();
                var index = profiles.FindIndex(profile =>
                    string.Equals(profile.AccountId, proposed.AccountId, StringComparison.Ordinal));
                var current = index >= 0 ? profiles[index] : null;
                if (!SameProfile(current, expected)) return false;
                if (index >= 0) profiles[index] = proposed;
                else profiles.Add(proposed);
                await fileStore.SaveAsync(
                    profiles.OrderBy(profile => profile.AccountId).ToArray(),
                    AppJsonSerializer.TypeInfo<LocalIdentityProfile[]>(JsonOptions),
                    cancellationToken);
                return true;
        }
        catch (Exception documentBodyFailure)
        {
            ownership.RecordBodyFailure(documentBodyFailure);
            throw;
        }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private static bool SameProfile(LocalIdentityProfile? left, LocalIdentityProfile? right) =>
        left is null ? right is null :
        right is not null &&
        string.Equals(left.AccountId, right.AccountId, StringComparison.Ordinal) &&
        left.Identities.SequenceEqual(right.Identities);

    /// <summary>Removes only an unchanged imported identity from the current document.</summary>
    public Task<LocalImportIdentityRollbackDisposition> TryRemoveImportedIdentityAsync(
        LocalImportOwnedItem expected, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => TryRemoveImportedIdentityAsyncProfileDocumentCore4(expected, cancellationToken), cancellationToken);

    private async Task<LocalImportIdentityRollbackDisposition> TryRemoveImportedIdentityAsyncProfileDocumentCore4(
        LocalImportOwnedItem expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.Kind != LocalImportOwnedItemKind.Identity ||
            expected.State is not (LocalImportOwnedItemState.Planned or LocalImportOwnedItemState.Committed))
            throw new ArgumentException("An active identity receipt is required.", nameof(expected));
        if (expected.State != LocalImportOwnedItemState.Committed)
            return LocalImportIdentityRollbackDisposition.PreservedUnverified;

        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var ownership = await MailRuleDocumentLease.AcquireAsync(path, cancellationToken, this);
            using var profileDocumentExecution = ownership.EnterProfileExecution();
        try
        {
                var profiles = (await LoadCoreAsync(cancellationToken)).ToList();
                var matches = profiles
                    .SelectMany(profile => profile.Identities.Select(identity => (Profile: profile, Identity: identity)))
                    .Where(candidate => string.Equals(candidate.Identity.Id, expected.LocalId, StringComparison.Ordinal))
                    .Take(2).ToArray();
                if (matches.Length == 0) return LocalImportIdentityRollbackDisposition.AlreadyMissing;
                if (matches.Length != 1 ||
                    !string.Equals(matches[0].Profile.AccountId, matches[0].Identity.AccountId,
                        StringComparison.Ordinal) ||
                    !string.Equals(LocalImportFingerprint.ForIdentity(matches[0].Identity),
                        expected.ContentFingerprint, StringComparison.Ordinal))
                    return LocalImportIdentityRollbackDisposition.PreservedChanged;

                var profileIndex = profiles.FindIndex(profile => ReferenceEquals(profile, matches[0].Profile));
                if (profileIndex < 0) throw new InvalidOperationException("The identity profile changed during removal.");
                profiles[profileIndex] = profiles[profileIndex] with
                {
                    Identities = profiles[profileIndex].Identities
                        .Where(identity => !string.Equals(identity.Id, expected.LocalId, StringComparison.Ordinal))
                        .ToArray()
                };
                await fileStore.SaveAsync(
                    profiles.OrderBy(profile => profile.AccountId).ToArray(),
                    AppJsonSerializer.TypeInfo<LocalIdentityProfile[]>(JsonOptions),
                    cancellationToken);
                return LocalImportIdentityRollbackDisposition.Removed;
        }
        catch (Exception documentBodyFailure)
        {
            ownership.RecordBodyFailure(documentBodyFailure);
            throw;
        }
        }
        finally
        {
            mutationGate.Release();
        }
    }
}
