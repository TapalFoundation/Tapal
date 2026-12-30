using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private static async Task RequireNoLegacySampleQueueHistoryForAccountArchiveAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId,
        CancellationToken cancellationToken)
    {
        // Archive deletes queue rows by queue account. Preserve any such row
        // whose actual message is still owned by the reserved account.
        var held = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM operation_queue q
                WHERE q.account_id = $account COLLATE BINARY
                  AND (q.account_id = $reserved COLLATE BINARY OR EXISTS(
                      SELECT 1 FROM messages m WHERE m.id = q.message_id
                        AND m.account_id = $reserved COLLATE BINARY)));
            """, cancellationToken, transaction,
            ("$account", accountId), ("$reserved", LegacySampleMailboxIdentity.AccountId));
        if (held != 0)
            throw new InvalidOperationException(
                "Account archive includes retained legacy sample queue history that needs review. No queue rows were deleted.");
    }

    private static async Task RequireNoLegacySampleCrossAccountHistoryForDeletionAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId,
        CancellationToken cancellationToken)
    {
        // The full deletion selects each table by account OR by actual message
        // owner. A malformed cross-account link can therefore erase retained
        // queue/review or provider route evidence during an ordinary deletion.
        var held = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM operation_queue q
                WHERE (q.account_id = $account COLLATE BINARY OR EXISTS(
                    SELECT 1 FROM messages m WHERE m.id = q.message_id
                      AND m.account_id = $account COLLATE BINARY))
                  AND (q.account_id = $reserved COLLATE BINARY OR EXISTS(
                    SELECT 1 FROM messages m WHERE m.id = q.message_id
                      AND m.account_id = $reserved COLLATE BINARY)))
              OR EXISTS(SELECT 1 FROM provider_message_aliases a
                WHERE (a.account_id = $account COLLATE BINARY OR EXISTS(
                    SELECT 1 FROM messages m WHERE m.id = a.message_id
                      AND m.account_id = $account COLLATE BINARY))
                  AND (a.account_id = $reserved COLLATE BINARY OR EXISTS(
                    SELECT 1 FROM messages m WHERE m.id = a.message_id
                      AND m.account_id = $reserved COLLATE BINARY)))
              OR EXISTS(SELECT 1 FROM provider_message_locations l
                WHERE (l.account_id = $account COLLATE BINARY OR EXISTS(
                    SELECT 1 FROM messages m WHERE m.id = l.message_id
                      AND m.account_id = $account COLLATE BINARY))
                  AND (l.account_id = $reserved COLLATE BINARY OR EXISTS(
                    SELECT 1 FROM messages m WHERE m.id = l.message_id
                      AND m.account_id = $reserved COLLATE BINARY)));
            """, cancellationToken, transaction,
            ("$account", accountId), ("$reserved", LegacySampleMailboxIdentity.AccountId));
        if (held != 0)
            throw new InvalidOperationException(
                "Account deletion includes retained legacy sample queue or provider history that needs review. No account rows were deleted.");
    }
}
