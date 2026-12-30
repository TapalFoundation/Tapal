using System.Globalization;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;
using Tapal.Data.Store.Blob;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private sealed record ConfirmedProviderLocation(RemoteMessageLocation Location, string? PendingOperationId, string? PendingDestinationPath);

    // These are transaction-local identity decisions, not retry tickets. In
    // particular, only PendingDestination identifies a destination scan that
    // may become useful after the MOVE barrier is resolved; the review reasons
    // must never be promoted to automatic rebinding or replay permission.
    private enum ProviderSnapshotDisposition
    {
        Applied,
        PendingDestination,
        ObsoleteOrConflictingRoute,
        ReviewPendingMove,
        ReviewUnverifiableEpoch,
        ReviewDerivedIdentityConflict,
        ReviewUnconfirmedRetainedIdentity,
        ReviewAbsentQueuedOperation
    }

    private sealed record ProviderSnapshotDecision(
        ProviderSnapshotDisposition Disposition,
        MailMessageSummary? Summary,
        string AccountId,
        RemoteMessageLocation ObservedLocation,
        string? CandidateMessageId)
    {
        internal static ProviderSnapshotDecision Applied(MailMessageSummary summary, RemoteMessageLocation location) =>
            new(ProviderSnapshotDisposition.Applied, summary, summary.AccountId, location, summary.Id);

        internal static ProviderSnapshotDecision Declined(ProviderSnapshotDisposition reason, string accountId,
            RemoteMessageLocation location, string? candidateMessageId)
        {
            if (reason == ProviderSnapshotDisposition.Applied)
                throw new ArgumentException("An applied identity is not a decline reason.", nameof(reason));
            return new(reason, null, accountId, location, candidateMessageId);
        }
    }

    public async Task<string?> FindProviderMessageLocalIdAsync(string accountId, RemoteMessageLocation location, CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            if (location.UidValidity is not > 0) return null;
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
        var command = CreateCommand(connection, """
            SELECT message_id FROM provider_message_aliases WHERE account_id = $accountId AND folder_provider_path = $folder
              AND provider_message_id = $uid AND uid_validity = $epoch;
            """);
                await using var profilePhysical3 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$accountId", accountId); AddParameter(command, "$folder", location.FolderProviderPath);
                    AddParameter(command, "$uid", location.ProviderMessageId); AddParameter(command, "$epoch", location.UidValidity);
                    return await command.ExecuteScalarAsync(cancellationToken) as string;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<ProviderSummaryIngestResult> UpsertProviderMessageSummariesAsync(
        IReadOnlyList<ProviderMessageSnapshot> messages, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var count = messages.Count;
        if (count < 0 || count > ProviderSummaryIngestResult.MaximumBatchSize)
            throw new ArgumentOutOfRangeException(nameof(messages), "The provider summary batch exceeds its bounded limit.");
        var captured = new ProviderMessageSnapshot[count];
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            captured[index] = messages[index] ?? throw new ArgumentException("A provider snapshot is missing.", nameof(messages));
        }
        // Keep the exact typed decisions in request order until this identity
        // transaction finishes. Only their neutral projection leaves the store.
        var decisions = new ProviderSnapshotDecision?[count];
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical4 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical4.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical5 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical6 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var applied = 0;
                    var notApplied = 0;
                    for (var index = 0; index < captured.Length; index++)
                    {
                        var snapshot = captured[index];
                        var decision = await ResolveProviderSnapshotAsync(connection, transaction, snapshot.Summary, snapshot.Location, cancellationToken);
                        if (decision.Disposition != ProviderSnapshotDisposition.Applied)
                        {
                            RequireExactDecline(decision, snapshot.Summary.AccountId, snapshot.Location);
                            decisions[index] = decision;
                            notApplied = checked(notApplied + 1);
                            continue;
                        }
                        var summary = decision.Summary ?? throw new InvalidOperationException("An applied provider identity has no message summary.");
                        if (!await UpsertSynchronizedSummaryAsync(connection, transaction, summary,
                                providerIdentityResolved: true, cancellationToken))
                        {
                            // The synchronization policy's sole false branch is an absent
                            // message with a still-active queued operation. Keep its exact
                            // account/route/epoch distinct from pending destination work.
                            if (!await ShouldSkipAbsentSummaryAsync(connection, transaction,
                                    summary.AccountId, summary.Id, cancellationToken))
                                throw new InvalidOperationException("A declined summary has no recognized queued-operation hold.");
                            var declined = ProviderSnapshotDecision.Declined(ProviderSnapshotDisposition.ReviewAbsentQueuedOperation,
                                snapshot.Summary.AccountId, snapshot.Location, summary.Id);
                            RequireExactDecline(declined, snapshot.Summary.AccountId, snapshot.Location);
                            decisions[index] = declined;
                            notApplied = checked(notApplied + 1);
                            continue;
                        }
                        await RefreshSynchronizedSummaryFtsAsync(connection, transaction, bulk: false, summary.Id, cancellationToken);
                        decisions[index] = decision;
                        applied = checked(applied + 1);
                    }
                    var outcomes = new ProviderSummaryIngestOutcome[count];
                    for (var index = 0; index < count; index++)
                        outcomes[index] = ToPublicOutcome(decisions[index] ??
                            throw new InvalidOperationException("A provider summary has no identity decision."));
                    var result = new ProviderSummaryIngestResult(applied, notApplied, outcomes);
                    await transaction.CommitAsync(cancellationToken);
                    return result;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<MailMessageSummary?> UpsertProviderMessageAsync(MailMessage message, RemoteMessageLocation location,
        string? rawMimeStorageKey, CancellationToken cancellationToken)
    {
        var captured = CaptureGenericMessageReferences(message, cancellationToken);
        message = captured.Message;
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical7 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical7.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical8 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical9 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var decision = await ResolveProviderSnapshotAsync(connection, transaction, message.Summary, location, cancellationToken);
                    if (decision.Disposition != ProviderSnapshotDisposition.Applied)
                    {
                        RequireExactDecline(decision, message.Summary.AccountId, location);
                        return null;
                    }
                    var summary = decision.Summary ?? throw new InvalidOperationException("An applied provider identity has no message summary.");
                    if (rawMimeStorageKey is not null && summary.Id != message.Summary.Id)
                        rawMimeStorageKey = $"raw/{AttachmentBlobStore.SafePathSegment(summary.Id)}.eml";
                    // Null preserves an existing raw pointer; a new row has none until publication succeeds.
                    if (rawMimeStorageKey is null)
                    {
                        var readRaw = CreateCommand(connection, "SELECT raw_mime_storage_key FROM messages WHERE id = $id;", transaction);
                        await using var profilePhysical10 = RetainProfileSqlResource(readRaw);
                        try
                        {
                            AddParameter(readRaw, "$id", summary.Id);
                            rawMimeStorageKey = await readRaw.ExecuteScalarAsync(cancellationToken) as string;

                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical10.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    captured = captured with { Message = message with { Summary = summary } };
                    await UpsertMessageCoreAsync(connection, transaction, captured.Message, rawMimeStorageKey, cancellationToken,
                        capturedSource: captured);
                    await transaction.CommitAsync(cancellationToken);
                    return summary;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical9.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<RemoteMessageLocation> ResolveProviderMessageLocationAsync(string accountId, string messageId,
        RemoteMessageLocation fallback, CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical11 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical11.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical12 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = await AcquireProfileSqlPhysicalResourceAsync(async () => (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken));
                await using var profilePhysical13 = RetainProfileSqlResource(transaction);
                try
                {
                    await ValidateProviderMessageAccountAsync(connection, transaction, accountId, messageId, cancellationToken);
                    await PreserveInitialProviderLocationAsync(connection, transaction, accountId, messageId, cancellationToken);
                    var confirmed = await ReadConfirmedProviderLocationAsync(connection, transaction, accountId, messageId, cancellationToken);
                    if (confirmed?.PendingOperationId is not null ||
                        (confirmed is { Location.UidValidity: null } &&
                         await ReadSummaryAsync(connection, messageId, cancellationToken, transaction) is not null))
                        throw new ProviderMessageLocationUncertainException(messageId);
                    await transaction.CommitAsync(cancellationToken);
                    return confirmed?.Location ?? fallback;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical13.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical12.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical11.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<bool> BeginClaimedProviderMoveAsync(QueuedMailOperation operation, string leaseOwner,
        RemoteMessageLocation source, string destinationFolderProviderPath, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (CaptureCompletionMoveOrigin(operation, leaseOwner) is { } owned)
            return await BeginOwnedCompletionProviderMoveAsync(owned, operation, leaseOwner, source,
                destinationFolderProviderPath, now, cancellationToken).ConfigureAwait(false);
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical14 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical14.EnterLifecycleExecution();
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(operation.MessageId);
            ArgumentException.ThrowIfNullOrWhiteSpace(destinationFolderProviderPath);
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical15 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                await using var profilePhysical16 = RetainProfileSqlResource(transaction);
                try
                {
                    if (!await HasProviderMoveLeaseAsync(connection, transaction, operation, leaseOwner, cancellationToken) ||
                        !await ProviderMoveDestinationMatchesAsync(connection, transaction, operation,
                            destinationFolderProviderPath, cancellationToken)) return false;
                    await ValidateProviderMessageAccountAsync(connection, transaction, operation.AccountId, operation.MessageId, cancellationToken);
                    await PreserveInitialProviderLocationAsync(connection, transaction, operation.AccountId, operation.MessageId, cancellationToken);
                    var confirmed = await ReadConfirmedProviderLocationAsync(connection, transaction, operation.AccountId, operation.MessageId, cancellationToken);
                    if (confirmed?.PendingOperationId is not null ||
                        (confirmed is { Location.UidValidity: null } &&
                         await ReadSummaryAsync(connection, operation.MessageId, cancellationToken, transaction) is not null))
                        throw new ProviderMessageLocationUncertainException(operation.MessageId);
                    if (confirmed is not null && !SameProviderLocation(confirmed.Location, source))
                        throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
                    await WriteConfirmedProviderLocationAsync(connection, transaction, operation.AccountId, operation.MessageId, source, cancellationToken);
                    await RememberProviderAliasAsync(connection, transaction, operation.AccountId, operation.MessageId, source, cancellationToken);
        await ExecuteNonQueryAsync(connection, """
            UPDATE provider_message_locations SET pending_operation_id = $operationId, pending_destination_path = $destination
            WHERE account_id = $accountId AND message_id = $messageId;
            """, cancellationToken, transaction, ("$operationId", operation.Id), ("$destination", destinationFolderProviderPath),
                        ("$accountId", operation.AccountId), ("$messageId", operation.MessageId));
                    await transaction.CommitAsync(cancellationToken);
                    OperationReplayCompletionFlight.RecordMoveIntentCommit(this, operation, leaseOwner, source, destinationFolderProviderPath);
                    return true;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical16.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical15.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical14.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private async Task<bool> BeginOwnedCompletionProviderMoveAsync(CompletionFlight owner, QueuedMailOperation operation,
        string leaseOwner, RemoteMessageLocation source, string destinationFolderProviderPath,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        Tapal.Core.Contracts.IProfileMutationExecution? lifeExecution = null; ProfileOwnedDatabaseLease? life = null; SqliteConnection? connection = null; SqliteTransaction? transaction = null;
        Exception? first = null; bool result = false;
        var priorDiagnostic = completionSqlFaultScope.Value;
        var diagnostic = new CompletionSqlFaultScope(owner);
        completionSqlFaultScope.Value = diagnostic;
        try
        {
            RequireCompletion(owner);
            life = await AcquireOperationLeaseAsync(cancellationToken).ConfigureAwait(false);
            lifeExecution = life.EnterExecution();
            ArgumentException.ThrowIfNullOrWhiteSpace(operation.MessageId);
            ArgumentException.ThrowIfNullOrWhiteSpace(destinationFolderProviderPath);
            // This NEW pre-wire intent keeps normal Ready/Initialize admission.
            // Only completion/abort of existing exact intent is privileged later.
            await InitializeCoreAsync(cancellationToken).ConfigureAwait(false);
            RequireCompletion(owner);
            connection = await OpenConnectionAsync(cancellationToken, owner.Record, owner.RecordRetirement).ConfigureAwait(false);
            diagnostic.Diagnostics.ThrowIfFailed();
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
            if (!await HasProviderMoveLeaseAsync(connection, transaction, operation, leaseOwner, cancellationToken) ||
            !await ProviderMoveDestinationMatchesAsync(connection, transaction, operation,
            destinationFolderProviderPath, cancellationToken)) { result = false; goto Retire; }
            await ValidateProviderMessageAccountAsync(connection, transaction, operation.AccountId, operation.MessageId, cancellationToken);
            await PreserveInitialProviderLocationAsync(connection, transaction, operation.AccountId, operation.MessageId, cancellationToken);
            var confirmed = await ReadConfirmedProviderLocationAsync(connection, transaction, operation.AccountId, operation.MessageId, cancellationToken);
            if (confirmed?.PendingOperationId is not null ||
            (confirmed is { Location.UidValidity: null } &&
            await ReadSummaryAsync(connection, operation.MessageId, cancellationToken, transaction) is not null))
            throw new ProviderMessageLocationUncertainException(operation.MessageId);
            if (confirmed is not null && !SameProviderLocation(confirmed.Location, source))
            throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
            await WriteConfirmedProviderLocationAsync(connection, transaction, operation.AccountId, operation.MessageId, source, cancellationToken);
            await RememberProviderAliasAsync(connection, transaction, operation.AccountId, operation.MessageId, source, cancellationToken);
            await ExecuteNonQueryAsync(connection, """
            UPDATE provider_message_locations SET pending_operation_id = $operationId, pending_destination_path = $destination
            WHERE account_id = $accountId AND message_id = $messageId;
            """, cancellationToken, transaction, ("$operationId", operation.Id), ("$destination", destinationFolderProviderPath),
            ("$accountId", operation.AccountId), ("$messageId", operation.MessageId));
            diagnostic.Diagnostics.ThrowIfFailed();
            await transaction.CommitAsync(cancellationToken);
            owner.MoveIntentSource = source; owner.MoveIntentDestination = destinationFolderProviderPath; owner.MoveIntentCommitted = true;
            result = true;
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); owner.Record(error); }
        finally
        {
            if (transaction is not null) try { await RetireProfileSqlResourceAsync(transaction).ConfigureAwait(false); } catch (Exception error) { first ??= error; owner.RecordRetirement(error); }
            if (connection is not null) try { await RetireProfileSqlResourceAsync(connection).ConfigureAwait(false); } catch (Exception error) { first ??= error; owner.RecordRetirement(error); }
            if (life is not null) try { lifeExecution?.Dispose(); lifeExecution = null; await life.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; owner.RecordRetirement(error); }
            completionSqlFaultScope.Value = priorDiagnostic;
        }
        Retire:
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        return result;
    }


    public async Task<bool> CompleteClaimedProviderMoveAsync(QueuedMailOperation operation, string leaseOwner,
        RemoteMessageLocation destination, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical17 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical17.EnterLifecycleExecution();
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(operation.MessageId);
            if (destination.UidValidity is not > 0 || !uint.TryParse(destination.ProviderMessageId, out var uid) || uid == 0)
                throw new ProviderMessageLocationUncertainException(operation.MessageId);
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical18 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                await using var profilePhysical19 = RetainProfileSqlResource(transaction);
                try
                {
                    var result = await CompleteClaimedProviderMoveCoreAsync(connection, transaction, operation, leaseOwner, destination, now, cancellationToken);
                    if (!result) return false;
                    await transaction.CommitAsync(cancellationToken);
                    return true;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical19.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical18.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical17.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<bool> CompleteClaimedProviderMoveCoreAsync(SqliteConnection connection, SqliteTransaction transaction,
        QueuedMailOperation operation, string leaseOwner, RemoteMessageLocation destination, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var messageId = operation.MessageId;
        if (destination.UidValidity is not > 0 || !uint.TryParse(destination.ProviderMessageId, out var uid) || uid == 0)
            throw new ProviderMessageLocationUncertainException(messageId ?? throw CompletionHeld());
        if (!await HasProviderMoveLeaseAsync(connection, transaction, operation, leaseOwner, cancellationToken)) return false;
        if (messageId is null) throw CompletionHeld();
        var confirmed = await ReadConfirmedProviderLocationAsync(connection, transaction, operation.AccountId, messageId, cancellationToken);
        if (confirmed?.PendingOperationId != operation.Id || confirmed.PendingDestinationPath != destination.FolderProviderPath)
            throw new ProviderMessageLocationUncertainException(messageId);
        await RememberProviderAliasAsync(connection, transaction, operation.AccountId, messageId, destination, cancellationToken);
        await WriteConfirmedProviderLocationAsync(connection, transaction, operation.AccountId, messageId, destination, cancellationToken);
        // If a subsequent optimistic move exists, its folder remains visible until its own replay.
        await ExecuteNonQueryAsync(connection, """
            UPDATE messages SET provider_message_id = $uid,
                folder_id = CASE WHEN EXISTS (
                    SELECT 1 FROM operation_queue AS later JOIN operation_queue AS current ON current.id = $operationId
                    WHERE later.account_id = $accountId AND later.message_id = $messageId
                      AND (later.kind IN ('Move', 'Restore', 'Archive') OR (later.kind = 'Delete'
                           AND CASE WHEN json_valid(later.payload) THEN COALESCE(json_extract(later.payload, '$.Permanent'), 1) = 0 ELSE 0 END))
                      AND later.status NOT IN ('completed', 'cancelled')
                      AND (later.created_at_utc > current.created_at_utc OR
                           (later.created_at_utc = current.created_at_utc AND later.rowid > current.rowid))
                ) THEN folder_id ELSE COALESCE((SELECT id FROM folders WHERE account_id = $accountId
                     AND provider_path = $folderPath LIMIT 1), folder_id) END
            WHERE id = $messageId AND account_id = $accountId;
            UPDATE provider_message_locations SET pending_operation_id = NULL, pending_destination_path = NULL
            WHERE account_id = $accountId AND message_id = $messageId;
            UPDATE operation_queue SET status = 'completed', last_attempt_at_utc = $now, last_error = NULL,
                available_at_utc = NULL, lease_owner = NULL, lease_expires_at_utc = NULL
            WHERE id = $operationId;
            """, cancellationToken, transaction, ("$uid", destination.ProviderMessageId), ("$folderPath", destination.FolderProviderPath),
            ("$accountId", operation.AccountId), ("$messageId", messageId), ("$operationId", operation.Id), ("$now", FormatInstant(now)));
        await RecalculateFolderCountsAsync(connection, operation.AccountId, cancellationToken, transaction);
        return true;
    }

    public async Task<bool> AbortClaimedProviderMoveAsync(QueuedMailOperation operation, string leaseOwner,
        RemoteMessageLocation source, string destinationFolderProviderPath, string reason,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical20 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical20.EnterLifecycleExecution();
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(operation.MessageId);
            ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
            ArgumentException.ThrowIfNullOrWhiteSpace(destinationFolderProviderPath);
            ArgumentException.ThrowIfNullOrWhiteSpace(reason);
            // Only the gateway's proof that no move was submitted permits this transition.
            // Unknown epochs must retain the same barrier as legacy unresolved identities.
            if (source.UidValidity is not > 0) return false;
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical21 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                await using var profilePhysical22 = RetainProfileSqlResource(transaction);
                try
                {
                    var result = await AbortClaimedProviderMoveCoreAsync(connection, transaction, operation, leaseOwner, source, destinationFolderProviderPath, reason, now, cancellationToken);
                    if (!result) return false;
                    await transaction.CommitAsync(cancellationToken);
                    return true;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical22.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical21.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical20.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<bool> AbortClaimedProviderMoveCoreAsync(SqliteConnection connection, SqliteTransaction transaction,
        QueuedMailOperation operation, string leaseOwner, RemoteMessageLocation source, string destinationFolderProviderPath, string reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (source.UidValidity is not > 0) return false;
        if (!await HasProviderMoveLeaseAsync(connection, transaction, operation, leaseOwner, cancellationToken)) return false;
        var messageId = operation.MessageId ?? throw CompletionHeld();
        var confirmed = await ReadConfirmedProviderLocationAsync(connection, transaction, operation.AccountId, messageId, cancellationToken);
        if (confirmed?.PendingOperationId != operation.Id ||
            confirmed.PendingDestinationPath != destinationFolderProviderPath || confirmed.Location != source) return false;

        // Release the intent and stop automatic replay together. Keep confirmed identity,
        // aliases and the optimistic local folder unchanged for explicit review/retry.
        await ExecuteNonQueryAsync(connection, """
            UPDATE provider_message_locations SET pending_operation_id = NULL, pending_destination_path = NULL
            WHERE account_id = $accountId AND message_id = $messageId;
            UPDATE operation_queue SET status = 'review_required',
                last_attempt_at_utc = COALESCE(last_attempt_at_utc, $now), last_error = $reason,
                available_at_utc = NULL, lease_owner = NULL, lease_expires_at_utc = NULL
            WHERE id = $operationId;
            """, cancellationToken, transaction, ("$accountId", operation.AccountId), ("$messageId", messageId),
            ("$operationId", operation.Id), ("$now", FormatInstant(now)), ("$reason", reason));
        return true;
    }

    private static async Task ValidateProviderMessageAccountAsync(SqliteConnection connection, SqliteTransaction transaction,
        string accountId, string messageId, CancellationToken cancellationToken)
    {
        var existing = await ReadSummaryAsync(connection, messageId, cancellationToken, transaction);
        if (existing is not null && existing.AccountId != accountId)
            throw new ProviderMessageLocationUncertainException(messageId);
    }

    private static async Task<bool> ProviderMoveDestinationMatchesAsync(
        SqliteConnection connection, SqliteTransaction transaction, QueuedMailOperation operation,
        string destinationFolderProviderPath, CancellationToken cancellationToken)
    {
        object payload;
        try { payload = ProviderNeutralMailOperationPayloads.Deserialize(operation, cancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException) { return false; }
        if (operation.Kind is MessageOperationKind.Move or MessageOperationKind.Restore &&
            payload is MoveMailOperation move)
            return string.Equals(move.DestinationFolderProviderPath, destinationFolderProviderPath,
                StringComparison.Ordinal);
        if (operation.Kind == MessageOperationKind.Archive && payload is ArchiveMailOperation archive)
            return string.Equals(archive.ArchiveFolderProviderPath, destinationFolderProviderPath,
                StringComparison.Ordinal);
        if (operation.Kind != MessageOperationKind.Delete ||
            payload is not DeleteMailOperation { Permanent: false }) return false;
        return await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM folders WHERE account_id = $accountId COLLATE BINARY
                AND kind = 'Trash' COLLATE BINARY
                AND provider_path = $destination COLLATE BINARY;
            """, cancellationToken, transaction,
            ("$accountId", operation.AccountId), ("$destination", destinationFolderProviderPath)) == 1;
    }

    private static async Task<bool> HasProviderMoveLeaseAsync(SqliteConnection connection, SqliteTransaction transaction,
        QueuedMailOperation operation, string leaseOwner, CancellationToken cancellationToken)
    {
        if (operation.CreationIdentity is not { } creationIdentity ||
            operation.ReplayLeaseExpiresAt is null || operation.LastAttemptAt is null ||
            operation.SerializedPayload is null ||
            operation.SerializedPayload.Length > MaximumClaimedProviderItemPayloadBytes)
            return false;
        try
        {
            RequireQueueCreationIdentityShape(creationIdentity, operation.AccountId);
            if (StrictReplayPayloadEncoding.GetByteCount(operation.SerializedPayload) > MaximumClaimedProviderItemPayloadBytes)
                return false;
        }
        catch (InvalidOperationException) { return false; }
        catch (System.Text.EncoderFallbackException) { return false; }
        // Capture expiry after the immediate writer transaction was acquired;
        // a caller-supplied timestamp cannot extend a stale low-level lease.
        var checkedAt = DateTimeOffset.UtcNow;
        var command = CreateCommand(connection, $"""
            SELECT COUNT(*) FROM operation_queue WHERE id = $id COLLATE BINARY
              AND account_id = $accountId COLLATE BINARY
              AND message_id = $messageId COLLATE BINARY
              AND account_id COLLATE BINARY <> $reservedAccount
              AND (SELECT COUNT(*) FROM messages AS stored_owner
                   WHERE stored_owner.id COLLATE BINARY = operation_queue.message_id
                     AND stored_owner.account_id COLLATE BINARY = operation_queue.account_id) = 1
              AND (SELECT COUNT(*) FROM messages AS supplied_owner
                   WHERE supplied_owner.id COLLATE BINARY = $messageId
                     AND supplied_owner.account_id COLLATE BINARY = operation_queue.account_id) = 1
              AND (kind IN ('Move', 'Restore', 'Archive') OR (kind = 'Delete'
                   AND CASE WHEN json_valid(payload) THEN COALESCE(json_extract(payload, '$.Permanent'), 1) = 0 ELSE 0 END))
              AND kind = $kind COLLATE BINARY AND payload = $payload COLLATE BINARY
              AND created_at_utc = $createdAt COLLATE BINARY
              AND attempt_count = $attemptCount
              AND last_attempt_at_utc = $lastAttemptAt COLLATE BINARY
              AND status = 'processing' AND lease_owner = $leaseOwner COLLATE BINARY
              AND lease_expires_at_utc > $now
              AND ({OrdinaryQueueCreationWitnessSql})
              AND ({QueueCreationIdentityExactMatchSql});
            """, transaction);
        await using var commandRetirementScope = RetireCompletionSqlResource(connection, command);
        try
        {
            AddParameter(command, "$id", operation.Id);
            AddParameter(command, "$accountId", operation.AccountId);
            AddParameter(command, "$messageId", operation.MessageId);
            AddLegacySampleQueueTransitionParameter(command);
            AddParameter(command, "$kind", operation.Kind.ToString());
            AddParameter(command, "$payload", operation.SerializedPayload);
            AddParameter(command, "$createdAt", FormatInstant(operation.CreatedAt));
            AddParameter(command, "$attemptCount", operation.AttemptCount);
            AddParameter(command, "$lastAttemptAt", FormatInstant(operation.LastAttemptAt.Value));
            AddParameter(command, "$leaseOwner", leaseOwner);
            // The replay runner may renew expiry without changing claim or owner.
            AddParameter(command, "$now", FormatInstant(checkedAt));
            AddQueueCreationIdentityParameters(command, creationIdentity);
            return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 1;
        }
        catch (Exception diagnosticError) { RecordCompletionSqlBodyFailure(connection, diagnosticError); throw; }
    }

    private static bool SameProviderLocation(RemoteMessageLocation left, RemoteMessageLocation right) =>
        left.FolderProviderPath == right.FolderProviderPath && left.ProviderMessageId == right.ProviderMessageId &&
        (left.UidValidity is null || right.UidValidity is null || left.UidValidity == right.UidValidity);

    private static async Task<ConfirmedProviderLocation?> ReadConfirmedProviderLocationAsync(SqliteConnection connection,
        SqliteTransaction transaction, string accountId, string messageId, CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, """
            SELECT folder_provider_path, provider_message_id, uid_validity, pending_operation_id, pending_destination_path
            FROM provider_message_locations WHERE account_id = $accountId AND message_id = $messageId;
            """, transaction);
        await using var commandRetirementScope = RetireCompletionSqlResource(connection, command);
        try
        {
            AddParameter(command, "$accountId", accountId);
            AddParameter(command, "$messageId", messageId);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var readerRetirementScope = RetireCompletionSqlResource(connection, reader);
            try
            {
                return await reader.ReadAsync(cancellationToken)
                    ? new(new(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : checked((uint)reader.GetInt64(2))),
                        reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4)) : null;
            }
            catch (Exception diagnosticError) { RecordCompletionSqlBodyFailure(connection, diagnosticError); throw; }
        }
        catch (Exception diagnosticError) { RecordCompletionSqlBodyFailure(connection, diagnosticError); throw; }
    }

    private static Task WriteConfirmedProviderLocationAsync(SqliteConnection connection, SqliteTransaction transaction,
        string accountId, string messageId, RemoteMessageLocation location, CancellationToken cancellationToken) =>
        ExecuteNonQueryAsync(connection, """
            INSERT INTO provider_message_locations(account_id, message_id, folder_provider_path, provider_message_id, uid_validity)
            VALUES($accountId, $messageId, $folder, $uid, $epoch)
            ON CONFLICT(account_id, message_id) DO UPDATE SET folder_provider_path = excluded.folder_provider_path,
                provider_message_id = excluded.provider_message_id, uid_validity = excluded.uid_validity;
            """, cancellationToken, transaction, ("$accountId", accountId), ("$messageId", messageId),
            ("$folder", location.FolderProviderPath), ("$uid", location.ProviderMessageId), ("$epoch", location.UidValidity));

    private static async Task RememberProviderAliasAsync(SqliteConnection connection, SqliteTransaction transaction,
        string accountId, string messageId, RemoteMessageLocation location, CancellationToken cancellationToken)
    {
        var existing = CreateCommand(connection, """
            SELECT message_id FROM provider_message_aliases WHERE account_id = $accountId AND folder_provider_path = $folder
              AND provider_message_id = $uid AND uid_validity = $epoch;
            """, transaction);
        await using var commandRetirementScope = RetireCompletionSqlResource(connection, existing);
        try
        {
            AddParameter(existing, "$accountId", accountId);
            AddParameter(existing, "$folder", location.FolderProviderPath);
            AddParameter(existing, "$uid", location.ProviderMessageId);
            AddParameter(existing, "$epoch", location.UidValidity ?? 0);
            var owner = await existing.ExecuteScalarAsync(cancellationToken) as string;
            if (owner is not null && owner != messageId) throw new ProviderMessageLocationUncertainException(messageId);
            await ExecuteNonQueryAsync(connection, """
                INSERT OR IGNORE INTO provider_message_aliases(account_id, folder_provider_path, provider_message_id, uid_validity, message_id)
                VALUES($accountId, $folder, $uid, $epoch, $messageId);
                """, cancellationToken, transaction, ("$accountId", accountId), ("$folder", location.FolderProviderPath),
                ("$uid", location.ProviderMessageId), ("$epoch", location.UidValidity ?? 0), ("$messageId", messageId));
        }
        catch (Exception diagnosticError) { RecordCompletionSqlBodyFailure(connection, diagnosticError); throw; }
    }

    private static async Task PreserveInitialProviderLocationAsync(SqliteConnection connection, SqliteTransaction transaction,
        string accountId, string messageId, CancellationToken cancellationToken)
    {
        // A retained row with a foreign or missing folder cannot authorize a
        // provider fallback, even when an older confirmed location already exists.
        // An absent message keeps the existing queue/fallback contract.
        {
            var ownership = CreateCommand(connection, """
                SELECT EXISTS(SELECT 1 FROM folders AS folder
                    WHERE folder.id = message.folder_id AND folder.account_id = message.account_id)
                FROM messages AS message WHERE message.id = $messageId AND message.account_id = $accountId;
                """, transaction);
            await using var ownershipCommandRetirementScope = RetireCompletionSqlResource(connection, ownership);
            try
            {
                AddParameter(ownership, "$messageId", messageId);
                AddParameter(ownership, "$accountId", accountId);
                var owned = await ownership.ExecuteScalarAsync(cancellationToken);
                if (owned is not null && Convert.ToInt64(owned, CultureInfo.InvariantCulture) != 1)
                    throw new ProviderMessageLocationUncertainException(messageId);
            }
            catch (Exception diagnosticError) { RecordCompletionSqlBodyFailure(connection, diagnosticError); throw; }
        }
        // This executes before optimistic relocation; never replace an already confirmed location.
        if (await ReadConfirmedProviderLocationAsync(connection, transaction, accountId, messageId, cancellationToken) is not null) return;
        var command = CreateCommand(connection, """
            SELECT folder.provider_path, message.provider_message_id FROM messages AS message
            JOIN folders AS folder ON folder.id = message.folder_id AND folder.account_id = message.account_id
            JOIN accounts AS account ON account.id = message.account_id AND account.provider_kind = 'ImapSmtp'
            WHERE message.account_id = $accountId AND message.id = $messageId
              AND folder.provider_path IS NOT NULL AND message.provider_message_id IS NOT NULL;
            """, transaction);
        await using var commandRetirementScope = RetireCompletionSqlResource(connection, command);
        try
        {
            AddParameter(command, "$accountId", accountId);
            AddParameter(command, "$messageId", messageId);
            RemoteMessageLocation? location = null;
            {
                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                await using var readerRetirementScope = RetireCompletionSqlResource(connection, reader);
                try
                {
                    if (await reader.ReadAsync(cancellationToken)) location = new(reader.GetString(0), reader.GetString(1));
                }
                catch (Exception diagnosticError) { RecordCompletionSqlBodyFailure(connection, diagnosticError); throw; }
            }
            if (location is null) return;
            await WriteConfirmedProviderLocationAsync(connection, transaction, accountId, messageId, location, cancellationToken);
            await RememberProviderAliasAsync(connection, transaction, accountId, messageId, location, cancellationToken);
        }
        catch (Exception diagnosticError) { RecordCompletionSqlBodyFailure(connection, diagnosticError); throw; }
    }

    private static void RequireExactDecline(ProviderSnapshotDecision decision, string accountId, RemoteMessageLocation location)
    {
        if (decision.Disposition is ProviderSnapshotDisposition.Applied || decision.Summary is not null ||
            decision.AccountId != accountId || decision.ObservedLocation != location ||
            (decision.Disposition == ProviderSnapshotDisposition.PendingDestination
                ? decision.CandidateMessageId is not null : decision.CandidateMessageId is null))
            throw new InvalidOperationException("A declined provider identity did not retain its exact observed account and route.");
    }

    private static ProviderSummaryIngestOutcome ToPublicOutcome(ProviderSnapshotDecision decision) =>
        decision.Disposition switch
        {
            ProviderSnapshotDisposition.Applied when decision.Summary is not null => ProviderSummaryIngestOutcome.Applied,
            ProviderSnapshotDisposition.PendingDestination or ProviderSnapshotDisposition.ObsoleteOrConflictingRoute or
                ProviderSnapshotDisposition.ReviewPendingMove or ProviderSnapshotDisposition.ReviewUnverifiableEpoch or
                ProviderSnapshotDisposition.ReviewDerivedIdentityConflict or ProviderSnapshotDisposition.ReviewUnconfirmedRetainedIdentity or
                ProviderSnapshotDisposition.ReviewAbsentQueuedOperation when decision.Summary is null => ProviderSummaryIngestOutcome.NotApplied,
            _ => throw new InvalidOperationException("A provider identity decision is incomplete or unsupported.")
        };

    private static async Task RequireNoLegacySampleProviderSnapshotTargetAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId,
        string messageId, CancellationToken cancellationToken)
    {
        if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId) ||
            await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM messages
                    WHERE id = $id COLLATE BINARY
                      AND account_id = $reserved COLLATE BINARY);
                """, cancellationToken, transaction,
                ("$id", messageId),
                ("$reserved", LegacySampleMailboxIdentity.AccountId)) != 0)
            throw new InvalidOperationException(
                "Legacy sample mail identity needs explicit recovery review. No provider snapshot was applied.");
    }

    private async Task<ProviderSnapshotDecision> ResolveProviderSnapshotAsync(SqliteConnection connection, SqliteTransaction transaction,
        MailMessageSummary incoming, RemoteMessageLocation location, CancellationToken cancellationToken, FutureRoutingInputAdmission? bounded = null)
    {
        ProviderSnapshotDecision Decline(ProviderSnapshotDisposition reason, string? candidateMessageId = null) =>
            ProviderSnapshotDecision.Declined(reason, incoming.AccountId, location, candidateMessageId);
        await RequireNoLegacySampleProviderSnapshotTargetAsync(connection, transaction,
            incoming.AccountId, incoming.Id, cancellationToken);
        // A supported account deletion can remove the live source alias and
        // location while retaining a separated MOVE intent. Decline that exact
        // old source observation before any route write, so its anti-rebind
        // trigger remains a last-resort guard instead of aborting this batch.
        // A previously unknown epoch matches only another unknown epoch; a
        // later positive UIDVALIDITY remains a distinct provider identity.
        {
            var separatedSource = CreateCommand(connection, """
            SELECT message_id FROM imap_destination_scan_intents
            WHERE account_id IS $accountId AND source_folder_path IS $folder
              AND source_uid IS $uid AND source_uid_validity IS $epoch
            LIMIT 1;
            """, transaction);
            await using var profilePhysical23 = RetainProfileSqlResource(separatedSource);
            try
            {
                AddParameter(separatedSource, "$accountId", incoming.AccountId);
                AddParameter(separatedSource, "$folder", location.FolderProviderPath);
                AddParameter(separatedSource, "$uid", location.ProviderMessageId);
                AddParameter(separatedSource, "$epoch", location.UidValidity);
                if(bounded is null)
                {
                    if(await separatedSource.ExecuteScalarAsync(cancellationToken) is string separatedMessageId)
                        return Decline(ProviderSnapshotDisposition.ReviewPendingMove,separatedMessageId);
                }
                else
                {
                    var separated=await bounded.ReadIdentityAsync(separatedSource,cancellationToken).ConfigureAwait(false);
                    if(!separated.Admitted) return Decline(ProviderSnapshotDisposition.ReviewUnconfirmedRetainedIdentity);
                    if(separated.Value is not null) return Decline(ProviderSnapshotDisposition.ReviewPendingMove,separated.Value);
                }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical23.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        var alias = CreateCommand(connection, """
            SELECT message_id FROM provider_message_aliases WHERE account_id = $accountId AND folder_provider_path = $folder
              AND provider_message_id = $uid AND uid_validity = $epoch LIMIT 1;
            """, transaction);
        await using var profilePhysical24 = RetainProfileSqlResource(alias);
        try
        {
            AddParameter(alias, "$accountId", incoming.AccountId); AddParameter(alias, "$folder", location.FolderProviderPath);
            AddParameter(alias, "$uid", location.ProviderMessageId); AddParameter(alias, "$epoch", location.UidValidity ?? 0);
            string? aliasId;
            if(bounded is null) aliasId=await alias.ExecuteScalarAsync(cancellationToken) as string;
            else
            {
                var observedAlias=await bounded.ReadIdentityAsync(alias,cancellationToken).ConfigureAwait(false);
                if(!observedAlias.Admitted) return Decline(ProviderSnapshotDisposition.ReviewUnconfirmedRetainedIdentity);
                aliasId=observedAlias.Value;
            }
            if (aliasId is null)
            {
                // A concurrent sync can observe the copied destination before MOVE's
                // acknowledgement supplies COPYUID. Do not give that unknown UID a
                // competing local identity. Known aliases can still refresh, and the
                // next sync backfills deferred messages after the move is resolved.
            var pendingDestination = CreateCommand(connection, """
                SELECT 1 FROM provider_message_locations WHERE account_id = $accountId
                  AND pending_operation_id IS NOT NULL AND pending_destination_path = $folder LIMIT 1;
                """, transaction);
                await using var profilePhysical25 = RetainProfileSqlResource(pendingDestination);
                try
                {
                    AddParameter(pendingDestination, "$accountId", incoming.AccountId);
                    AddParameter(pendingDestination, "$folder", location.FolderProviderPath);
                    if (await pendingDestination.ExecuteScalarAsync(cancellationToken) is not null)
                        return Decline(ProviderSnapshotDisposition.PendingDestination);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical25.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            var stableId = aliasId ?? incoming.Id;
            if (!string.Equals(stableId, incoming.Id, StringComparison.Ordinal))
                await RequireNoLegacySampleProviderSnapshotTargetAsync(connection, transaction,
                    incoming.AccountId, stableId, cancellationToken);
            ConfirmedProviderLocation? confirmed;
            if(bounded is null)
                confirmed = await ReadConfirmedProviderLocationAsync(connection, transaction, incoming.AccountId, stableId, cancellationToken);
            else
            {
                var observedLocation=await bounded.ReadLocationAsync(connection,transaction,incoming.AccountId,stableId,cancellationToken).ConfigureAwait(false);
                if(!observedLocation.Admitted) return Decline(ProviderSnapshotDisposition.ReviewUnconfirmedRetainedIdentity,stableId);
                confirmed=observedLocation.Value;
            }
            if (confirmed is not null)
            {
                if (confirmed.PendingOperationId is not null || confirmed.PendingDestinationPath is not null)
                    return Decline(ProviderSnapshotDisposition.ReviewPendingMove, stableId);
                // An old source response arriving after MOVE must not resurrect that row or reset its UID.
                if (confirmed.Location.FolderProviderPath != location.FolderProviderPath ||
                    confirmed.Location.ProviderMessageId != location.ProviderMessageId)
                    return Decline(ProviderSnapshotDisposition.ObsoleteOrConflictingRoute, stableId);
                if (confirmed.Location.UidValidity != location.UidValidity)
                {
                    if (location.UidValidity is not > 0)
                        return Decline(ProviderSnapshotDisposition.ReviewUnverifiableEpoch, stableId);
                    // The server reused a UID after an epoch reset. Keep the prior row's identity distinct.
                    stableId = incoming.Id + "-uidvalidity-" + location.UidValidity.Value.ToString(CultureInfo.InvariantCulture);
                    if(bounded is not null && !Tapal.Core.Domain.MailFutureRoutingLedgerStorageFormat.IsSupportedReference(stableId,1000))
                        return Decline(ProviderSnapshotDisposition.ReviewDerivedIdentityConflict);
                    if(bounded is null)
                        confirmed = await ReadConfirmedProviderLocationAsync(connection, transaction, incoming.AccountId, stableId, cancellationToken);
                    else
                    {
                        var observedLocation=await bounded.ReadLocationAsync(connection,transaction,incoming.AccountId,stableId,cancellationToken).ConfigureAwait(false);
                        if(!observedLocation.Admitted) return Decline(ProviderSnapshotDisposition.ReviewUnconfirmedRetainedIdentity,stableId);
                        confirmed=observedLocation.Value;
                    }
                    // The derived ID may already exist. It is not permission to
                    // rebind that row to a different route or an uncertain epoch.
                    if (confirmed is not null && (confirmed.Location.UidValidity is not > 0 ||
                        confirmed.Location.FolderProviderPath != location.FolderProviderPath ||
                        confirmed.Location.ProviderMessageId != location.ProviderMessageId ||
                        confirmed.Location.UidValidity != location.UidValidity))
                        return Decline(ProviderSnapshotDisposition.ReviewDerivedIdentityConflict, stableId);
                }
                if (confirmed?.PendingOperationId is not null || confirmed?.PendingDestinationPath is not null)
                    return Decline(ProviderSnapshotDisposition.ReviewPendingMove, stableId);
            }
            if(bounded is not null && !await bounded.AdmitSummaryAsync(connection,transaction,incoming.AccountId,stableId,cancellationToken).ConfigureAwait(false))
                return Decline(ProviderSnapshotDisposition.ReviewUnconfirmedRetainedIdentity,stableId);
            var existing = await ReadSummaryAsync(connection, stableId, cancellationToken, transaction);
            if (existing is not null && existing.AccountId != incoming.AccountId)
                throw new ProviderMessageLocationUncertainException(stableId);
            // Missing confirmation is not authority to rebind retained content.
            if (existing is not null && confirmed is null &&
            await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM messages WHERE id = $messageId
                    AND provider_message_id IS NOT $providerId
                    AND (provider_message_id IS NOT NULL OR content_publication_token IS NOT NULL));
                """, cancellationToken, transaction, ("$messageId", stableId),
                    ("$providerId", location.ProviderMessageId)) != 0)
                return Decline(ProviderSnapshotDisposition.ReviewUnconfirmedRetainedIdentity, stableId);
            if (existing is null && await ShouldSkipAbsentSummaryAsync(connection, transaction, incoming.AccountId, stableId, cancellationToken))
                return Decline(ProviderSnapshotDisposition.ReviewAbsentQueuedOperation, stableId);
            var mapped = incoming with { Id = stableId, ProviderMessageId = location.ProviderMessageId };
            if (existing is not null)
            {
            var pending = CreateCommand(connection, """
                SELECT kind FROM operation_queue WHERE account_id = $accountId AND message_id = $messageId
                  AND status IN ('pending', 'paused', 'processing', 'review_required', 'conflict');
                """, transaction);
                await using var profilePhysical26 = RetainProfileSqlResource(pending);
                try
                {
                    AddParameter(pending, "$accountId", incoming.AccountId); AddParameter(pending, "$messageId", stableId);
                    var kinds = new HashSet<string>(StringComparer.Ordinal);
                    {
                        var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await pending.ExecuteReaderAsync(cancellationToken));
                        await using var profilePhysical27 = RetainProfileSqlResource(reader);
                        try
                        {
                            while (await reader.ReadAsync(cancellationToken)) kinds.Add(reader.GetString(0));
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical27.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    mapped = mapped with
                    {
                        FolderId = kinds.Overlaps(["Move", "Restore", "Archive", "Delete"]) ? existing.FolderId : mapped.FolderId,
                        IsRead = kinds.Overlaps(["MarkRead", "MarkUnread"]) ? existing.IsRead : mapped.IsRead,
                        IsFlagged = kinds.Overlaps(["Flag", "Unflag"]) ? existing.IsFlagged : mapped.IsFlagged
                    };

                }
                catch (Exception profileBodyFailure)
                {profilePhysical26.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            await WriteConfirmedProviderLocationAsync(connection, transaction, incoming.AccountId, stableId, location, cancellationToken);
            await RememberProviderAliasAsync(connection, transaction, incoming.AccountId, stableId, location, cancellationToken);
            return ProviderSnapshotDecision.Applied(mapped, location);

        }
        catch (Exception profileBodyFailure)
        {profilePhysical24.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }
}
