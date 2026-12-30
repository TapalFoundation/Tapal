using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public async Task<MessageMoveEffectResult> CancelPendingOriginalImapMoveAndRestoreWithEffectAsync(
        PendingOriginalImapMoveUndoRequest request,
        IQueueCreationIdentityAdmission admission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(admission);
        var original = request.OriginalOperation;
        ArgumentNullException.ThrowIfNull(original);
        var messageId = original.MessageId ?? string.Empty;
        if (string.IsNullOrWhiteSpace(messageId) ||
            string.IsNullOrWhiteSpace(original.Id) ||
            string.IsNullOrWhiteSpace(original.AccountId))
            throw new ArgumentException("The original queued move identity is incomplete.", nameof(request));

        MessageMoveEffectResult Result(MessageMoveEffectDisposition disposition,
            string detail, string? previousFolder = null,
            string? newPlacement = null, bool cleanupHeld = false,
            bool enteredCancellation = false) =>
            new(disposition, original.AccountId, messageId,
                request.OriginalSourceFolderId, previousFolder,
                CommittedQueueOperationId: null, AttemptedQueueOperationId: null,
                CleanupHeld: cleanupHeld, ReviewDetail: detail)
            {
                PreviousPlacementGeneration = disposition == MessageMoveEffectDisposition.Committed
                    ? request.ExpectedCommittedPlacementGeneration : null,
                CommittedPlacementGeneration = disposition == MessageMoveEffectDisposition.Committed
                    ? newPlacement : null,
                CommittedLocalAccountGeneration = disposition == MessageMoveEffectDisposition.Committed
                    ? request.ExpectedLocalAccountGeneration : null,
                CancelledOriginalQueueOperationId = disposition == MessageMoveEffectDisposition.Committed
                    ? original.Id : null,
                AttemptedOriginalCancellationId = enteredCancellation ? original.Id : null
            };

        if (original.Kind is not (MessageOperationKind.Move or MessageOperationKind.Archive or MessageOperationKind.Delete) ||
            original.CreationIdentity is not { ProviderKind: MailProviderKind.ImapSmtp } writer ||
            writer != admission.Identity ||
            !string.Equals(writer.AccountId, original.AccountId, StringComparison.Ordinal) ||
            !CanonicalMoveAccountIncarnation(writer.AccountIncarnationId) ||
            !IsValidMessageIncarnation(request.ExpectedLocalIncarnationToken) ||
            !IsValidMessageIncarnation(request.ExpectedLocalAccountGeneration) ||
            !IsValidMessageIncarnation(request.ExpectedCommittedPlacementGeneration) ||
            string.IsNullOrWhiteSpace(request.OriginalSourceFolderId) ||
            string.IsNullOrWhiteSpace(request.OriginalDestinationFolderId) ||
            request.OriginalRoute is not { } route ||
            request.ExpectedCommittedImapSourceLocation is not { } originalRoute ||
            !string.Equals(route.SourceFolderId, request.OriginalSourceFolderId, StringComparison.Ordinal) ||
            !string.Equals(originalRoute.FolderProviderPath,
                route.SourceFolderProviderPath, StringComparison.Ordinal) ||
            !string.Equals(originalRoute.ProviderMessageId,
                route.SourceProviderMessageId, StringComparison.Ordinal) ||
            original.AttemptCount != 0 || original.LastAttemptAt is not null ||
            original.LastError is not null || original.AvailableAt is not null ||
            original.ReplayLeaseExpiresAt is not null ||
            !string.Equals(original.QueueStatus, "pending", StringComparison.Ordinal))
            return Result(MessageMoveEffectDisposition.NoEffect,
                "The original unclaimed IMAP move or its retained lifetime is unavailable.");
        if (LegacySampleMailboxIdentity.IsReservedAccountId(original.AccountId))
            return Result(MessageMoveEffectDisposition.NoEffect,
                "Historical sample mail is held for local ownership review.");

        // Decode the retained original payload, never a latest queue row or a
        // newly minted Restore. Delete is eligible only for nonpermanent Trash.
        RemoteMessageLocation location;
        string? targetPath = null;
        try
        {
            switch (original.Kind)
            {
                case MessageOperationKind.Move:
                    var move = ProviderNeutralMailOperationPayloads.Deserialize<MoveMailOperation>(original);
                    location = move.Message;
                    targetPath = move.DestinationFolderProviderPath;
                    break;
                case MessageOperationKind.Archive:
                    var archive = ProviderNeutralMailOperationPayloads.Deserialize<ArchiveMailOperation>(original);
                    location = archive.Message;
                    targetPath = archive.ArchiveFolderProviderPath;
                    break;
                default:
                    var delete = ProviderNeutralMailOperationPayloads.Deserialize<DeleteMailOperation>(original);
                    if (delete.Permanent)
                        return Result(MessageMoveEffectDisposition.NoEffect,
                            "A permanent provider deletion has no pending local restore.");
                    location = delete.Message;
                    break;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return Result(MessageMoveEffectDisposition.NoEffect,
                "The retained original queue payload is unreadable: " + error.GetType().Name);
        }
        if (!string.Equals(location.FolderProviderPath, route.SourceFolderProviderPath, StringComparison.Ordinal) ||
            !string.Equals(location.ProviderMessageId, route.SourceProviderMessageId, StringComparison.Ordinal) ||
            location.UidValidity != route.SourceUidValidity ||
            targetPath is not null &&
            !string.Equals(targetPath, route.DestinationFolderProviderPath, StringComparison.Ordinal))
            return Result(MessageMoveEffectDisposition.NoEffect,
                "The original provider route differs from its committed move receipt.");

        MessageMoveEffectResult? settled = null;
        var enteredCancellation = false;
        try
        {
            var issuer = Volatile.Read(ref boundQueueCreationIdentityIssuer) ??
                throw new InvalidOperationException("The original selected queue writer is unavailable.");
            using var retainedWriter = issuer.RetainOperation(admission, original.AccountId);
            var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
            await using var physicalLease = RetainProfileSqlResource(lifecycleLease);
            using var lifecycleExecution = physicalLease.EnterLifecycleExecution();
            try
            {
                await InitializeCoreAsync(cancellationToken);
                var connection = await OpenConnectionAsync(cancellationToken);
                await using var physicalConnection = RetainProfileSqlResource(connection);
                try
                {
                    var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                    await using var physicalTransaction = RetainProfileSqlResource(transaction);
                    try
                    {
                        await RequireQueueCreationIdentityForInsertAsync(connection,
                            transaction, original, cancellationToken);
                        // A changed 0063 lifetime is a proved pre-effect refusal.
                        // Retain it as a settled NoEffect so only a real later
                        // resource-retirement fault adds cleanup debt.
                        var sameAccountGeneration = await ScalarAsync<long>(connection, """
                            SELECT COUNT(*) FROM accounts AS account
                            JOIN account_removal_generations AS lifetime
                              ON lifetime.account_id = account.id
                            WHERE account.id = $accountId COLLATE BINARY
                              AND lifetime.generation = $generation COLLATE BINARY;
                            """, cancellationToken, transaction,
                            ("$accountId", original.AccountId),
                            ("$generation", request.ExpectedLocalAccountGeneration));
                        if (sameAccountGeneration != 1)
                        {
                            settled = Result(MessageMoveEffectDisposition.NoEffect,
                                "The original local account lifetime changed before Undo.");
                            return settled;
                        }
                        var summary = await ReadSummaryAsync(connection, messageId,
                            cancellationToken, transaction);
                        if (summary is null ||
                            !string.Equals(summary.AccountId, original.AccountId, StringComparison.Ordinal) ||
                            !string.Equals(summary.LocalIncarnationToken,
                                request.ExpectedLocalIncarnationToken, StringComparison.Ordinal) ||
                            !string.Equals(summary.FolderId,
                                request.OriginalDestinationFolderId, StringComparison.Ordinal) ||
                            !string.Equals(summary.ProviderMessageId ?? summary.Id,
                                route.SourceProviderMessageId, StringComparison.Ordinal))
                        {
                            settled = Result(MessageMoveEffectDisposition.NoEffect,
                                "The original message row or local destination changed.");
                            return settled;
                        }
                        foreach (var folder in new[]
                        {
                            (Id: request.OriginalSourceFolderId,
                                Kind: route.SourceFolderKind, Path: route.SourceFolderProviderPath),
                            (Id: request.OriginalDestinationFolderId,
                                Kind: route.DestinationFolderKind, Path: route.DestinationFolderProviderPath)
                        })
                        {
                            var exists = await ScalarAsync<long>(connection, """
                                SELECT COUNT(*) FROM folders
                                WHERE id = $folderId COLLATE BINARY
                                  AND account_id = $accountId COLLATE BINARY
                                  AND kind = $kind COLLATE BINARY
                                  AND COALESCE(provider_path, name) = $path COLLATE BINARY;
                                """, cancellationToken, transaction,
                                ("$folderId", folder.Id), ("$accountId", original.AccountId),
                                ("$kind", folder.Kind.ToString()), ("$path", folder.Path));
                            if (exists != 1)
                            {
                                settled = Result(MessageMoveEffectDisposition.NoEffect,
                                    "An original folder route changed before Undo.");
                                return settled;
                            }
                        }
                        var placement = await ScalarAsync<string>(connection, """
                            SELECT generation FROM message_folder_placements
                            WHERE message_id = $messageId COLLATE BINARY;
                            """, cancellationToken, transaction, ("$messageId", messageId));
                        if (!string.Equals(placement,
                                request.ExpectedCommittedPlacementGeneration, StringComparison.Ordinal))
                        {
                            settled = Result(MessageMoveEffectDisposition.NoEffect,
                                "The original committed placement changed before Undo.");
                            return settled;
                        }
                        // A pending original has not changed the provider location.
                        // A retained scan/pending provider intent is never interpreted
                        // as proof of no provider entry.
                        RemoteMessageLocation confirmed;
                        try
                        {
                            confirmed = await ReadConfirmedOriginalUndoImapRouteAsync(
                                connection, transaction, original.AccountId, messageId,
                                location.FolderProviderPath, location.ProviderMessageId,
                                cancellationToken);
                        }
                        catch (OriginalUndoAdmissionHeldException)
                        {
                            settled = Result(MessageMoveEffectDisposition.NoEffect,
                                "The confirmed provider route needs review.");
                            return settled;
                        }
                        if (confirmed != originalRoute ||
                            await ScalarAsync<long>(connection, """
                                SELECT EXISTS(SELECT 1 FROM imap_destination_scan_intents
                                    WHERE (account_id = $accountId COLLATE BINARY
                                           AND message_id = $messageId COLLATE BINARY)
                                       OR pending_operation_id = $operationId COLLATE BINARY);
                                """, cancellationToken, transaction,
                                ("$accountId", original.AccountId),
                                ("$messageId", messageId), ("$operationId", original.Id)) != 0)
                        {
                            settled = Result(MessageMoveEffectDisposition.NoEffect,
                                "The confirmed provider route or scan intent needs review.");
                            return settled;
                        }

                        // ClaimPendingOperationsCoreAsync changes pending -> processing
                        // and stamps last_attempt/lease in the same SQLite writer.
                        // No failed/reviewed/paused path may be promoted back to
                        // this initial row shape. The IMMEDIATE transaction makes
                        // the claim and this cancellation mutually exclusive.
                        var cancel = CreateCommand(connection, $"""
                            UPDATE operation_queue SET status = 'cancelled'
                            WHERE id = $operationId COLLATE BINARY
                              AND account_id = $accountId COLLATE BINARY
                              AND message_id = $messageId COLLATE BINARY
                              AND kind = $kind COLLATE BINARY
                              AND created_at_utc = $createdAt COLLATE BINARY
                              AND typeof(payload) = 'text'
                              AND payload = $payload COLLATE BINARY
                              AND ({OrdinaryQueueOwnerSql})
                              AND ({OrdinaryQueueCreationWitnessSql})
                              AND ({QueueCreationIdentityExactMatchSql})
                              AND status = 'pending' AND attempt_count = 0
                              AND last_attempt_at_utc IS NULL AND last_error IS NULL
                              AND available_at_utc IS NULL
                              AND lease_owner IS NULL AND lease_expires_at_utc IS NULL
                              AND undo_presentation_generation IS NULL
                              AND review_generation = 0
                              AND NOT EXISTS(SELECT 1 FROM provider_message_locations AS pending
                                  WHERE pending.account_id = operation_queue.account_id COLLATE BINARY
                                    AND pending.message_id = operation_queue.message_id COLLATE BINARY
                                    AND (pending.pending_operation_id IS NOT NULL OR
                                         pending.pending_destination_path IS NOT NULL))
                              AND NOT EXISTS(SELECT 1 FROM imap_destination_scan_intents AS scan
                                  WHERE (scan.account_id = operation_queue.account_id COLLATE BINARY
                                         AND scan.message_id = operation_queue.message_id COLLATE BINARY)
                                     OR scan.pending_operation_id = operation_queue.id COLLATE BINARY)
                              AND NOT EXISTS(SELECT 1 FROM operation_queue AS another
                                  WHERE another.id != operation_queue.id COLLATE BINARY
                                    AND another.account_id = operation_queue.account_id COLLATE BINARY
                                    AND another.message_id = operation_queue.message_id COLLATE BINARY
                                    AND another.kind IN ('Move','Restore','Archive','Delete')
                                    AND another.status NOT IN ('completed','cancelled'));
                            """, transaction);
                        await using var physicalCancel = RetainProfileSqlResource(cancel);
                        try
                        {
                            AddParameter(cancel, "$operationId", original.Id);
                            AddParameter(cancel, "$accountId", original.AccountId);
                            AddParameter(cancel, "$messageId", messageId);
                            AddParameter(cancel, "$kind", original.Kind.ToString());
                            AddParameter(cancel, "$createdAt", FormatInstant(original.CreatedAt));
                            AddParameter(cancel, "$payload", original.SerializedPayload);
                            AddParameter(cancel, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);
                            AddQueueCreationIdentityParameters(cancel, writer);
                            enteredCancellation = true;
                            if (await cancel.ExecuteNonQueryAsync(cancellationToken) != 1)
                            {
                                settled = Result(MessageMoveEffectDisposition.NoEffect,
                                    "The original queue was claimed or changed before Undo.",
                                    enteredCancellation: true);
                                return settled;
                            }
                        }
                        catch (Exception bodyFailure)
                        {
                            physicalCancel.RecordBodyFailure(bodyFailure);
                            ProfileMutationDomain.RecordCurrentBodyFailure(bodyFailure);
                            throw;
                        }
                        var restore = CreateCommand(connection, """
                            UPDATE messages SET folder_id = $restoreFolder
                            WHERE id = $messageId COLLATE BINARY
                              AND account_id = $accountId COLLATE BINARY
                              AND folder_id = $currentFolder COLLATE BINARY
                              AND COALESCE(provider_message_id, id) = $providerMessage COLLATE BINARY
                              AND EXISTS(SELECT 1 FROM message_row_incarnations AS row
                                  WHERE row.message_id = $messageId COLLATE BINARY
                                    AND row.incarnation = $rowToken COLLATE BINARY)
                              AND EXISTS(SELECT 1 FROM message_folder_placements AS placement
                                  WHERE placement.message_id = $messageId COLLATE BINARY
                                    AND placement.generation = $placement COLLATE BINARY)
                              AND EXISTS(SELECT 1 FROM accounts AS account
                                  JOIN account_removal_generations AS lifetime
                                    ON lifetime.account_id = account.id
                                  WHERE account.id = $accountId COLLATE BINARY
                                    AND account.account_incarnation_id = $incarnation COLLATE BINARY
                                    AND lifetime.generation = $accountGeneration COLLATE BINARY);
                            """, transaction);
                        await using var physicalRestore = RetainProfileSqlResource(restore);
                        try
                        {
                            AddParameter(restore, "$restoreFolder", request.OriginalSourceFolderId);
                            AddParameter(restore, "$messageId", messageId);
                            AddParameter(restore, "$accountId", original.AccountId);
                            AddParameter(restore, "$currentFolder", request.OriginalDestinationFolderId);
                            AddParameter(restore, "$providerMessage", route.SourceProviderMessageId);
                            AddParameter(restore, "$rowToken", request.ExpectedLocalIncarnationToken);
                            AddParameter(restore, "$placement", request.ExpectedCommittedPlacementGeneration);
                            AddParameter(restore, "$incarnation", writer.AccountIncarnationId);
                            AddParameter(restore, "$accountGeneration", request.ExpectedLocalAccountGeneration);
                            if (await restore.ExecuteNonQueryAsync(cancellationToken) != 1)
                                throw new StaleMessageMoveRouteException();
                        }
                        catch (Exception bodyFailure)
                        {
                            physicalRestore.RecordBodyFailure(bodyFailure);
                            ProfileMutationDomain.RecordCurrentBodyFailure(bodyFailure);
                            throw;
                        }
                        var newPlacement = await ScalarAsync<string>(connection, """
                            SELECT generation FROM message_folder_placements
                            WHERE message_id = $messageId COLLATE BINARY;
                            """, cancellationToken, transaction, ("$messageId", messageId));
                        if (!IsValidMessageIncarnation(newPlacement) ||
                            string.Equals(newPlacement,
                                request.ExpectedCommittedPlacementGeneration, StringComparison.Ordinal))
                            throw new StaleMessageMoveRouteException();
                        await RecalculateFolderCountsAsync(connection, original.AccountId,
                            cancellationToken, transaction);
                        await transaction.CommitAsync(cancellationToken);
                        settled = Result(MessageMoveEffectDisposition.Committed,
                            "The original pending provider move was cancelled before replay and its local placement was restored.",
                            request.OriginalDestinationFolderId, newPlacement,
                            enteredCancellation: true);
                        return settled;
                    }
                    catch (Exception bodyFailure)
                    {
                        physicalTransaction.RecordBodyFailure(bodyFailure);
                        ProfileMutationDomain.RecordCurrentBodyFailure(bodyFailure);
                        throw;
                    }
                }
                catch (Exception bodyFailure)
                {
                    physicalConnection.RecordBodyFailure(bodyFailure);
                    ProfileMutationDomain.RecordCurrentBodyFailure(bodyFailure);
                    throw;
                }
            }
            catch (Exception bodyFailure)
            {
                physicalLease.RecordBodyFailure(bodyFailure);
                ProfileMutationDomain.RecordCurrentBodyFailure(bodyFailure);
                throw;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (settled is not null)
                return settled with { CleanupHeld = true, ReviewDetail = error.GetType().Name };
            return Result(enteredCancellation
                    ? MessageMoveEffectDisposition.Unconfirmed
                    : MessageMoveEffectDisposition.NoEffect,
                error.GetType().Name, enteredCancellation: enteredCancellation,
                // Before cancellation, the effect is known absent, but a
                // failed SQL/issuer retirement is still physical cleanup debt.
                // Keep that debt visible instead of returning a clean NoEffect.
                cleanupHeld: true);
        }
    }
}
