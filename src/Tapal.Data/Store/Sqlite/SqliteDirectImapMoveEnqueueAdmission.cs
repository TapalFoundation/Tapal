using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // The public IMAP provider queue API uses generic enqueue, without the
    // local move command's optimistic projection. Keep its source admission
    // under the same immediate transaction as the durable INSERT.
    private static async Task AdmitDirectImapLocationChangingEnqueueAsync(
        SqliteConnection connection, SqliteTransaction transaction,
        QueuedMailOperation operation, CancellationToken cancellationToken)
    {
        if (operation.Kind is not (MessageOperationKind.Move or MessageOperationKind.Restore or
            MessageOperationKind.Archive or MessageOperationKind.Delete))
            return;

        // Bound JSON before the provider-neutral decoder allocates it. The
        // claimed target parser also rejects duplicate/case-aliased keys and
        // gives us the exact immutable source route present in those bytes.
        if (operation.SerializedPayload is null ||
            operation.SerializedPayload.Length > MaximumClaimedProviderItemPayloadBytes)
            throw InvalidPayload();
        int payloadBytes;
        try { payloadBytes = StrictReplayPayloadEncoding.GetByteCount(operation.SerializedPayload); }
        catch (EncoderFallbackException) { throw InvalidPayload(); }
        if (payloadBytes > MaximumClaimedProviderItemPayloadBytes)
            throw InvalidPayload();

        switch (operation.Kind)
        {
            case MessageOperationKind.Move:
            case MessageOperationKind.Restore:
                if (string.IsNullOrWhiteSpace(ProviderNeutralMailOperationPayloads
                    .Deserialize<MoveMailOperation>(operation, cancellationToken).DestinationFolderProviderPath))
                    throw InvalidPayload();
                break;
            case MessageOperationKind.Archive:
                if (string.IsNullOrWhiteSpace(ProviderNeutralMailOperationPayloads
                    .Deserialize<ArchiveMailOperation>(operation, cancellationToken).ArchiveFolderProviderPath))
                    throw InvalidPayload();
                break;
            case MessageOperationKind.Delete:
                // A permanent delete does not relocate a provider UID and
                // retains the generic queue contract. Only Trash needs this
                // predecessor/source admission.
                if (ProviderNeutralMailOperationPayloads
                    .Deserialize<DeleteMailOperation>(operation, cancellationToken).Permanent)
                    return;
                break;
        }

        ValidateFreshMessageOperation(operation, cancellationToken);
        if (!TryCaptureClaimedProviderItemTarget(operation, payloadBytes, out var source) ||
            source is not { IsProviderNeutral: true, FolderProviderPath: not null })
            throw InvalidPayload();

        // A caller-supplied stable ID without a retained local message is not
        // enough to authorize a provider item. The source folder must still
        // belong to this exact ordinary account before any first-route seed.
        if (await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM messages AS message
                    JOIN folders AS folder ON folder.id = message.folder_id COLLATE BINARY
                        AND folder.account_id = message.account_id COLLATE BINARY
                    WHERE message.id = $messageId COLLATE BINARY
                      AND message.account_id = $accountId COLLATE BINARY
                      AND message.account_id <> $reservedAccount COLLATE BINARY);
                """, cancellationToken, transaction,
                ("$messageId", operation.MessageId),
                ("$accountId", operation.AccountId),
                ("$reservedAccount", LegacySampleMailboxIdentity.AccountId)) != 1)
            throw new ImapQueuedMoveNeedsReviewException(predecessorPending: false);

        if (await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM operation_queue AS earlier
                    WHERE earlier.account_id = $accountId COLLATE BINARY
                      AND earlier.message_id = $messageId COLLATE BINARY
                      AND earlier.kind IN ('Move', 'Restore', 'Archive', 'Delete')
                      AND earlier.status NOT IN ('completed', 'cancelled'));
                """, cancellationToken, transaction,
                ("$accountId", operation.AccountId),
                ("$messageId", operation.MessageId)) != 0)
            throw new ImapQueuedMoveNeedsReviewException(predecessorPending: true);

        // Never invent a post-move UID from the optimistic local folder when
        // an older terminal action has lost its confirmed route.
        if (await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM operation_queue AS earlier
                    WHERE earlier.account_id = $accountId COLLATE BINARY
                      AND earlier.message_id = $messageId COLLATE BINARY
                      AND earlier.kind IN ('Move', 'Restore', 'Archive', 'Delete'))
                   AND NOT EXISTS(SELECT 1 FROM provider_message_locations AS current
                       WHERE current.account_id = $accountId COLLATE BINARY
                         AND current.message_id = $messageId COLLATE BINARY);
                """, cancellationToken, transaction,
                ("$accountId", operation.AccountId),
                ("$messageId", operation.MessageId)) != 0)
            throw new ImapQueuedMoveNeedsReviewException(predecessorPending: false);

        // Only a genuine first move may seed the original local route. If a
        // known payload epoch meets an initially unknown route, the queued
        // row remains subject to replay's exact-epoch alias admission.
        await PreserveInitialProviderLocationAsync(connection, transaction,
            operation.AccountId, operation.MessageId!, cancellationToken);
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
                ("$accountId", operation.AccountId),
                ("$messageId", operation.MessageId),
                ("$sourceFolder", source.FolderProviderPath),
                ("$sourceUid", source.ProviderMessageId),
                ("$sourceEpoch", source.UidValidity)) != 1)
            throw new ImapQueuedMoveNeedsReviewException(predecessorPending: false);
    }
}
