using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Keep queue mutation predicates exact and visible at each SQL effect. A
    // non-null missing or cross-account message is ambiguous, so it is held.
    private const string OrdinaryQueueOwnerSql =
        """
        operation_queue.account_id <> $reservedAccount COLLATE BINARY
          AND (operation_queue.message_id IS NULL OR EXISTS (
              SELECT 1 FROM messages AS queue_owner
              WHERE queue_owner.id = operation_queue.message_id COLLATE BINARY
                AND queue_owner.account_id = operation_queue.account_id COLLATE BINARY
                AND queue_owner.account_id <> $reservedAccount COLLATE BINARY))
        """;

    // A claimed provider callback must be able to retain a failed admission for
    // review even when its message has since disappeared, changed local owner,
    // or its account lifetime has changed. This is a one-way processing ->
    // review_required hold only; effect, completion, retry and claim routes
    // continue to require OrdinaryQueueOwnerSql and the creation witness.
    // Never mutate reserved Sample Mail history, restored reservations, or an
    // IMAP destination scan intent through this generic review transition.
    private const string QueueReviewHoldOwnerSql =
        """
        operation_queue.account_id <> $reservedAccount COLLATE BINARY
          AND NOT EXISTS (SELECT 1 FROM messages AS reserved_owner
              WHERE reserved_owner.id = operation_queue.message_id COLLATE BINARY
                AND reserved_owner.account_id = $reservedAccount COLLATE BINARY)
          AND NOT EXISTS (SELECT 1 FROM restored_account_reservations AS reserved
              WHERE reserved.account_id IS operation_queue.account_id)
          AND NOT EXISTS (SELECT 1 FROM imap_destination_scan_intents AS intent
              WHERE (intent.account_id IS operation_queue.account_id
                     AND intent.message_id IS operation_queue.message_id)
                 OR intent.pending_operation_id IS operation_queue.id)
          AND typeof(operation_queue.review_generation) = 'integer'
          AND operation_queue.review_generation BETWEEN 0 AND 9223372036854775805
        """;

    private static async Task<bool> IsOrdinaryQueueTargetAsync(
        SqliteConnection connection, SqliteTransaction transaction, string operationId,
        CancellationToken cancellationToken)
    {
        return await ScalarAsync<long>(connection, $"""
            SELECT EXISTS(SELECT 1 FROM operation_queue
                WHERE id = $id AND {OrdinaryQueueOwnerSql});
            """, cancellationToken, transaction,
            ("$id", operationId),
            ("$reservedAccount", LegacySampleMailboxIdentity.AccountId)) != 0;
    }
}
