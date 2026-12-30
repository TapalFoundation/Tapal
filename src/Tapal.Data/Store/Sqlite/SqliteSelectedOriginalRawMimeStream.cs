using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public Task<SelectedOriginalRawMimeStreamResult> StreamOriginalSelectedRawMimeAsync(
        SelectedOriginalMessageSource source, string rawPointerWitness,
        Stream unpublishedDestination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!IsValidSelectedOriginalMessageSource(source))
            return Task.FromResult(new SelectedOriginalRawMimeStreamResult(
                SelectedOriginalRawMimeStreamStatus.SelectionChanged, 0));
        return StreamSelectedOriginalRawMimeLegacyAsync(source.AccountId, source.MessageId,
            source.MessageLocalIncarnationToken, rawPointerWitness,
            unpublishedDestination, cancellationToken, source);
    }

    public Task<SelectedOriginalRawMimeStreamResult> StreamSelectedOriginalRawMimeAsync(
        string accountId, string messageId, string localIncarnationToken,
        string rawPointerWitness, Stream unpublishedDestination,
        CancellationToken cancellationToken) =>
        StreamSelectedOriginalRawMimeLegacyAsync(accountId, messageId, localIncarnationToken,
            rawPointerWitness, unpublishedDestination, cancellationToken, null);

    public Task<SelectedOriginalRawMimeBoundedStreamResult> StreamOriginalSelectedRawMimeBoundedAsync(
        SelectedOriginalRawMimeBoundedStreamRequest request,
        Stream unpublishedDestination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Source is null || request.Limits is null || !request.Limits.IsWithinSupportedBounds)
            return Task.FromResult(new SelectedOriginalRawMimeBoundedStreamResult(
                SelectedOriginalRawMimeBoundedStreamStatus.Unavailable, 0));
        return StreamSelectedOriginalRawMimeCoreAsync(request.Source.AccountId, request.Source.MessageId,
            request.Source.MessageLocalIncarnationToken, request.RawPointerWitness,
            unpublishedDestination, cancellationToken, request.Source, request);
    }

    // Result adaptation only: both old public routes still enter the same raw
    // core with null bounded policy. This adapter does no storage or cleanup.
    private async Task<SelectedOriginalRawMimeStreamResult> StreamSelectedOriginalRawMimeLegacyAsync(
        string accountId, string messageId, string localIncarnationToken,
        string rawPointerWitness, Stream unpublishedDestination,
        CancellationToken cancellationToken, SelectedOriginalMessageSource? originalSource)
    {
        var actual = await StreamSelectedOriginalRawMimeCoreAsync(accountId, messageId,
            localIncarnationToken, rawPointerWitness, unpublishedDestination,
            cancellationToken, originalSource, bounded: null);
        var status = actual.Status switch
        {
            SelectedOriginalRawMimeBoundedStreamStatus.Complete => SelectedOriginalRawMimeStreamStatus.Complete,
            SelectedOriginalRawMimeBoundedStreamStatus.AbsentPointer => SelectedOriginalRawMimeStreamStatus.AbsentPointer,
            SelectedOriginalRawMimeBoundedStreamStatus.SourceChanged => SelectedOriginalRawMimeStreamStatus.SelectionChanged,
            _ => throw new InvalidOperationException("The original raw stream returned an unsupported disposition.")
        };
        return new SelectedOriginalRawMimeStreamResult(status, actual.BytesWritten);
    }

    private async Task<SelectedOriginalRawMimeBoundedStreamResult> StreamSelectedOriginalRawMimeCoreAsync(
        string accountId,
        string messageId,
        string localIncarnationToken,
        string rawPointerWitness,
        Stream unpublishedDestination,
        CancellationToken cancellationToken, SelectedOriginalMessageSource? originalSource,
        SelectedOriginalRawMimeBoundedStreamRequest? bounded)
    {
        SelectedOriginalContentAdmission? admission = null;
        if (bounded is not null)
        {
            // Fresh per-call metadata counters, never credit from an earlier
            // content transaction. Fixed epoch/hash/formatting destinations are
            // charged even on a later refusal; there is no allocation/GC refund.
            admission = new SelectedOriginalContentAdmission(bounded.Limits);
            if (!admission.Charge(32, 4096))
                return new(SelectedOriginalRawMimeBoundedStreamStatus.LimitExceeded, 0);
            if (originalSource is null || !IsValidSelectedOriginalMessageSource(originalSource))
                return new(SelectedOriginalRawMimeBoundedStreamStatus.SourceChanged, 0);
            if (!IsValidSelectedRawPointerWitness(rawPointerWitness) ||
                !IsLowerHex(bounded.ExpectedDatabaseEpoch, 32))
                return new(SelectedOriginalRawMimeBoundedStreamStatus.Unavailable, 0);
            if (options.RequiredExistingProfile is { } selected &&
                !string.Equals(selected.DatabaseEpoch, bounded.ExpectedDatabaseEpoch, StringComparison.Ordinal))
                return new(SelectedOriginalRawMimeBoundedStreamStatus.SourceChanged, 0);
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        ArgumentNullException.ThrowIfNull(unpublishedDestination);
        if (!unpublishedDestination.CanWrite)
            throw new ArgumentException("The selected-original destination is not writable.",
                nameof(unpublishedDestination));
        if (!IsValidMessageIncarnation(localIncarnationToken))
            throw new InvalidOperationException("The selected message has no verified row incarnation.");
        if (!IsValidSelectedRawPointerWitness(rawPointerWitness))
            throw new ArgumentException("The selected raw-pointer witness is invalid.",
                nameof(rawPointerWitness));
        if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId))
            return new SelectedOriginalRawMimeBoundedStreamResult(
                SelectedOriginalRawMimeBoundedStreamStatus.SourceChanged, 0);
        // A valid witness comes from a prior selected reader on this store.
        // Do not run startup initialization here: it may create a blob key.
        if (!initialized)
            throw new InvalidOperationException("The selected message reader is not initialized.");

        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            // The retained-rule preview uses the same already-initialized,
            // existing-file/existing-key, read-only SQLCipher connection policy.
            // Redact its retention-specific or filesystem errors at this API seam.
            SqliteConnection connection;
            try
            {
                connection = await OpenRetentionPreviewConnectionAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (OutOfMemoryException)
            {
                throw;
            }
            catch (Exception)
            {
                throw new IOException("The selected-original mailbox could not be opened for reading.");
            }
            var readOnlyConnection = connection;
            await using var profilePhysical2 = RetainProfileSqlResource(readOnlyConnection);
            try
            {
                string rawStorageKey;
                {
                    var transaction = AcquireProfileSqlPhysicalResource(() => readOnlyConnection.BeginTransaction(deferred: true));
                    using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                    try
                    {
                        if (originalSource is not null &&
                            !await MatchesSelectedOriginalMessageSourceAsync(readOnlyConnection, transaction,
                                originalSource, cancellationToken))
                            return new SelectedOriginalRawMimeBoundedStreamResult(
                                SelectedOriginalRawMimeBoundedStreamStatus.SourceChanged, 0);
                        if (bounded is not null)
                        {
                            var identity = await ReadOriginalObservationIdentityAsync(
                                readOnlyConnection, transaction, cancellationToken);
                            if (identity is null)
                                return new(SelectedOriginalRawMimeBoundedStreamStatus.Unavailable, 0);
                            if (!string.Equals(identity.Value.Epoch, bounded.ExpectedDatabaseEpoch,
                                    StringComparison.Ordinal))
                                return new(SelectedOriginalRawMimeBoundedStreamStatus.SourceChanged, 0);
                            // Reuse the original same-snapshot admission before
                            // ANY summary/folder/To/Cc materializer. It deliberately
                            // over-admits bodies/children that this raw route never
                            // hydrates. These are conservative payload counters,
                            // not a hard heap/query-work or raw-byte bound.
                            var admitted = await AdmitSelectedOriginalContentAsync(readOnlyConnection,
                                transaction, originalSource!, admission!, cancellationToken);
                            if (admitted != SelectedOriginalMessageBoundedReadStatus.Complete)
                            {
                                var held = admitted switch
                                {
                                    SelectedOriginalMessageBoundedReadStatus.SourceChanged =>
                                        SelectedOriginalRawMimeBoundedStreamStatus.SourceChanged,
                                    SelectedOriginalMessageBoundedReadStatus.LimitExceeded =>
                                        SelectedOriginalRawMimeBoundedStreamStatus.LimitExceeded,
                                    SelectedOriginalMessageBoundedReadStatus.Unavailable =>
                                        SelectedOriginalRawMimeBoundedStreamStatus.Unavailable,
                                    SelectedOriginalMessageBoundedReadStatus.InvalidStoredProjection =>
                                        SelectedOriginalRawMimeBoundedStreamStatus.InvalidStoredProjection,
                                    _ => throw new InvalidOperationException("The original raw admission returned an unsupported disposition.")
                                };
                                return new(held, 0);
                            }
                        }
                        var summary = await ReadSummaryAsync(readOnlyConnection, messageId, cancellationToken, transaction);
                        if (summary is null ||
                            !string.Equals(summary.AccountId, accountId, StringComparison.Ordinal) ||
                            !string.Equals(summary.Id, messageId, StringComparison.Ordinal) ||
                            !string.Equals(summary.LocalIncarnationToken, localIncarnationToken, StringComparison.Ordinal))
                            return new SelectedOriginalRawMimeBoundedStreamResult(
                                SelectedOriginalRawMimeBoundedStreamStatus.SourceChanged, 0);

                        var currentKey = await ReadSelectedRawStorageKeyAsync(
                            readOnlyConnection, transaction, accountId, messageId, cancellationToken);
                        if (currentKey is null)
                            return new SelectedOriginalRawMimeBoundedStreamResult(
                                SelectedOriginalRawMimeBoundedStreamStatus.AbsentPointer, 0);
                        if (!string.Equals(FingerprintSelectedRawPointer(currentKey), rawPointerWitness,
                                StringComparison.Ordinal))
                            return new SelectedOriginalRawMimeBoundedStreamResult(
                                SelectedOriginalRawMimeBoundedStreamStatus.SourceChanged, 0);

                        rawStorageKey = currentKey;
                        await transaction.CommitAsync(cancellationToken);
                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                }

                // A caller must supply an unpublished private destination and discard
                // it on any failure. This method never publishes or retries by ID.
                long written;
                try
                {
                    written = await blobStore.CopySelectedOriginalRawMimeAsync(
                        rawStorageKey, unpublishedDestination,
                        bounded is null ? SelectedOriginalRawMimeLimits.MaximumArtifactBytes :
                            AccountBoundMailExportLimits.MaximumArtifactBytes, cancellationToken);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                           CryptographicException or NotSupportedException)
                {
                    // Do not pass a storage-key or destination pathname from an inner
                    // filesystem exception into the presentation layer.
                    throw new IOException("The selected original could not be streamed.");
                }
                return new SelectedOriginalRawMimeBoundedStreamResult(
                    SelectedOriginalRawMimeBoundedStreamStatus.Complete, written);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static string FingerprintSelectedRawPointer(string storageKey)
    {
        var keyBytes = Encoding.UTF8.GetBytes(storageKey);
        try
        {
            using var hashPhysicalScope = ProfilePhysicalResourceScope<IncrementalHash>.Create(
                () => IncrementalHash.CreateHash(HashAlgorithmName.SHA256), ProfileMutationDomain.CurrentPhysicalResources);
            var hash = hashPhysicalScope.Value;
            try
            {
                hash.AppendData("tapal:selected-raw-pointer:v1\0"u8);
                hash.AppendData(keyBytes);
                return Convert.ToHexStringLower(hash.GetHashAndReset());

            }
            catch (Exception physicalBodyFailure)
            { hashPhysicalScope.RecordBodyFailure(physicalBodyFailure); throw; }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }

    private static bool IsValidSelectedRawPointerWitness(string? witness) =>
        witness is { Length: 64 } && witness.All(static character =>
            character is >= '0' and <= '9' or >= 'a' and <= 'f');
}
