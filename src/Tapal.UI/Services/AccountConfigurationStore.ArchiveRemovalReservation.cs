using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

/// <summary>
/// Configuration-side same-ID fence for a local archive that has no configured
/// profile. It is a recovery hold, not evidence that SQL or file cleanup finished.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LocalArchiveRemovalReservation(
    string AccountId,
    Guid OperationId,
    string LocalGeneration,
    string? AccountIncarnationId,
    MailProviderKind ProviderKind,
    string PrimaryAddress,
    DateTimeOffset BeganAtUtc);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record LocalArchiveRemovalReservationDocument(
    int SchemaVersion,
    IReadOnlyList<LocalArchiveRemovalReservation> Reservations);

public sealed partial class AccountConfigurationStore
{
    private const int ArchiveReservationSchemaVersion = 1;
    private const int MaxArchiveReservationFileBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Publish the absent-profile half of a reviewed archive-removal operation.
    /// SaveAsync checks this document under the same cross-process configuration
    /// lock before publishing a new profile. A crash before SQL Begin leaves an
    /// explicit reservation for exact-operation retry instead of exposing the ID.
    /// </summary>
    public Task<LocalArchiveRemovalReservation> BeginLocalArchiveRemovalReservationAsync(
        LocalArchiveRemovalReservation requested, ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => BeginLocalArchiveRemovalReservationAsyncProfileDocumentCore1(requested, owner, cancellationToken), cancellationToken);

    private async Task<LocalArchiveRemovalReservation> BeginLocalArchiveRemovalReservationAsyncProfileDocumentCore1(
        LocalArchiveRemovalReservation requested, ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requested);
        ArgumentNullException.ThrowIfNull(owner);
        if (!ArchiveReservationIsValid(requested))
            throw new ArgumentException("An exact bounded archive-removal identity is required.", nameof(requested));
        using var operation = owner.RetainOperation(Writer, requested.AccountId);

        // First inspect only configuration state. An exact retry must bypass
        // ordinary SQL observation, which is suppressed after SQL Begin.
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                await RequireNoConfiguredArchiveOwnerUnlockedAsync(requested.AccountId, cancellationToken);
                var document = await ReadArchiveReservationsUnlockedAsync(cancellationToken);
                if (FindMatchingArchiveReservationOrThrow(document, requested) is { } existing)
                    return existing;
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

