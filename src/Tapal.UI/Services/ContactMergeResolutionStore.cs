using Tapal.Data.Store;
using System.Globalization;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record ContactMergeResolution(
    string ResolutionKey,
    IReadOnlyList<string> ContactIds,
    IReadOnlyList<string> ProviderLinkIds,
    IReadOnlyList<string> EmailAddresses,
    DateTimeOffset CreatedAtUtc,
    string Note,
    IReadOnlyList<string>? SourceAccountIds = null,
    int ProvenanceVersion = 0,
    IReadOnlyList<ContactMergeContactProvenance>? ContactProvenance = null);

public sealed record ContactMergeContactProvenance(
    string ContactId,
    string? SourceAccountId,
    string? ProviderLinkId,
    IReadOnlyList<string> EmailAddresses);

/// <summary>Canonical identity and source evidence for a current Keep Separate decision.</summary>
public static class ContactMergeDecisionProvenance
{
    public const int CurrentVersion = 2;

    public static string CreateResolutionKey(IReadOnlyList<Contact> contacts)
    {
        return TryCreateSnapshot(contacts, out var snapshot)
            ? CreateSnapshotResolutionKey(snapshot)
            : string.Empty;
    }

    internal static string CreateSnapshotResolutionKey(IReadOnlyList<ContactMergeContactProvenance> snapshot)
    {
        // Each ID is length-delimited, so arbitrary IDs containing '|' or ':' cannot alias.
        var key = new StringBuilder("v2:");
        key.Append(snapshot.Count.ToString(CultureInfo.InvariantCulture)).Append(':');
        foreach (var contact in snapshot)
        {
            key.Append(contact.ContactId.Length.ToString(CultureInfo.InvariantCulture))
                .Append(':')
                .Append(contact.ContactId);
        }

        return key.ToString();
    }

    public static bool MatchesCurrent(
        ContactMergeResolution resolution,
        IReadOnlyList<Contact> contacts)
    {
        if (!IsCanonicalSavedResolution(resolution) ||
            resolution.ContactProvenance is not { } saved ||
            !TryCreateSnapshot(contacts, out var current) ||
            !string.Equals(resolution.ResolutionKey, CreateSnapshotResolutionKey(current), StringComparison.Ordinal))
        {
            return false;
        }

        return SameSnapshots(saved, current);
    }

    public static bool SameCurrentContacts(
        IReadOnlyList<Contact> reviewedContacts,
        IReadOnlyList<Contact> currentContacts)
    {
        return TryCreateSnapshot(reviewedContacts, out var reviewed) &&
            TryCreateSnapshot(currentContacts, out var current) &&
            SameSnapshots(reviewed, current);
    }

