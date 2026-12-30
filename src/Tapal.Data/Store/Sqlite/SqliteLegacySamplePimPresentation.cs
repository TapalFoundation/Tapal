using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // All values below are source-owned constants. A matching row is held from
    // combined presentation, not deleted or classified as proven fixture data.
    // IS NOT is NULL-safe: ordinary local PIM has NULL source_account_id.
    private const string VisibleLegacySampleContactPredicateSql =
        "contacts.id COLLATE BINARY NOT IN ('" + LegacySamplePimIdentity.MayaContactId +
        "', '" + LegacySamplePimIdentity.FinanceContactId +
        "', '" + LegacySamplePimIdentity.AssistantContactId +
        "', '" + LegacySamplePimIdentity.SecurityContactId +
        "') AND contacts.source_account_id COLLATE BINARY IS NOT '" +
        LegacySampleMailboxIdentity.AccountId + "'";

    private static string VisibleLegacySampleCalendarPredicateSql(string tableAlias)
    {
        // Internal SQL table names only; never concatenate caller-supplied data.
        if (tableAlias is not ("calendar_events" or "e"))
            throw new ArgumentOutOfRangeException(nameof(tableAlias));
        return $"{tableAlias}.id COLLATE BINARY <> '{LegacySamplePimIdentity.BoardReviewEventId}' " +
               $"AND {tableAlias}.external_uid COLLATE BINARY IS NOT '{LegacySamplePimIdentity.BoardReviewExternalUid}' " +
               $"AND {tableAlias}.source_account_id COLLATE BINARY IS NOT '{LegacySampleMailboxIdentity.AccountId}'";
    }
}