        // Never hold the configuration file lock across a SQL observation.
        // A direct SQL mutation after this read is caught by the service's
        // transaction-local reviewed-identity check in SQL Begin; a failed
        // Begin leaves this reservation held for recovery.
        if (writerStore is not IAccountRemovalGenerationStore removalStore)
            throw new NotSupportedException("Archive reservation requires a durable local account generation.");
        var local = await removalStore.ObserveAccountRemovalAsync(requested.AccountId, cancellationToken);
        if (local?.LocalData.AccountExists != true ||
            local.LocalGeneration != requested.LocalGeneration ||
            local.Account.AccountIncarnationId != requested.AccountIncarnationId ||
            local.Account.ProviderKind != requested.ProviderKind ||
            !string.Equals(local.Account.PrimaryAddress, requested.PrimaryAddress,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The reviewed local archive changed before configuration reservation.");

        // Serialize with SaveAsync and a competing archive admission. Recheck
        // both profile and reservation after the unlocked SQL observation.
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                await RequireNoConfiguredArchiveOwnerUnlockedAsync(requested.AccountId, cancellationToken);
                var document = await ReadArchiveReservationsUnlockedAsync(cancellationToken);
                if (FindMatchingArchiveReservationOrThrow(document, requested) is { } existing)
                    return existing;
                if (document.Reservations.Count >= 4096)
                    throw new InvalidOperationException(
                        "The archive-removal reservation document is full; no new operation was admitted.");
                var admitted = requested with { BeganAtUtc = DateTimeOffset.UtcNow };
                await archiveRemovalReservationStore.SaveAsync(
                    document with { Reservations = document.Reservations.Append(admitted).ToArray() },
                    AppJsonSerializer.TypeInfo<LocalArchiveRemovalReservationDocument>(JsonOptions),
                    cancellationToken, MaxArchiveReservationFileBytes);
                return admitted;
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

    private async Task RequireNoConfiguredArchiveOwnerUnlockedAsync(
        string accountId, CancellationToken cancellationToken)
    {
        var configuration = await ReadDocumentUnlockedAsync(cancellationToken);
        RequireNoTerminalReceipt(configuration, accountId);
        if (configuration.Accounts.Any(account =>
                string.Equals(account.AccountId, accountId, StringComparison.Ordinal)))
            throw new InvalidOperationException("A configured account now owns this archive ID.");
    }

    private static LocalArchiveRemovalReservation? FindMatchingArchiveReservationOrThrow(
        LocalArchiveRemovalReservationDocument document, LocalArchiveRemovalReservation requested)
    {
        var existing = document.Reservations.FirstOrDefault(item =>
            item.AccountId == requested.AccountId || item.OperationId == requested.OperationId);
        if (existing is not null &&
            (existing.AccountId != requested.AccountId ||
             existing.OperationId != requested.OperationId ||
             existing.LocalGeneration != requested.LocalGeneration ||
             existing.AccountIncarnationId != requested.AccountIncarnationId ||
             existing.ProviderKind != requested.ProviderKind ||
             !string.Equals(existing.PrimaryAddress, requested.PrimaryAddress,
                 StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Another archive-removal operation owns this account ID or operation ID.");
        return existing;
    }

    public Task<LocalArchiveRemovalReservation?> ObserveLocalArchiveRemovalReservationAsync(
        string accountId, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ObserveLocalArchiveRemovalReservationAsyncProfileDocumentCore2(accountId, cancellationToken), cancellationToken);

    private async Task<LocalArchiveRemovalReservation?> ObserveLocalArchiveRemovalReservationAsyncProfileDocumentCore2(
        string accountId, CancellationToken cancellationToken)
    {
        if (!IsBoundedArchiveAccountId(accountId))
            throw new ArgumentException("A bounded archive account ID is required.", nameof(accountId));
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                var document = await ReadArchiveReservationsUnlockedAsync(cancellationToken);
                return document.Reservations.FirstOrDefault(item => item.AccountId == accountId);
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

    private async Task RequireNoArchiveRemovalReservationUnlockedAsync(
        string accountId, CancellationToken cancellationToken)
    {
        var document = await ReadArchiveReservationsUnlockedAsync(cancellationToken);
        if (document.Reservations.Any(item => item.AccountId == accountId))
            throw new InvalidOperationException(
                "This account ID is reserved by a durable local-archive removal operation.");
    }

    private async Task<LocalArchiveRemovalReservationDocument> ReadArchiveReservationsUnlockedAsync(
        CancellationToken cancellationToken) =>
        await archiveRemovalReservationStore.LoadAsync(
            AppJsonSerializer.TypeInfo<LocalArchiveRemovalReservationDocument>(JsonOptions),
            ArchiveReservationDocumentIsValid, legacyMigration: null,
            cancellationToken, MaxArchiveReservationFileBytes,
            rawJsonValidator: json => RequireUniqueArchiveReservationMembers(json, cancellationToken)) ??
        new LocalArchiveRemovalReservationDocument(ArchiveReservationSchemaVersion, []);

    // The Web serializer binds member names case-insensitively. Inspect raw
    // envelope and payload JSON before a duplicate known member can collapse
    // to one value during binding or be erased by a later publication.
    private static void RequireUniqueArchiveReservationMembers(
        ReadOnlyMemory<byte> json, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var documentOwner = ProfileDocumentPhysicalScope<JsonDocument>.Acquire(() => JsonDocument.Parse(json));
        var document = documentOwner.Actual;
        try
        {
            RequireUniqueArchiveReservationMembers(document.RootElement, cancellationToken);
            RequireKnownArchiveReservationEnvelopeMembers(document.RootElement, cancellationToken);
        }
        catch (Exception documentBodyFailure)
        {
            documentOwner.RecordBodyFailure(documentBodyFailure);
            throw;
        }
    }

    // Only an outer object with a modeled envelope member is an envelope
    // candidate. Legacy plaintext reservations have schemaVersion and
    // reservations, so they retain their existing typed-validation path.
    private static void RequireKnownArchiveReservationEnvelopeMembers(
        JsonElement root, CancellationToken cancellationToken)
    {
        if (root.ValueKind != JsonValueKind.Object) return;
        var known = AppJsonSerializer.TypeInfo<EncryptedPrivateJsonDocument>(JsonOptions)
            .Properties.Select(property => property.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hasEnvelopeMember = false;
        var hasUnknownMember = false;
        foreach (var property in root.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (known.Contains(property.Name))
                hasEnvelopeMember = true;
            else
                hasUnknownMember = true;
        }
        if (hasEnvelopeMember && hasUnknownMember)
            throw new InvalidDataException(
                "The archive-removal reservation envelope contains an unknown JSON member and was left unchanged.");
    }

    private static void RequireUniqueArchiveReservationMembers(
        JsonElement value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in value.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!names.Add(property.Name))
                    throw new InvalidDataException(
                        "The archive-removal reservation document contains duplicate JSON members and was left unchanged.");
                RequireUniqueArchiveReservationMembers(property.Value, cancellationToken);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                RequireUniqueArchiveReservationMembers(item, cancellationToken);
        }
    }

    private static bool ArchiveReservationDocumentIsValid(LocalArchiveRemovalReservationDocument document) =>
        document.SchemaVersion == ArchiveReservationSchemaVersion &&
        document.Reservations is { Count: <= 4096 } reservations &&
        reservations.All(item => item is not null && ArchiveReservationIsValid(item)) &&
        reservations.Select(item => item.AccountId).Distinct(StringComparer.Ordinal).Count() == reservations.Count &&
        reservations.Select(item => item.OperationId).Distinct().Count() == reservations.Count;

    private static bool ArchiveReservationIsValid(LocalArchiveRemovalReservation reservation) =>
        IsBoundedArchiveAccountId(reservation.AccountId) &&
        reservation.OperationId != Guid.Empty &&
        IsCanonicalNonemptyGuid(reservation.LocalGeneration) &&
        (reservation.AccountIncarnationId is null || IsCanonicalNonemptyGuid(reservation.AccountIncarnationId)) &&
        Enum.IsDefined(reservation.ProviderKind) &&
        !string.IsNullOrWhiteSpace(reservation.PrimaryAddress) &&
        reservation.PrimaryAddress.Length <= 4096 &&
        reservation.PrimaryAddress.Trim() == reservation.PrimaryAddress &&
        !reservation.PrimaryAddress.Any(char.IsControl) &&
        reservation.BeganAtUtc.Offset == TimeSpan.Zero;

    private static bool IsBoundedArchiveAccountId(string? accountId) =>
        !string.IsNullOrWhiteSpace(accountId) && accountId.Length <= 4096 &&
        accountId.Trim() == accountId && !accountId.Any(char.IsControl);
}