    internal static bool IsCanonicalSavedResolution(ContactMergeResolution resolution)
    {
        if (resolution.ProvenanceVersion != CurrentVersion ||
            resolution.ContactProvenance is not { Count: >= 2 } provenance ||
            resolution.ContactIds is null ||
            resolution.ProviderLinkIds is null ||
            resolution.EmailAddresses is null ||
            resolution.SourceAccountIds is null ||
            provenance.Any(contact => contact is null ||
                string.IsNullOrWhiteSpace(contact.ContactId) ||
                contact.EmailAddresses is null ||
                contact.EmailAddresses.Any(email => email is null)))
        {
            return false;
        }

        var contactIds = provenance.Select(contact => contact.ContactId)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();
        if (contactIds.Length != provenance.Count ||
            !provenance.Select(contact => contact.ContactId).SequenceEqual(contactIds, StringComparer.Ordinal) ||
            !resolution.ContactIds.SequenceEqual(contactIds, StringComparer.Ordinal) ||
            !string.Equals(resolution.ResolutionKey, CreateSnapshotResolutionKey(provenance), StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var contact in provenance)
        {
            if (!string.Equals(contact.SourceAccountId, NormalizeOptional(contact.SourceAccountId), StringComparison.Ordinal) ||
                !string.Equals(contact.ProviderLinkId, NormalizeOptional(contact.ProviderLinkId), StringComparison.Ordinal))
            {
                return false;
            }

            var emails = contact.EmailAddresses
                .Select(email => email.Trim().ToLowerInvariant())
                .Where(email => email.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(email => email, StringComparer.Ordinal);
            if (!contact.EmailAddresses.SequenceEqual(emails, StringComparer.Ordinal))
            {
                return false;
            }
        }

        var providerLinks = provenance.Select(contact => contact.ProviderLinkId)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal);
        var emailAddresses = provenance.SelectMany(contact => contact.EmailAddresses)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(email => email, StringComparer.Ordinal);
        var sourceAccounts = provenance
            .Select(contact => contact.SourceAccountId)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .OrderBy(accountId => accountId, StringComparer.Ordinal);
        return resolution.ProviderLinkIds.SequenceEqual(providerLinks, StringComparer.Ordinal) &&
            resolution.EmailAddresses.SequenceEqual(emailAddresses, StringComparer.Ordinal) &&
            resolution.SourceAccountIds.SequenceEqual(sourceAccounts, StringComparer.Ordinal);
    }

    private static bool SameSnapshots(
        IReadOnlyList<ContactMergeContactProvenance> first,
        IReadOnlyList<ContactMergeContactProvenance> second)
    {
        if (first.Count != second.Count)
        {
            return false;
        }

        for (var index = 0; index < first.Count; index++)
        {
            if (first[index] is not { } left ||
                second[index] is not { } right ||
                !string.Equals(left.ContactId, right.ContactId, StringComparison.Ordinal) ||
                !string.Equals(left.SourceAccountId, right.SourceAccountId, StringComparison.Ordinal) ||
                !string.Equals(left.ProviderLinkId, right.ProviderLinkId, StringComparison.Ordinal) ||
                left.EmailAddresses is null ||
                right.EmailAddresses is null ||
                !left.EmailAddresses.SequenceEqual(right.EmailAddresses, StringComparer.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    public static bool TryCreateSnapshot(
        IReadOnlyList<Contact> contacts,
        out ContactMergeContactProvenance[] snapshot)
    {
        snapshot = [];
        if (contacts is null || contacts.Count < 2 ||
            contacts.Any(contact => contact is null ||
                string.IsNullOrWhiteSpace(contact.Id) ||
                contact.EmailAddresses is null ||
                contact.EmailAddresses.Any(email => email is null)))
        {
            return false;
        }

        var ordered = contacts.OrderBy(contact => contact.Id, StringComparer.Ordinal).ToArray();
        if (ordered.Select(contact => contact.Id).Distinct(StringComparer.Ordinal).Count() != ordered.Length)
        {
            return false;
        }

        snapshot = ordered.Select(contact => new ContactMergeContactProvenance(
            contact.Id,
            NormalizeOptional(contact.SourceAccountId),
            NormalizeOptional(contact.ExternalUid),
            contact.EmailAddresses
                .Select(email => email.Trim().ToLowerInvariant())
                .Where(email => email.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(email => email, StringComparer.Ordinal)
                .ToArray())).ToArray();
        return true;
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed record ContactMergeResolutionDocument(
    int SchemaVersion,
    IReadOnlyList<ContactMergeResolution> Resolutions,
    IReadOnlyList<ContactMergeRemovalReceipt>? RemovalReceipts = null);

public sealed record ContactMergeRemovalReceipt(
    string AccountId,
    Guid OperationId,
    string LocalGeneration,
    int RemovedResolutionCount,
    DateTimeOffset CompletedAtUtc);

/// <summary>A point-in-time private-document observation, never terminal removal authority.</summary>
public enum ContactMergeRemovalObservationState
{
    AbsentUnproven,
    MatchedPrivateReceiptOnly,
    HeldForReview
}

public sealed record ContactMergeRemovalObservation(
    ContactMergeRemovalObservationState State,
    string AccountId,
    Guid OperationId,
    string LocalGeneration,
    ContactMergeRemovalReceipt? Receipt);

public sealed class ContactMergeResolutionStore
{
    public const int CurrentSchemaVersion = 3;
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LockRetryDelay = TimeSpan.FromMilliseconds(50);

    public static PreferenceContract<ContactMergeResolutionDocument> Contract { get; } =
        new(
            "contact-merge-learning",
            new ContactMergeResolutionDocument(CurrentSchemaVersion, [], []),
            PreferenceScope.Device,
            PreferenceCommitMode.Immediate,
            PreferencePersistenceKind.EncryptedLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.ContentFree,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Reset |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport,
            "Contact merge learning cleared");

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly EncryptedPrivateJsonFileStore fileStore;
    private readonly string lockPath;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public ContactMergeResolutionStore(IPlatformServices platformServices)
    {
        var path = Path.Combine(platformServices.Paths.ConfigDirectory, "contact-merge-resolutions.json");
        lockPath = path + ".lock";
        fileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            path,
            "tapal.contact-merge-resolutions.key.v1",
            "Tapal.ContactMergeResolutions.v1",
            actualProfileOwner: this);
    }

    public Task<IReadOnlyList<ContactMergeResolution>> ListAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ListAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<ContactMergeResolution>> ListAsyncProfileDocumentCore1(CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                return (await ReadDocumentUnlockedAsync(cancellationToken)).Resolutions;
            }
            catch (Exception documentBodyFailure)
            {
                processLock.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private async Task<ContactMergeResolutionDocument> ReadDocumentUnlockedAsync(CancellationToken cancellationToken)
    {
        var document = await fileStore.LoadAsync<ContactMergeResolutionDocument>(
            AppJsonSerializer.TypeInfo<ContactMergeResolutionDocument>(JsonOptions),
            IsValidContactMergeDocument,
            cancellationToken);
        return document ?? new ContactMergeResolutionDocument(CurrentSchemaVersion, [], []);
    }

    private static bool IsValidContactMergeDocument(ContactMergeResolutionDocument candidate) =>
        (candidate.SchemaVersion is 1 or 2 or CurrentSchemaVersion) &&
        candidate.Resolutions is not null &&
        (candidate.SchemaVersion == CurrentSchemaVersion
            ? RemovalReceiptsAreValid(candidate.RemovalReceipts)
            : candidate.RemovalReceipts is null or { Count: 0 }) &&
        candidate.Resolutions.All(resolution => resolution is not null &&
            (candidate.SchemaVersion != 1 || resolution.ProvenanceVersion == 0) &&
            !string.IsNullOrWhiteSpace(resolution.ResolutionKey) &&
            resolution.ContactIds is not null &&
            resolution.ContactIds.All(id => id is not null) &&
            resolution.ProviderLinkIds is not null &&
            resolution.ProviderLinkIds.All(id => id is not null) &&
            resolution.EmailAddresses is not null &&
            resolution.EmailAddresses.All(address => address is not null) &&
            resolution.Note is not null &&
            (resolution.ProvenanceVersion == 0 ||
                resolution.ProvenanceVersion == ContactMergeDecisionProvenance.CurrentVersion &&
                resolution.ContactProvenance is not null &&
                resolution.ContactProvenance.All(contact => contact is not null &&
                    contact.ContactId is not null &&
                    contact.EmailAddresses is not null &&
                    contact.EmailAddresses.All(email => email is not null))));

    /// <summary>
    /// Diagnose a retained exact receipt from an authenticated current private
    /// document. Missing, plaintext, historical, ambiguous and malformed data
    /// cannot prove private cleanup. The caller must separately own SQL and
    /// configuration scope; this observer does not authorize deletion.
    /// </summary>
    public Task<ContactMergeRemovalObservation> ObserveSourceAccountRemovalReceiptAsync(
        string accountId, Guid operationId, string expectedLocalGeneration,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ObserveSourceAccountRemovalReceiptAsyncProfileDocumentCore2(accountId, operationId, expectedLocalGeneration, cancellationToken), cancellationToken);

    private async Task<ContactMergeRemovalObservation> ObserveSourceAccountRemovalReceiptAsyncProfileDocumentCore2(
        string accountId, Guid operationId, string expectedLocalGeneration,
        CancellationToken cancellationToken)
    {
        ValidateRemovalIdentity(accountId, operationId, expectedLocalGeneration);
        ContactMergeRemovalObservation Result(ContactMergeRemovalObservationState state,
            ContactMergeRemovalReceipt? receipt = null) =>
            new(state, accountId, operationId, expectedLocalGeneration, receipt);

        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                ContactMergeResolutionDocument? document;
                try
                {
                    document = await fileStore.LoadAuthenticatedAsync(
                        AppJsonSerializer.TypeInfo<ContactMergeResolutionDocument>(JsonOptions),
                        candidate => candidate.SchemaVersion == CurrentSchemaVersion &&
                            candidate.Resolutions is { Count: <= ContactMergeRecoveryJsonValidator.MaximumResolutions } &&
                            candidate.RemovalReceipts is { Count: <= ContactMergeRecoveryJsonValidator.MaximumReceipts } &&
                            IsValidContactMergeDocument(candidate),
                        cancellationToken, ContactMergeRecoveryJsonValidator.MaximumFileBytes,
                        ContactMergeRecoveryJsonValidator.ValidateEnvelope,
                        ContactMergeRecoveryJsonValidator.ValidatePayload);
                }
                catch (Exception exception) when (exception is InvalidDataException or JsonException)
                {
                    return Result(ContactMergeRemovalObservationState.HeldForReview);
                }
                if (document is null)
                    return Result(ContactMergeRemovalObservationState.AbsentUnproven);

                var receipts = document.RemovalReceipts!;
                // A decision or an earlier positive-count receipt anywhere in this
                // document can carry unverified original-account ownership.
                if (document.Resolutions.Count != 0 ||
                    receipts.Any(receipt => receipt.RemovedResolutionCount != 0))
                    return Result(ContactMergeRemovalObservationState.HeldForReview);
                var found = receipts.FirstOrDefault(receipt =>
                    string.Equals(receipt.AccountId, accountId, StringComparison.Ordinal) ||
                    receipt.OperationId == operationId);
                if (found is null)
                    return Result(ContactMergeRemovalObservationState.AbsentUnproven);
                if (found.AccountId != accountId || found.OperationId != operationId ||
                    found.LocalGeneration != expectedLocalGeneration)
                    return Result(ContactMergeRemovalObservationState.HeldForReview);
                return Result(ContactMergeRemovalObservationState.MatchedPrivateReceiptOnly, found);
            }
            catch (Exception documentBodyFailure)
            {
                processLock.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task<ContactMergeResolution> KeepSeparateWithProvenanceAsync(
        IReadOnlyList<Contact> contacts,
        string note,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => KeepSeparateWithProvenanceAsyncProfileDocumentCore3(contacts, note, cancellationToken), cancellationToken);

    private async Task<ContactMergeResolution> KeepSeparateWithProvenanceAsyncProfileDocumentCore3(
        IReadOnlyList<Contact> contacts,
        string note,
        CancellationToken cancellationToken)
    {
        if (!ContactMergeDecisionProvenance.TryCreateSnapshot(contacts, out var snapshot))
        {
            throw new InvalidOperationException("At least two distinct contacts with valid IDs are required.");
        }

        var resolutionKey = ContactMergeDecisionProvenance.CreateSnapshotResolutionKey(snapshot);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                var resolution = new ContactMergeResolution(
                    resolutionKey,
                    snapshot.Select(contact => contact.ContactId).ToArray(),
                    snapshot.Select(contact => contact.ProviderLinkId)
                        .OfType<string>()
                        .Distinct(StringComparer.Ordinal)
                        .OrderBy(id => id, StringComparer.Ordinal)
                        .ToArray(),
                    snapshot.SelectMany(contact => contact.EmailAddresses)
                        .Distinct(StringComparer.Ordinal)
                        .OrderBy(email => email, StringComparer.Ordinal)
                        .ToArray(),
                    DateTimeOffset.UtcNow,
                    note.Trim(),
                    snapshot.Select(contact => contact.SourceAccountId)
                        .OfType<string>()
                        .Distinct(StringComparer.Ordinal)
                        .OrderBy(id => id, StringComparer.Ordinal)
                        .ToArray(),
                    ContactMergeDecisionProvenance.CurrentVersion,
                    snapshot);

                var document = await ReadDocumentUnlockedAsync(cancellationToken);
                RequireDecisionOutsideRemovedAccounts(resolution, document.RemovalReceipts);
                var resolutions = document.Resolutions
                    .Where(item => item.ProvenanceVersion != ContactMergeDecisionProvenance.CurrentVersion ||
                        !string.Equals(item.ResolutionKey, resolution.ResolutionKey, StringComparison.Ordinal))
                    .Append(resolution)
                    .OrderBy(item => item.CreatedAtUtc)
                    .ToArray();
                await WriteAsync(new ContactMergeResolutionDocument(CurrentSchemaVersion, resolutions,
                    document.RemovalReceipts ?? []), cancellationToken);
                return resolution;
            }
            catch (Exception documentBodyFailure)
            {
                processLock.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task<ContactMergeResolution> KeepSeparateAsync(
        string resolutionKey,
        IReadOnlyList<Contact> contacts,
        string note,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => KeepSeparateAsyncProfileDocumentCore4(resolutionKey, contacts, note, cancellationToken), cancellationToken);

    private async Task<ContactMergeResolution> KeepSeparateAsyncProfileDocumentCore4(
        string resolutionKey,
        IReadOnlyList<Contact> contacts,
        string note,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(resolutionKey))
        {
            throw new InvalidOperationException("A contact merge resolution key is required.");
        }

        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                var resolution = new ContactMergeResolution(
                resolutionKey,
                contacts
                    .Select(contact => contact.Id)
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(id => id, StringComparer.Ordinal)
                    .ToArray(),
                contacts
                    .Select(contact => contact.ExternalUid?.Trim())
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Select(id => id!)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(id => id, StringComparer.Ordinal)
                    .ToArray(),
                contacts
                    .SelectMany(contact => contact.EmailAddresses)
                    .Select(email => email.Trim())
                    .Where(email => email.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(email => email, StringComparer.OrdinalIgnoreCase)
                    .ToArray(),
                DateTimeOffset.UtcNow,
                note.Trim(),
                contacts
                    .Select(contact => contact.SourceAccountId?.Trim())
                    .Where(accountId => !string.IsNullOrWhiteSpace(accountId))
                    .Select(accountId => accountId!)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(accountId => accountId, StringComparer.Ordinal)
                    .ToArray());

                var document = await ReadDocumentUnlockedAsync(cancellationToken);
                // Legacy decisions flatten source IDs and discard null per-contact
                // origins. Once any removal receipt exists, that representation
                // cannot prove this decision excludes the removed account.
                if (document.RemovalReceipts is { Count: > 0 })
                    throw new InvalidOperationException(
                        "Legacy contact decisions are held after account removal until per-contact provenance is available.");
                var resolutions = document.Resolutions
                    .Where(item => item.ProvenanceVersion != 0 ||
                        !string.Equals(item.ResolutionKey, resolution.ResolutionKey, StringComparison.Ordinal))
                    .Append(resolution)
                    .OrderBy(item => item.CreatedAtUtc)
                    .ToArray();

                await WriteAsync(new ContactMergeResolutionDocument(CurrentSchemaVersion, resolutions,
                    document.RemovalReceipts ?? []), cancellationToken);
                return resolution;
            }
            catch (Exception documentBodyFailure)
            {
                processLock.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    /// <summary>
    /// Unscoped source-account pruning cannot prove which removal operation
    /// owns the private decision mutation. Keep this public legacy entry point
    /// fail-closed; operation-bound cleanup uses the separate receipt path.
    /// </summary>
    public Task<int> RemoveSourceAccountAsync(
        string accountId,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => RemoveSourceAccountAsyncProfileDocumentCore5(accountId, cancellationToken), cancellationToken);

    private async Task<int> RemoveSourceAccountAsyncProfileDocumentCore5(
        string accountId,
        CancellationToken cancellationToken)
    {
        if (!IsValidRemovalAccountId(accountId))
            throw new ArgumentException("A canonical bounded account ID is required.", nameof(accountId));
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new NotSupportedException(
                "Source-account decision pruning requires an exact removal operation and durable receipt.");
        }
        finally
        {
            mutationGate.Release();
        }
    }

    /// <summary>
    /// Hold operation-bound private decision pruning and retry until original
    /// account identity and encryption-key custody have a durable protocol.
    /// Validation and cancellation precede the hold; no private document is read.
    /// </summary>
    public Task<ContactMergeRemovalReceipt> RemoveSourceAccountForOperationAsync(
        string accountId, Guid operationId, string expectedLocalGeneration,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => RemoveSourceAccountForOperationAsyncProfileDocumentCore6(accountId, operationId, expectedLocalGeneration, cancellationToken), cancellationToken);

    private async Task<ContactMergeRemovalReceipt> RemoveSourceAccountForOperationAsyncProfileDocumentCore6(
        string accountId, Guid operationId, string expectedLocalGeneration,
        CancellationToken cancellationToken)
    {
        ValidateRemovalIdentity(accountId, operationId, expectedLocalGeneration);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The private file cannot prove each decision's original SQL/provider
            // account, and its writer cannot retain the encryption-key identity
            // from read through replacement. Hold first calls and retries until
            // a durable cross-store owner and recovery protocol is available.
            throw new NotSupportedException(
                "Operation-bound private decision removal needs original-account and key custody review.");
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private static ContactMergeResolution[] RetainResolutionsWithoutSource(
        IReadOnlyList<ContactMergeResolution> existing, string accountId)
    {
        var normalizedAccountId = accountId.Trim();
        // Unbound decisions cannot prove they exclude the account being removed.
        return existing
            .Where(resolution => resolution.ProvenanceVersion == ContactMergeDecisionProvenance.CurrentVersion
                ? ContactMergeDecisionProvenance.IsCanonicalSavedResolution(resolution) &&
                    resolution.ContactProvenance is { Count: >= 2 } provenance &&
                    provenance.All(contact => contact is not null &&
                        !string.IsNullOrWhiteSpace(contact.SourceAccountId) &&
                        !string.Equals(contact.SourceAccountId.Trim(), normalizedAccountId,
                            StringComparison.Ordinal))
                : resolution.ProvenanceVersion == 0 &&
                    resolution.SourceAccountIds is { Count: > 0 } sourceAccountIds &&
                    sourceAccountIds.All(sourceAccountId =>
                        !string.IsNullOrWhiteSpace(sourceAccountId) &&
                        !string.Equals(sourceAccountId.Trim(), normalizedAccountId,
                            StringComparison.Ordinal)))
            .ToArray();
    }

    private static void RequireDecisionOutsideRemovedAccounts(
        ContactMergeResolution proposed, IReadOnlyList<ContactMergeRemovalReceipt>? receipts)
    {
        if (receipts is null) return;
        foreach (var receipt in receipts)
        {
            // The same predicate decides what an operation-bound prune could
            // retain. Unknown provenance cannot prove that a removed account
            // is absent, even when this new decision appears unrelated.
            if (RetainResolutionsWithoutSource([proposed], receipt.AccountId).Length != 1)
                throw new InvalidOperationException(
                    "A retained account removal receipt holds this contact decision for review.");
        }
    }

    public Task ClearAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ClearAsyncProfileDocumentCore7(cancellationToken), cancellationToken);

    private async Task ClearAsyncProfileDocumentCore7(CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                var document = await ReadDocumentUnlockedAsync(cancellationToken);
                if (document.RemovalReceipts is { Count: > 0 } receipts)
                    await WriteAsync(new ContactMergeResolutionDocument(CurrentSchemaVersion, [], receipts),
                        cancellationToken);
                else
                    await fileStore.ClearAsync(cancellationToken);
            }
            catch (Exception documentBodyFailure)
            {
                processLock.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private static bool RemovalReceiptsAreValid(IReadOnlyList<ContactMergeRemovalReceipt>? receipts) =>
        receipts is not null &&
        receipts.All(receipt => receipt is not null &&
            IsValidRemovalAccountId(receipt.AccountId) && receipt.OperationId != Guid.Empty &&
            IsCanonicalGeneration(receipt.LocalGeneration) && receipt.RemovedResolutionCount >= 0 &&
            receipt.CompletedAtUtc.Offset == TimeSpan.Zero) &&
        receipts.Select(receipt => receipt.AccountId).Distinct(StringComparer.Ordinal).Count() == receipts.Count &&
        receipts.Select(receipt => receipt.OperationId).Distinct().Count() == receipts.Count;

    private static void ValidateRemovalIdentity(string accountId, Guid operationId, string expectedLocalGeneration)
    {
        if (!IsValidRemovalAccountId(accountId) || operationId == Guid.Empty ||
            !IsCanonicalGeneration(expectedLocalGeneration))
            throw new ArgumentException("Exact bounded account, operation, and local generation are required.");
    }

    private static bool IsValidRemovalAccountId(string? accountId) =>
        !string.IsNullOrWhiteSpace(accountId) && accountId.Length <= 4096 &&
        string.Equals(accountId.Trim(), accountId, StringComparison.Ordinal) &&
        !accountId.Any(char.IsControl);

    private static bool IsCanonicalGeneration(string? generation) =>
        Guid.TryParseExact(generation, "N", out var parsed) && parsed != Guid.Empty &&
        parsed.ToString("N") == generation;

    private async Task<ProfileDocumentPhysicalScope<FileStream>> AcquireProcessLockAsync(CancellationToken cancellationToken)
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux() ||
            OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst()))
            throw new PlatformNotSupportedException("Private contact-decision ownership is unavailable on this platform.");
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var streamOwner = ProfileDocumentPhysicalScope<FileStream>.Acquire(() => new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    FileShare.None, bufferSize: 1, FileOptions.Asynchronous | FileOptions.WriteThrough),
                    beforePhysicalRetirement: ProfileMutationDomain.CaptureCurrentLowerPhysicalRetirementGuard());
                var stream = streamOwner.Actual;
                try
                {
                    if (!OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(lockPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                        var result = OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst()
                            ? FlockAppleMobile(stream.SafeFileHandle, 2 | 4)
                            : FlockUnix(stream.SafeFileHandle, 2 | 4);
                        if (result != 0)
                            throw new IOException("Could not lock private contact decisions.", Marshal.GetLastPInvokeError());
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    return streamOwner;
                }
                catch (Exception body)
                {
                    await streamOwner.CloseFailedAcquisitionAsync(body, ordinaryCleanupWasIgnored: true);
                    throw;
                }
            }
            catch (IOException exception) when (IsLockContention(exception) && stopwatch.Elapsed < LockTimeout)
            {
                await Task.Delay(LockRetryDelay, cancellationToken);
            }
            catch (IOException exception) when (IsLockContention(exception))
            {
                throw new TimeoutException("Tapal could not safely lock private contact decisions. Retry after other Tapal instances finish.",
                    exception);
            }
        }
    }

    private static bool IsLockContention(IOException error)
    {
        var code = error.HResult & 0xffff;
        return OperatingSystem.IsWindows() ? code is 32 or 33 :
            OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst() ? code == 35 : code == 11;
    }

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int FlockUnix(SafeFileHandle file, int operation);

    [DllImport("__Internal", EntryPoint = "flock", SetLastError = true)]
    private static extern int FlockAppleMobile(SafeFileHandle file, int operation);

    private async Task WriteAsync(
        ContactMergeResolutionDocument document,
        CancellationToken cancellationToken)
    {
        await fileStore.SaveAsync(
            document,
            AppJsonSerializer.TypeInfo<ContactMergeResolutionDocument>(JsonOptions),
            cancellationToken);
    }
}
