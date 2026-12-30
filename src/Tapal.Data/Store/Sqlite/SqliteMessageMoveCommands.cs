using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public Task<string> ApplyMessageMoveOperationAsync(
        QueuedMailOperation operation, string destinationFolderId, CancellationToken cancellationToken) =>
        Task.FromException<string>(new InvalidOperationException(
            "Message-move queue creation requires a retained selected-account admission."));

    public Task<string> ApplyMessageMoveOperationAsync(
        QueuedMailOperation operation, string destinationFolderId,
        IQueueCreationIdentityAdmission admission, CancellationToken cancellationToken) =>
        ApplyMessageMoveOperationCoreAsync(operation, destinationFolderId,
            admission, expectedLocalIncarnationToken: null, expectedRoute: null,
            expectedAccountIncarnationId: null, expectedPlacementGeneration: null,
            expectedProviderKind: null, expectedLocalAccountGeneration: null,
            onCommitted: null, cancellationToken: cancellationToken);

    private async Task<string> ApplyMessageMoveOperationCoreAsync(
        QueuedMailOperation operation, string destinationFolderId,
        IQueueCreationIdentityAdmission admission, string? expectedLocalIncarnationToken,
        MessageMoveExpectedRoute? expectedRoute, string? expectedAccountIncarnationId,
        string? expectedPlacementGeneration, MailProviderKind? expectedProviderKind,
        string? expectedLocalAccountGeneration,
        Action<string, string?, string?, string?, RemoteMessageLocation?>? onCommitted,
        CancellationToken cancellationToken,
        OriginalMailingListCleaningExpectation? expectedCleaning = null,
        OriginalCleaningOutputAdmission? cleaningOutput = null,
        OriginalMailingListFrozenMoveExpectation? expectedFrozen = null,
        IRetainedOriginalCleaningBatchOperation? retainedFrozen = null,
        SubscriptionActionTransaction? subscription = null)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(admission);
        var issuer = Volatile.Read(ref boundQueueCreationIdentityIssuer) ??
            throw new InvalidOperationException("This mail store has no bound queue identity issuer.");
        using var retained = issuer.RetainOperation(admission, operation.AccountId);
        if (admission.Identity != operation.CreationIdentity)
            throw new InvalidOperationException("The live move admission differs from the requested operation.");
        ValidateFreshMessageOperation(operation, cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationFolderId);
        RemoteMessageLocation location;
        string? expectedDestinationPath = null;
        switch (operation.Kind)
        {
            case MessageOperationKind.Move:
            case MessageOperationKind.Restore:
                var move = ProviderNeutralMailOperationPayloads.Deserialize<MoveMailOperation>(operation);
                location = move.Message;
                expectedDestinationPath = move.DestinationFolderProviderPath;
                break;
            case MessageOperationKind.Archive:
                var archive = ProviderNeutralMailOperationPayloads.Deserialize<ArchiveMailOperation>(operation);
                location = archive.Message;
                expectedDestinationPath = archive.ArchiveFolderProviderPath;
                break;
            case MessageOperationKind.Delete:
                var trash = ProviderNeutralMailOperationPayloads.Deserialize<DeleteMailOperation>(operation);
                if (trash.Permanent) throw InvalidPayload();
                location = trash.Message;
                break;
            default:
                throw InvalidPayload();
        }
        RequireMessageCommandLocation(location);
        if (operation.Kind != MessageOperationKind.Delete && string.IsNullOrWhiteSpace(expectedDestinationPath))
            throw InvalidPayload();

        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                await using var profilePhysical3 = RetainProfileSqlResource(transaction);
                try
                {
                    var summary = expectedCleaning is null
                        ? await ReadSummaryAsync(connection, operation.MessageId!, cancellationToken, transaction)
                        : await MatchOriginalCleaningMoveAsync(connection, transaction, expectedCleaning,
                            cleaningOutput!, operation.AccountId, operation.MessageId!, destinationFolderId,
                            expectedLocalIncarnationToken!, expectedProviderKind,
                            expectedLocalAccountGeneration, cancellationToken);
                    if (summary is null || !string.Equals(summary.AccountId, operation.AccountId, StringComparison.Ordinal))
                    {
                        if (expectedLocalIncarnationToken is not null)
                            throw new StaleMessageMoveIncarnationException();
                        throw new InvalidOperationException("The message no longer belongs to this operation's account.");
                    }
                    if(subscription is not null && !await PrepareSubscriptionActionAsync(connection,transaction,
                        subscription,summary,cancellationToken).ConfigureAwait(false))
                        throw new StaleMessageMoveRouteException();
                    if(expectedFrozen is not null)
                        await RequireFrozenCleaningMoveAdmissionAsync(connection,transaction,expectedFrozen,
                            retainedFrozen ?? throw InvalidFrozenCleaningProjection(),operation.AccountId,operation.MessageId!,
                            operation.Id,destinationFolderId,cleaningOutput!,cancellationToken).ConfigureAwait(false);
                    // The immediate transaction and guarded UPDATE bind the selected row,
                    // not merely a reusable account/message ID, before queue insertion.
                    if (expectedLocalIncarnationToken is not null &&
                        (!IsValidMessageIncarnation(expectedLocalIncarnationToken) ||
                         !string.Equals(summary.LocalIncarnationToken, expectedLocalIncarnationToken,
                             StringComparison.Ordinal)))
                        throw new StaleMessageMoveIncarnationException();
                    if (expectedAccountIncarnationId is not null &&
                        (!Guid.TryParseExact(expectedAccountIncarnationId, "N", out var accountIncarnation) ||
                         accountIncarnation == Guid.Empty ||
                         accountIncarnation.ToString("N") != expectedAccountIncarnationId ||
                         admission.Identity.AccountIncarnationId != expectedAccountIncarnationId ||
             await ScalarAsync<long>(connection, """
                 SELECT EXISTS(SELECT 1 FROM accounts AS account
                     WHERE account.id COLLATE BINARY = $accountId
                       AND account.account_incarnation_id COLLATE BINARY = $incarnation);
                 """, cancellationToken, transaction,
                             ("$accountId", operation.AccountId),
                             ("$incarnation", expectedAccountIncarnationId)) != 1))
                        throw new StaleMessageMoveRouteException();
                    if (expectedPlacementGeneration is not null &&
                        (!IsValidMessageIncarnation(expectedPlacementGeneration) ||
             await ScalarAsync<long>(connection, """
                 SELECT EXISTS(SELECT 1 FROM message_folder_placements AS placement
                     WHERE placement.message_id COLLATE BINARY = $messageId
                       AND placement.generation COLLATE BINARY = $generation);
                 """, cancellationToken, transaction,
                             ("$messageId", operation.MessageId),
                             ("$generation", expectedPlacementGeneration)) != 1))
                        throw new StaleMessageMoveRouteException();
                    if (expectedRoute is not null &&
                        (!string.Equals(summary.FolderId, expectedRoute.SourceFolderId, StringComparison.Ordinal) ||
                         !string.Equals(summary.ProviderMessageId ?? summary.Id,
                             expectedRoute.SourceProviderMessageId, StringComparison.Ordinal) ||
                         !string.Equals(location.FolderProviderPath,
                             expectedRoute.SourceFolderProviderPath, StringComparison.Ordinal) ||
                         !string.Equals(location.ProviderMessageId,
                             expectedRoute.SourceProviderMessageId, StringComparison.Ordinal) ||
                         location.UidValidity != expectedRoute.SourceUidValidity ||
                         (expectedDestinationPath is not null &&
                          !string.Equals(expectedDestinationPath,
                              expectedRoute.DestinationFolderProviderPath, StringComparison.Ordinal))))
                        throw new StaleMessageMoveRouteException();
                    if (LegacySampleMailboxIdentity.IsReservedAccountId(summary.AccountId))
                        throw new InvalidOperationException("Historical sample mail is held for local ownership review.");
                    if (expectedRoute is null)
                    {
                        if (await ScalarAsync<long>(connection,
                                "SELECT COUNT(*) FROM folders WHERE id = $folderId AND account_id = $accountId;",
                                cancellationToken, transaction, ("$folderId", summary.FolderId),
                                ("$accountId", summary.AccountId)) != 1)
                            throw new InvalidOperationException("The message's source folder no longer belongs to its account.");
                    }
        else if (await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM folders AS source
                    WHERE source.id = $sourceFolderId COLLATE BINARY
                      AND source.account_id = $accountId COLLATE BINARY
                      AND source.kind = $sourceKind COLLATE BINARY
                      AND COALESCE(source.provider_path, source.name) COLLATE BINARY = $sourcePath);
                """, cancellationToken, transaction,
                            ("$sourceFolderId", expectedRoute.SourceFolderId),
                            ("$accountId", summary.AccountId),
                            ("$sourceKind", expectedRoute.SourceFolderKind.ToString()),
                            ("$sourcePath", expectedRoute.SourceFolderProviderPath)) != 1)
                        throw new StaleMessageMoveRouteException();

                    {
                        var destination = CreateCommand(connection,
                            "SELECT name, kind, provider_path FROM folders WHERE id = $folderId AND account_id = $accountId;",
                            transaction);
                        await using var profilePhysical4 = RetainProfileSqlResource(destination);
                        try
                        {
                            AddParameter(destination, "$folderId", destinationFolderId);
                            AddParameter(destination, "$accountId", operation.AccountId);
                            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await destination.ExecuteReaderAsync(cancellationToken));
                            await using var profilePhysical5 = RetainProfileSqlResource(reader);
                            try
                            {
                                if (!await reader.ReadAsync(cancellationToken))
                                {
                                    if (expectedRoute is not null) throw new StaleMessageMoveRouteException();
                                    throw new InvalidOperationException("The destination folder must belong to the message's account.");
                                }
                                var destinationPath = reader.IsDBNull(2) ? reader.GetString(0) : reader.GetString(2);
                                var destinationKind = reader.GetString(1);
                                if (expectedRoute is not null &&
                                    (!string.Equals(destinationPath,
                                        expectedRoute.DestinationFolderProviderPath, StringComparison.Ordinal) ||
                                     !string.Equals(destinationKind,
                                        expectedRoute.DestinationFolderKind.ToString(), StringComparison.Ordinal) ||
                                     (operation.Kind == MessageOperationKind.Delete &&
                                      destinationKind != WellKnownFolder.Trash.ToString()) ||
                                     (operation.Kind == MessageOperationKind.Archive &&
                                      destinationKind != WellKnownFolder.Archive.ToString())))
                                    throw new StaleMessageMoveRouteException();
                                if ((expectedDestinationPath is not null &&
                                        !string.Equals(expectedDestinationPath, destinationPath, StringComparison.Ordinal)) ||
                                    (operation.Kind == MessageOperationKind.Delete && destinationKind != WellKnownFolder.Trash.ToString()) ||
                                    (operation.Kind == MessageOperationKind.Archive && destinationKind != WellKnownFolder.Archive.ToString()))
                                    throw new InvalidOperationException("The destination folder no longer matches the queued move.");

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    RemoteMessageLocation? committedImapSourceLocation = null;
                    // A second optimistic IMAP move can carry the first move's old UID in
                    // its new local folder. Hold it before the queue insert or projection;
                    // no old UID plus guessed folder may authorize a later provider item.
        if (await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM accounts WHERE id = $accountId COLLATE BINARY
                    AND provider_kind = 'ImapSmtp');
                """, cancellationToken, transaction, ("$accountId", operation.AccountId)) != 0)
                    {
            if (await ScalarAsync<long>(connection, """
                    SELECT EXISTS(SELECT 1 FROM operation_queue AS earlier
                        WHERE earlier.account_id = $accountId COLLATE BINARY
                          AND earlier.message_id = $messageId COLLATE BINARY
                          AND earlier.kind IN ('Move', 'Restore', 'Archive', 'Delete')
                          AND earlier.status NOT IN ('completed', 'cancelled'));
                    """, cancellationToken, transaction,
                                ("$accountId", operation.AccountId), ("$messageId", operation.MessageId)) != 0)
                            throw new ImapQueuedMoveNeedsReviewException(predecessorPending: true);

                        // A missing confirmed route can be seeded only before this message's
                        // first queued move. An older completed/cancelled move may already
                        // have changed its provider UID even when its route was lost.
            if (await ScalarAsync<long>(connection, """
                    SELECT EXISTS(SELECT 1 FROM operation_queue AS earlier
                        WHERE earlier.account_id = $accountId COLLATE BINARY
                          AND earlier.message_id = $messageId COLLATE BINARY
                          AND earlier.kind IN ('Move', 'Restore', 'Archive', 'Delete'))
                       AND NOT EXISTS(SELECT 1 FROM provider_message_locations AS current
                           WHERE current.account_id = $accountId COLLATE BINARY
                             AND current.message_id = $messageId COLLATE BINARY);
                    """, cancellationToken, transaction,
                                ("$accountId", operation.AccountId), ("$messageId", operation.MessageId)) != 0)
                            throw new ImapQueuedMoveNeedsReviewException(predecessorPending: false);

                        // A first move may start with an unknown UIDVALIDITY, as before.
                        // Materialize only the original route inside this transaction.
                        // Select an unblocked current row, but count every same-route owner,
                        // including a pending row, before trusting the provider UID.
                        await PreserveInitialProviderLocationAsync(connection, transaction,
                            summary.AccountId, summary.Id, cancellationToken);
            if (await ScalarAsync<long>(connection, """
                    SELECT EXISTS(SELECT 1 FROM provider_message_locations AS current
                        WHERE current.account_id = $accountId COLLATE BINARY
                          AND current.message_id = $messageId COLLATE BINARY
                          AND current.pending_operation_id IS NULL
                          AND current.pending_destination_path IS NULL
                          AND current.folder_provider_path = $sourceFolder COLLATE BINARY
                          AND current.provider_message_id = $sourceUid COLLATE BINARY
                          AND ($sourceEpoch IS NULL OR current.uid_validity IS NULL
                               OR current.uid_validity = $sourceEpoch)
                          AND (SELECT COUNT(*) FROM (
                              SELECT 1 FROM provider_message_locations AS same_route
                              WHERE same_route.account_id = current.account_id COLLATE BINARY
                                AND same_route.folder_provider_path = current.folder_provider_path COLLATE BINARY
                                AND same_route.provider_message_id = current.provider_message_id COLLATE BINARY
                                AND same_route.uid_validity IS current.uid_validity
                              LIMIT 2)) = 1);
                    """, cancellationToken, transaction,
                                ("$accountId", operation.AccountId), ("$messageId", operation.MessageId),
                                ("$sourceFolder", location.FolderProviderPath),
                                ("$sourceUid", location.ProviderMessageId),
                                ("$sourceEpoch", location.UidValidity)) != 1)
                            throw new ImapQueuedMoveNeedsReviewException(predecessorPending: false);
                        if (onCommitted is not null)
                        {
                            try
                            {
                                committedImapSourceLocation =
                                    await ReadConfirmedOriginalUndoImapRouteAsync(
                                        connection, transaction, operation.AccountId,
                                        operation.MessageId!, location.FolderProviderPath,
                                        location.ProviderMessageId, cancellationToken);
                            }
                            catch (OriginalUndoAdmissionHeldException)
                            {
                                throw new ImapQueuedMoveNeedsReviewException(
                                    predecessorPending: false);
                            }
                        }
                    }

                    string? previousPlacementGeneration = null;
                    if (expectedLocalIncarnationToken is not null)
                    {
            if (await ScalarAsync<long>(connection, """
                    SELECT EXISTS(SELECT 1 FROM message_folder_placements
                        WHERE message_id COLLATE BINARY = $messageId);
                    """, cancellationToken, transaction,
                                ("$messageId", summary.Id)) != 1)
                            throw new StaleMessageMoveRouteException();
            previousPlacementGeneration = await ScalarAsync<string>(connection, """
                SELECT generation FROM message_folder_placements
                WHERE message_id COLLATE BINARY = $messageId;
                """, cancellationToken, transaction,
                            ("$messageId", summary.Id));
                        if (!IsValidMessageIncarnation(previousPlacementGeneration) ||
                            expectedPlacementGeneration is not null &&
                            !string.Equals(previousPlacementGeneration,
                                expectedPlacementGeneration, StringComparison.Ordinal))
                            throw new StaleMessageMoveRouteException();
                    }
                    // A typed committed move must echo the original durable
                    // local account lifetime for exact future Undo. SQL account
                    // incarnation and the 0063 generation serve different roles.
                    string? committedAccountGeneration = null;
                    if (onCommitted is not null || expectedLocalAccountGeneration is not null)
                    {
                        committedAccountGeneration = expectedLocalAccountGeneration is null
                            ? await ScalarAsync<string>(connection, """
                                SELECT generation FROM account_removal_generations
                                WHERE account_id = $accountId COLLATE BINARY;
                                """, cancellationToken, transaction,
                                ("$accountId", operation.AccountId))
                            : await ScalarAsync<string>(connection,
                                ApprovedMoveAccountGenerationSql, cancellationToken, transaction,
                                ("$accountId", operation.AccountId),
                                ("$approvedProviderKind", expectedProviderKind!.Value.ToString()),
                                ("$approvedAccountIncarnation", admission.Identity.AccountIncarnationId));
                        if (!IsValidMessageIncarnation(committedAccountGeneration))
                            throw new StaleMessageMoveRouteException();
                        if (expectedLocalAccountGeneration is not null &&
                            !string.Equals(committedAccountGeneration,
                                expectedLocalAccountGeneration, StringComparison.Ordinal))
                            throw new StaleMessageMoveRouteException();
                    }
                    if(subscription is not null)
                        await ApplySubscriptionReadProjectionAsync(connection,transaction,subscription,cancellationToken).ConfigureAwait(false);
                    await InsertFreshMessageOperationAsync(connection, transaction, operation, cancellationToken,
                        subscription is null?null:SubscriptionOrigin(subscription,MailSubscriptionCurrentActionLeg.Move));
                    if (expectedLocalIncarnationToken is null)
                    {
                        // Preserve the legacy public API's original UPDATE contract.
                        await ExecuteNonQueryAsync(connection,
                            "UPDATE messages SET folder_id = $folderId WHERE id = $messageId AND account_id = $accountId;",
                            cancellationToken, transaction, ("$folderId", destinationFolderId),
                            ("$messageId", summary.Id), ("$accountId", summary.AccountId));
                    }
                    else
                    {
                        // The typed route is checked before queue insertion and bound
                        // again at the final projection UPDATE inside this transaction.
                        var route = expectedRoute ?? throw new InvalidOperationException(
                            "The typed move route is unavailable.");
            await ExecuteNonQueryAsync(connection, $"""
                UPDATE messages SET folder_id = $folderId
                WHERE id = $messageId COLLATE BINARY
                  AND account_id = $accountId COLLATE BINARY
                  AND folder_id = $sourceFolderId COLLATE BINARY
                  AND COALESCE(provider_message_id, id) COLLATE BINARY = $sourceProviderMessageId
                  AND EXISTS(SELECT 1 FROM message_row_incarnations AS v
                      WHERE v.message_id = $messageId COLLATE BINARY
                        AND v.incarnation = $incarnation COLLATE BINARY)
                  AND ($accountIncarnation IS NULL OR EXISTS(SELECT 1 FROM accounts AS account
                      WHERE account.id COLLATE BINARY = $accountId
                        AND account.account_incarnation_id COLLATE BINARY = $accountIncarnation))
                  AND ($approvedAccountGeneration IS NULL OR {ApprovedMoveAccountGuardSql})
                  AND EXISTS(SELECT 1 FROM message_folder_placements AS p
                      WHERE p.message_id COLLATE BINARY = $messageId
                        AND p.generation COLLATE BINARY = $placement)
                  AND EXISTS(SELECT 1 FROM folders AS source
                      WHERE source.id = $sourceFolderId COLLATE BINARY
                        AND source.account_id = $accountId COLLATE BINARY
                        AND source.kind = $sourceKind COLLATE BINARY
                        AND COALESCE(source.provider_path, source.name) COLLATE BINARY = $sourcePath)
                  AND EXISTS(SELECT 1 FROM folders AS destination
                      WHERE destination.id = $folderId COLLATE BINARY
                        AND destination.account_id = $accountId COLLATE BINARY
                        AND destination.kind = $destinationKind COLLATE BINARY
                        AND COALESCE(destination.provider_path, destination.name) COLLATE BINARY = $destinationPath);
                """, cancellationToken, transaction,
                            ("$folderId", destinationFolderId), ("$messageId", summary.Id),
                            ("$accountId", summary.AccountId),
                            ("$sourceFolderId", route.SourceFolderId),
                            ("$sourceProviderMessageId", route.SourceProviderMessageId),
                            ("$incarnation", expectedLocalIncarnationToken),
                            ("$accountIncarnation", expectedAccountIncarnationId),
                            ("$approvedAccountGeneration", expectedLocalAccountGeneration),
                            ("$approvedProviderKind", expectedProviderKind?.ToString()),
                            ("$approvedAccountIncarnation", expectedLocalAccountGeneration is null
                                ? null : admission.Identity.AccountIncarnationId),
                            ("$placement", previousPlacementGeneration),
                            ("$sourceKind", route.SourceFolderKind.ToString()),
                            ("$sourcePath", route.SourceFolderProviderPath),
                            ("$destinationKind", route.DestinationFolderKind.ToString()),
                            ("$destinationPath", route.DestinationFolderProviderPath));
                        if (await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken, transaction) != 1)
                            throw new StaleMessageMoveRouteException();
                    }
                    string? committedPlacementGeneration = null;
                    if (expectedLocalIncarnationToken is not null)
                    {
            committedPlacementGeneration = await ScalarAsync<string>(connection, """
                SELECT generation FROM message_folder_placements
                WHERE message_id COLLATE BINARY = $messageId;
                """, cancellationToken, transaction,
                            ("$messageId", summary.Id));
                        if (!IsValidMessageIncarnation(committedPlacementGeneration) ||
                            string.Equals(committedPlacementGeneration,
                                previousPlacementGeneration, StringComparison.Ordinal))
                            throw new StaleMessageMoveRouteException();
                    }
                    await RecalculateFolderCountsAsync(connection, summary.AccountId, cancellationToken, transaction);
                    if(expectedFrozen is not null)
                        await LinkFrozenCleaningMoveCommitAsync(connection,transaction,expectedFrozen,
                            retainedFrozen ?? throw InvalidFrozenCleaningProjection(),operation.Id,
                            committedPlacementGeneration ?? throw InvalidFrozenCleaningProjection(),operation.Id,cancellationToken,
                            operation,expectedRoute,committedAccountGeneration,committedImapSourceLocation).ConfigureAwait(false);
                    if(subscription is not null)
                        await LinkSubscriptionCurrentActionCommitAsync(connection,transaction,subscription,
                            committedPlacementGeneration,operation,expectedRoute,committedAccountGeneration,
                            committedImapSourceLocation,cancellationToken).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken);
                    subscription?.ObserveCommitReturned();
                    // This synchronous witness is set before transaction, connection,
                    // lifecycle lease, or retained issuer admission is disposed.
                    onCommitted?.Invoke(summary.FolderId, previousPlacementGeneration,
                        committedPlacementGeneration, committedAccountGeneration,
                        committedImapSourceLocation);
                    return summary.FolderId;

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
}

public sealed class ImapQueuedMoveNeedsReviewException : InvalidOperationException
{
    public ImapQueuedMoveNeedsReviewException(bool predecessorPending)
        : base(predecessorPending
            ? "An earlier IMAP move for this message is still unresolved. Review its provider outcome before moving the message again."
            : "This message's confirmed IMAP location changed or is unavailable. Refresh its provider location before moving it again.")
    {
    }
}

internal sealed class StaleMessageMoveIncarnationException : InvalidOperationException
{
    public StaleMessageMoveIncarnationException()
        : base("The selected message row has changed. Refresh before moving it.")
    {
    }
}

internal sealed class StaleMessageMoveRouteException : InvalidOperationException
{
    public StaleMessageMoveRouteException()
        : base("The selected message or folder route changed. Refresh before moving it.")
    {
    }
}
