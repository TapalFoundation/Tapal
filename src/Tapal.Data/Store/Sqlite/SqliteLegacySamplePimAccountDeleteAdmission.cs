using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private static async Task RequireNoLegacySamplePimCandidatesForAccountDeletionAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId,
        CancellationToken cancellationToken)
    {
        // An ordinary account can still own a historical candidate ID or UID.
        // Account-scoped cleanup must not bypass the direct contact/event holds.
        var candidate = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM contacts
                WHERE source_account_id = $account
                  AND id COLLATE BINARY IN ($maya, $finance, $assistant, $security))
              OR EXISTS(SELECT 1 FROM calendar_events
                WHERE source_account_id = $account
                  AND (id = $event COLLATE BINARY OR external_uid = $uid COLLATE BINARY));
            """, cancellationToken, transaction,
            ("$account", accountId),
            ("$maya", LegacySamplePimIdentity.MayaContactId),
            ("$finance", LegacySamplePimIdentity.FinanceContactId),
            ("$assistant", LegacySamplePimIdentity.AssistantContactId),
            ("$security", LegacySamplePimIdentity.SecurityContactId),
            ("$event", LegacySamplePimIdentity.BoardReviewEventId),
            ("$uid", LegacySamplePimIdentity.BoardReviewExternalUid));
        if (candidate != 0)
            throw new InvalidOperationException(
                "Account cleanup includes a legacy sample contact or calendar identity that needs review. No account data was deleted.");
    }
}
