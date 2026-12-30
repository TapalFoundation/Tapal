using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private const string LegacySamplePimWriteHold =
        "This contact or calendar identity needs legacy sample review. No personal-information rows were changed.";
    private const string PimOwnerCollisionHold =
        "A stored contact or calendar event belongs to a different account. No personal-information rows were changed.";
    private const int MaximumCalendarFamilyAdmissionRows = 10_000;
    private const int MaximumCalendarUpsertAdmissionRows = 100_000;
    private const int MaximumCalendarFamilyIdentityBytes = 65_536;
    private const long MaximumCalendarFamilyAdmissionBytes = 64L * 1024 * 1024;
    private static readonly UTF8Encoding StrictCalendarIdentityEncoding = new(false, true);

    private static void RequireNonLegacySamplePersonalInformationAccount(string accountId)
    {
        if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId))
            throw new InvalidOperationException(LegacySamplePimWriteHold);
    }

    private static async Task RequireWritableLegacySampleContactTargetAsync(
        SqliteConnection connection, SqliteTransaction transaction, string? contactId,
        string? incomingSourceAccountId, CancellationToken cancellationToken)
    {
        if (LegacySamplePimIdentity.IsContactIdCandidate(contactId) ||
            LegacySampleMailboxIdentity.IsReservedAccountId(incomingSourceAccountId))
            throw new InvalidOperationException(LegacySamplePimWriteHold);

        var command = CreateCommand(connection, """
            SELECT source_account_id FROM contacts WHERE id = $id COLLATE BINARY LIMIT 1;
            """, transaction);
        await using var profilePhysical1 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$id", contactId);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical2 = RetainProfileSqlResource(reader);
            try
            {
                if (await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(0) &&
                    LegacySampleMailboxIdentity.IsReservedAccountId(reader.GetString(0)))
                    throw new InvalidOperationException(LegacySamplePimWriteHold);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task RequireMatchingContactOwnerForUpsertAsync(
        SqliteConnection connection, SqliteTransaction transaction, Contact incoming,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, """
            SELECT EXISTS (
                SELECT 1 FROM contacts
                WHERE id = $id COLLATE BINARY
                  AND source_account_id IS NOT $sourceAccountId COLLATE BINARY
            );
            """, transaction);
        await using var profilePhysical3 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$id", incoming.Id);
            AddParameter(command, "$sourceAccountId", incoming.SourceAccountId);
            if (await command.ExecuteScalarAsync(cancellationToken) is not long mismatch || mismatch != 0)
                throw new InvalidOperationException(PimOwnerCollisionHold);

        }
        catch (Exception profileBodyFailure)
        {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task RequireWritableLegacySampleCalendarTargetAsync(
        SqliteConnection connection, SqliteTransaction transaction, CalendarEvent incoming,
        CancellationToken cancellationToken)
    {
        if (LegacySamplePimIdentity.IsCalendarCandidate(incoming) ||
            LegacySamplePimIdentity.IsCalendarEventIdCandidate(incoming.RecurrenceParentId))
            throw new InvalidOperationException(LegacySamplePimWriteHold);
        RequireBoundedCalendarUpsertIdentity(incoming.Id, required: true);
        RequireBoundedCalendarUpsertIdentity(incoming.ExternalUid, required: false);
        RequireBoundedCalendarUpsertIdentity(incoming.SourceAccountId, required: false);
        RequireBoundedCalendarUpsertIdentity(incoming.RecurrenceParentId, required: false);

        var command = CreateCommand(connection, """
            SELECT
                CASE WHEN typeof(id) = 'text' AND length(CAST(id AS BLOB)) BETWEEN 1 AND $maximumBytes
                    THEN id ELSE NULL END,
                CASE WHEN typeof(external_uid) = 'text' AND length(CAST(external_uid AS BLOB)) <= $maximumBytes
                    THEN external_uid ELSE NULL END,
                CASE WHEN typeof(source_account_id) = 'text' AND length(CAST(source_account_id AS BLOB)) <= $maximumBytes
                    THEN source_account_id ELSE NULL END,
                CASE WHEN typeof(id) != 'text' OR length(CAST(id AS BLOB)) NOT BETWEEN 1 AND $maximumBytes
                    OR (external_uid IS NOT NULL AND
                        (typeof(external_uid) != 'text' OR length(CAST(external_uid AS BLOB)) > $maximumBytes))
                    OR (source_account_id IS NOT NULL AND
                        (typeof(source_account_id) != 'text' OR length(CAST(source_account_id AS BLOB)) > $maximumBytes))
                    THEN 1 ELSE 0 END,
                source_account_id IS NOT $sourceAccountId COLLATE BINARY
            FROM calendar_events
            WHERE id = $id COLLATE BINARY OR id = $parentId COLLATE BINARY;
            """, transaction);
        await using var profilePhysical4 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$id", incoming.Id);
            AddParameter(command, "$parentId", incoming.RecurrenceParentId);
            AddParameter(command, "$sourceAccountId", incoming.SourceAccountId);
            AddParameter(command, "$maximumBytes", MaximumCalendarFamilyIdentityBytes);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical5 = RetainProfileSqlResource(reader);
            try
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    if (reader.GetInt64(3) != 0)
                        throw new InvalidDataException("A stored calendar identity exceeds its supported limit or has an invalid type.");
                    RequireWritableLegacySampleCalendarRow(reader);
                    if (reader.GetInt64(4) != 0)
                        throw new InvalidOperationException(PimOwnerCollisionHold);
                }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static void RequireBoundedCalendarUpsertIdentity(string? value, bool required)
    {
        if (required && string.IsNullOrEmpty(value))
            throw new InvalidDataException("A calendar event has no stable local ID.");
        if (value is not null && StrictCalendarIdentityEncoding.GetByteCount(value) > MaximumCalendarFamilyIdentityBytes)
            throw new InvalidDataException("A calendar identity exceeds its supported byte limit.");
    }

    private static async Task<(int Rows, long IdentityBytes)> RequireMatchingCalendarChildrenForUpsertAsync(
        SqliteConnection connection, SqliteTransaction transaction, string parentId,
        string? expectedSourceAccountId, int remainingRows, long remainingIdentityBytes,
        CancellationToken cancellationToken)
    {
        if (remainingRows is < 0 or > MaximumCalendarFamilyAdmissionRows ||
            remainingIdentityBytes is < 0 or > MaximumCalendarFamilyAdmissionBytes)
            throw new InvalidDataException("The calendar family admission budget is invalid.");
        var command = CreateCommand(connection, """
            SELECT
                CASE WHEN typeof(id) = 'text' AND length(CAST(id AS BLOB)) BETWEEN 1 AND $maximumBytes
                    THEN id ELSE NULL END,
                CASE WHEN typeof(external_uid) = 'text' AND length(CAST(external_uid AS BLOB)) <= $maximumBytes
                    THEN external_uid ELSE NULL END,
                CASE WHEN typeof(source_account_id) = 'text' AND length(CAST(source_account_id AS BLOB)) <= $maximumBytes
                    THEN source_account_id ELSE NULL END,
                CASE WHEN typeof(id) != 'text' OR length(CAST(id AS BLOB)) NOT BETWEEN 1 AND $maximumBytes
                    OR (external_uid IS NOT NULL AND
                        (typeof(external_uid) != 'text' OR length(CAST(external_uid AS BLOB)) > $maximumBytes))
                    OR (source_account_id IS NOT NULL AND
                        (typeof(source_account_id) != 'text' OR length(CAST(source_account_id AS BLOB)) > $maximumBytes))
                    THEN 1 ELSE 0 END,
                source_account_id IS NOT $sourceAccountId COLLATE BINARY,
                length(CAST(id AS BLOB)) +
                    COALESCE(length(CAST(external_uid AS BLOB)), 0) +
                    COALESCE(length(CAST(source_account_id AS BLOB)), 0)
            FROM calendar_events
            WHERE recurrence_parent_id = $parentId COLLATE BINARY
            LIMIT $remainingRowsPlusOne;
            """, transaction);
        await using var profilePhysical6 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$parentId", parentId);
            AddParameter(command, "$sourceAccountId", expectedSourceAccountId);
            AddParameter(command, "$maximumBytes", MaximumCalendarFamilyIdentityBytes);
            AddParameter(command, "$remainingRowsPlusOne", remainingRows + 1);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical7 = RetainProfileSqlResource(reader);
            try
            {
                var rows = 0;
                long identityBytes = 0;
                while (await reader.ReadAsync(cancellationToken))
                {
                    if (rows == remainingRows || reader.GetInt64(3) != 0)
                        throw new InvalidDataException("The calendar family exceeds its identity row or byte limits or has an invalid type.");
                    var rowBytes = reader.GetInt64(5);
                    if (rowBytes < 0 || rowBytes > remainingIdentityBytes - identityBytes)
                        throw new InvalidDataException("The calendar family exceeds its identity byte limit.");
                    rows++;
                    identityBytes += rowBytes;
                    RequireWritableLegacySampleCalendarRow(reader);
                    if (reader.GetInt64(4) != 0)
                        throw new InvalidOperationException(PimOwnerCollisionHold);
                }
                return (rows, identityBytes);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task RequireWritableLegacySampleCalendarFamilyAsync(
        SqliteConnection connection, SqliteTransaction transaction, string? eventId,
        CancellationToken cancellationToken)
    {
        if (LegacySamplePimIdentity.IsCalendarEventIdCandidate(eventId))
            throw new InvalidOperationException(LegacySamplePimWriteHold);

        // Bound managed materialization even if an older or malformed database
        // contains an oversized value or an unexpectedly large recurrence family.
        var command = CreateCommand(connection, """
            SELECT
                CASE WHEN typeof(id) = 'text' AND length(CAST(id AS BLOB)) BETWEEN 1 AND $maximumBytes
                    THEN id ELSE NULL END,
                CASE WHEN typeof(external_uid) = 'text' AND length(CAST(external_uid AS BLOB)) <= $maximumBytes
                    THEN external_uid ELSE NULL END,
                CASE WHEN typeof(source_account_id) = 'text' AND length(CAST(source_account_id AS BLOB)) <= $maximumBytes
                    THEN source_account_id ELSE NULL END,
                CASE WHEN typeof(id) != 'text' OR length(CAST(id AS BLOB)) NOT BETWEEN 1 AND $maximumBytes
                    OR (external_uid IS NOT NULL AND
                        (typeof(external_uid) != 'text' OR length(CAST(external_uid AS BLOB)) > $maximumBytes))
                    OR (source_account_id IS NOT NULL AND
                        (typeof(source_account_id) != 'text' OR length(CAST(source_account_id AS BLOB)) > $maximumBytes))
                    THEN 1 ELSE 0 END
            FROM calendar_events
            WHERE id = $id COLLATE BINARY OR recurrence_parent_id = $id COLLATE BINARY
            LIMIT $maximumRowsPlusOne;
            """, transaction);
        await using var profilePhysical8 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$id", eventId);
            AddParameter(command, "$maximumBytes", MaximumCalendarFamilyIdentityBytes);
            AddParameter(command, "$maximumRowsPlusOne", MaximumCalendarFamilyAdmissionRows + 1);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical9 = RetainProfileSqlResource(reader);
            try
            {
                var scanned = 0;
                while (await reader.ReadAsync(cancellationToken))
                {
                    if (++scanned > MaximumCalendarFamilyAdmissionRows || reader.GetInt64(3) != 0)
                        throw new InvalidDataException("The calendar family cannot be safely admitted within its identity limits.");
                    RequireWritableLegacySampleCalendarRow(reader);
                }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical9.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static void RequireWritableLegacySampleCalendarRow(SqliteDataReader reader)
    {
        if (LegacySamplePimIdentity.IsCalendarIdentityCandidate(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2)))
            throw new InvalidOperationException(LegacySamplePimWriteHold);
    }
}
