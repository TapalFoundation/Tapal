using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

// Uncalled inspection only. It never decides which account should own an old row.
public sealed partial class SqliteLocalMailStore : IHistoricalMailOwnershipObserver
{
    private const int OwnershipCandidateLimit = 1024;
    private const int OwnershipFactLimit = 64;
    private const int OwnershipIdentityLimit = 256;
    private const int OwnershipResultIdentityBytes = 64 * 1024;
    private const int OwnershipCountCeiling = 65;
    private static readonly UTF8Encoding OwnershipUtf8 = new(false, true);

    public async Task<HistoricalMailOwnershipObservation> ObserveHistoricalMailOwnershipAsync(
        string accountId,
        HistoricalMailOwnershipCursor? cursor,
        CancellationToken cancellationToken)
    {
        if (accountId is null || accountId.Length > OwnershipIdentityLimit ||
            string.IsNullOrWhiteSpace(accountId))
            throw new ArgumentException("A bounded account ID is required.", nameof(accountId));
        try
        {
            if (OwnershipUtf8.GetByteCount(accountId) > OwnershipIdentityLimit)
                throw new ArgumentException("A bounded account ID is required.", nameof(accountId));
        }
        catch (EncoderFallbackException exception)
        {
            throw new ArgumentException("An account ID requires valid UTF-8 text.", nameof(accountId), exception);
        }
        cursor ??= new HistoricalMailOwnershipCursor();

        try
        {
            var lease = await AcquireOperationLeaseAsync(cancellationToken);
            await using var profilePhysical1 = RetainProfileSqlResource(lease);
            using var leaseExecution = profilePhysical1.EnterLifecycleExecution();
            try
            {
                await InitializeCoreAsync(cancellationToken);
                var connection = await OpenConnectionAsync(cancellationToken);
                await using var profilePhysical2 = RetainProfileSqlResource(connection);
                try
                {
                    var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                    using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                    try
                    {
                        // This observer decodes CAST(TEXT AS BLOB) as strict UTF-8. Do not
                        // certify a clean historical database with a different encoding.
                        var databaseEncoding = await ScalarAsync<string>(connection,
                            "PRAGMA encoding;", cancellationToken, transaction);
                        if (!string.Equals(databaseEncoding, "UTF-8", StringComparison.OrdinalIgnoreCase))
                            throw new NotSupportedException("Historical mail ownership text encoding is unavailable.");

                        // This account read pins the main database snapshot shared by
                        // the witness and both bounded association scans.
                        var exists = await ScalarAsync<long>(connection,
                            "SELECT EXISTS(SELECT 1 FROM accounts WHERE id = $account COLLATE BINARY);",
                            cancellationToken, transaction, ("$account", accountId)) == 1;
                        // Lease acquisition, migration checks, and opening a deferred
                        // transaction can wait. Date the observation only after a read
                        // has actually pinned the snapshot that the scan will report.
                        var observedAt = DateTimeOffset.UtcNow;
                        var facts = new List<HistoricalMailOwnershipFact>(OwnershipFactLimit);
                        var folderCount = 0;
                        var labelCount = 0;
                        var unassignedCount = 0;
                        var identityBytes = 0;
                        var factsOmitted = false;
                        var lastMessage = cursor.AfterMessageRowId;
                        var lastLink = cursor.AfterLabelLinkRowId;

                        void AddFact(HistoricalMailOwnershipFact fact)
                        {
                            var bytes = IdentityBytes(fact.MessageId) + IdentityBytes(fact.FolderId) +
                                IdentityBytes(fact.LabelId) + IdentityBytes(fact.MessageAccountId) +
                                IdentityBytes(fact.ContainerAccountId);
                            if (facts.Count >= OwnershipFactLimit || bytes > OwnershipResultIdentityBytes - identityBytes)
                            {
                                factsOmitted = true;
                                return;
                            }
                            identityBytes += bytes;
                            facts.Add(fact);
                        }

                        var moreMessages = false;
                        var messageSql = MessageOwnershipSql + (cursor.AfterMessageRowId is null
                            ? " WHERE m.rowid >= $after ORDER BY m.rowid LIMIT $maximum;"
                            : " WHERE m.rowid > $after ORDER BY m.rowid LIMIT $maximum;");
                        {
                            var command = CreateCommand(connection, messageSql, transaction);
                            await using var profilePhysical4 = RetainProfileSqlResource(command);
                            try
                            {
                                AddParameter(command, "$after", cursor.AfterMessageRowId ?? long.MinValue);
                                AddParameter(command, "$maximum", OwnershipCandidateLimit + 1);
                                AddParameter(command, "$identityCap", OwnershipIdentityLimit);
                                AddParameter(command, "$account", accountId);
                                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                                await using var profilePhysical5 = RetainProfileSqlResource(reader);
                                try
                                {
                                    var examined = 0;
                                    while (await reader.ReadAsync(cancellationToken))
                                    {
                                        if (examined++ == OwnershipCandidateLimit) { moreMessages = true; break; }
                                        lastMessage = reader.GetInt64(0);
                                        var malformed = Flag(reader, 11);
                                        var messageId = SafeIdentity(reader, 1, ref malformed);
                                        var messageAccount = SafeIdentity(reader, 2, ref malformed);
                                        var folderId = SafeIdentity(reader, 3, ref malformed);
                                        var folderAccount = SafeIdentity(reader, 4, ref malformed);
                                        var folderMissing = Flag(reader, 5);
                                        var messageAccountMissing = Flag(reader, 6);
                                        var folderAccountMissing = Flag(reader, 7);
                                        var foreign = !folderMissing && Flag(reader, 10);
                                        var issue = (folderMissing ? HistoricalMailOwnershipIssue.MissingFolder : HistoricalMailOwnershipIssue.None) |
                                            (foreign ? HistoricalMailOwnershipIssue.ForeignFolder : HistoricalMailOwnershipIssue.None) |
                                            (messageAccountMissing || (!folderMissing && folderAccountMissing)
                                                ? HistoricalMailOwnershipIssue.MissingAccount : HistoricalMailOwnershipIssue.None) |
                                            (malformed ? HistoricalMailOwnershipIssue.OversizedIdentity : HistoricalMailOwnershipIssue.None);
                                        if (issue == HistoricalMailOwnershipIssue.None) continue;
                                        var selected = Flag(reader, 8) || Flag(reader, 9);
                                        // A real account with an unsafe/oversized ID cannot be
                                        // requested through this bounded per-account API either.
                                        var unassigned = (messageAccountMissing || messageAccount is null) &&
                                            (folderAccountMissing || folderAccount is null);
                                        if (unassigned) unassignedCount = Saturate(unassignedCount);
                                        if (!selected) continue;
                                        folderCount = Saturate(folderCount);
                                        AddFact(new HistoricalMailOwnershipFact(
                                            HistoricalMailOwnershipLinkKind.Folder, issue,
                                            messageId, folderId, null, messageAccount, folderAccount));
                                    }

                                }
                                catch (Exception profileBodyFailure)
                                {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }

                        var moreLinks = false;
                        var labelSql = LabelOwnershipSql + (cursor.AfterLabelLinkRowId is null
                            ? " WHERE ml.rowid >= $after ORDER BY ml.rowid LIMIT $maximum;"
                            : " WHERE ml.rowid > $after ORDER BY ml.rowid LIMIT $maximum;");
                        {
                            var command = CreateCommand(connection, labelSql, transaction);
                            await using var profilePhysical6 = RetainProfileSqlResource(command);
                            try
                            {
                                AddParameter(command, "$after", cursor.AfterLabelLinkRowId ?? long.MinValue);
                                AddParameter(command, "$maximum", OwnershipCandidateLimit + 1);
                                AddParameter(command, "$identityCap", OwnershipIdentityLimit);
                                AddParameter(command, "$account", accountId);
                                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                                await using var profilePhysical7 = RetainProfileSqlResource(reader);
                                try
                                {
                                    var examined = 0;
                                    while (await reader.ReadAsync(cancellationToken))
                                    {
                                        if (examined++ == OwnershipCandidateLimit) { moreLinks = true; break; }
                                        lastLink = reader.GetInt64(0);
                                        var malformed = Flag(reader, 12);
                                        var messageId = SafeIdentity(reader, 1, ref malformed);
                                        var labelId = SafeIdentity(reader, 2, ref malformed);
                                        var messageAccount = SafeIdentity(reader, 3, ref malformed);
                                        var labelAccount = SafeIdentity(reader, 4, ref malformed);
                                        var messageMissing = Flag(reader, 5);
                                        var labelMissing = Flag(reader, 6);
                                        var messageAccountMissing = Flag(reader, 7);
                                        var labelAccountMissing = Flag(reader, 8);
                                        var foreign = !messageMissing && !labelMissing && Flag(reader, 11);
                                        var issue = (messageMissing ? HistoricalMailOwnershipIssue.MissingMessage : HistoricalMailOwnershipIssue.None) |
                                            (labelMissing ? HistoricalMailOwnershipIssue.MissingLabel : HistoricalMailOwnershipIssue.None) |
                                            (foreign ? HistoricalMailOwnershipIssue.ForeignLabel : HistoricalMailOwnershipIssue.None) |
                                            ((!messageMissing && messageAccountMissing) ||
                                             (!labelMissing && labelAccountMissing)
                                                ? HistoricalMailOwnershipIssue.MissingAccount : HistoricalMailOwnershipIssue.None) |
                                            (malformed ? HistoricalMailOwnershipIssue.OversizedIdentity : HistoricalMailOwnershipIssue.None);
                                        if (issue == HistoricalMailOwnershipIssue.None) continue;
                                        var selected = Flag(reader, 9) || Flag(reader, 10);
                                        var unassigned = (messageAccountMissing || messageAccount is null) &&
                                            (labelAccountMissing || labelAccount is null);
                                        if (unassigned) unassignedCount = Saturate(unassignedCount);
                                        if (!selected) continue;
                                        labelCount = Saturate(labelCount);
                                        AddFact(new HistoricalMailOwnershipFact(
                                            HistoricalMailOwnershipLinkKind.Label, issue,
                                            messageId, null, labelId, messageAccount, labelAccount));
                                    }

                                }
                                catch (Exception profileBodyFailure)
                                {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }

                        var hasMore = moreMessages || moreLinks;
                        var complete = !hasMore && !factsOmitted &&
                            cursor.AfterMessageRowId is null && cursor.AfterLabelLinkRowId is null;
                        return new HistoricalMailOwnershipObservation(accountId, observedAt,
                            complete ? HistoricalMailOwnershipStatus.Complete : HistoricalMailOwnershipStatus.Partial,
                            exists, folderCount, labelCount, unassignedCount,
                            Array.AsReadOnly(facts.ToArray()), hasMore,
                            hasMore ? new HistoricalMailOwnershipCursor(lastMessage, lastLink) : null);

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
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var status = exception is LocalStoreFailureException failure &&
                failure.Message.StartsWith("Tapal cannot open this local mailbox because its migration history", StringComparison.Ordinal)
                ? HistoricalMailOwnershipStatus.UnsupportedHistory
                : HistoricalMailOwnershipStatus.Unavailable;
            return new HistoricalMailOwnershipObservation(accountId, DateTimeOffset.UtcNow,
                status, null, null, null, null, [], false, null);
        }
    }

    private static bool Flag(SqliteDataReader reader, int index) => reader.GetInt64(index) != 0;
    private static string? SafeIdentity(SqliteDataReader reader, int index, ref bool malformed)
    {
        if (reader.IsDBNull(index)) return null;
        var bytes = reader.GetFieldValue<byte[]>(index);
        try
        {
            // CAST(TEXT AS BLOB) uses this UTF-8 SQLite connection's encoding,
            // even if the database file itself stores UTF-16 text.
            if (bytes.Length is 0 or > OwnershipIdentityLimit)
            {
                malformed = true;
                return null;
            }
            var value = OwnershipUtf8.GetString(bytes);
            if (value.Length == 0 || OwnershipUtf8.GetByteCount(value) > OwnershipIdentityLimit)
            {
                malformed = true;
                return null;
            }
            return value;
        }
        catch (DecoderFallbackException) { malformed = true; return null; }
        catch (EncoderFallbackException) { malformed = true; return null; }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    private static int IdentityBytes(string? value) => value is null ? 0 : OwnershipUtf8.GetByteCount(value);
    private static int Saturate(int value) => value < OwnershipCountCeiling ? value + 1 : value;

    private const string MessageOwnershipSql = """
        SELECT m.rowid,
               CASE WHEN typeof(m.id)='text' AND length(CAST(m.id AS BLOB)) BETWEEN 1 AND $identityCap THEN CAST(m.id AS BLOB) END,
               CASE WHEN typeof(m.account_id)='text' AND length(CAST(m.account_id AS BLOB)) BETWEEN 1 AND $identityCap THEN CAST(m.account_id AS BLOB) END,
               CASE WHEN typeof(m.folder_id)='text' AND length(CAST(m.folder_id AS BLOB)) BETWEEN 1 AND $identityCap THEN CAST(m.folder_id AS BLOB) END,
               CASE WHEN typeof(f.account_id)='text' AND length(CAST(f.account_id AS BLOB)) BETWEEN 1 AND $identityCap THEN CAST(f.account_id AS BLOB) END,
               f.id IS NULL, ma.id IS NULL, fa.id IS NULL,
               m.account_id IS $account, f.account_id IS $account,
               m.account_id IS NOT f.account_id,
               (typeof(m.id)!='text' OR length(CAST(m.id AS BLOB)) NOT BETWEEN 1 AND $identityCap
                OR typeof(m.account_id)!='text' OR length(CAST(m.account_id AS BLOB)) NOT BETWEEN 1 AND $identityCap
                OR typeof(m.folder_id)!='text' OR length(CAST(m.folder_id AS BLOB)) NOT BETWEEN 1 AND $identityCap
                OR (f.id IS NOT NULL AND (typeof(f.account_id)!='text' OR length(CAST(f.account_id AS BLOB)) NOT BETWEEN 1 AND $identityCap)))
        FROM messages m
        LEFT JOIN folders f ON f.id=m.folder_id
        LEFT JOIN accounts ma ON ma.id=m.account_id
        LEFT JOIN accounts fa ON fa.id=f.account_id
        """;

    private const string LabelOwnershipSql = """
        SELECT ml.rowid,
               CASE WHEN typeof(ml.message_id)='text' AND length(CAST(ml.message_id AS BLOB)) BETWEEN 1 AND $identityCap THEN CAST(ml.message_id AS BLOB) END,
               CASE WHEN typeof(ml.label_id)='text' AND length(CAST(ml.label_id AS BLOB)) BETWEEN 1 AND $identityCap THEN CAST(ml.label_id AS BLOB) END,
               CASE WHEN typeof(m.account_id)='text' AND length(CAST(m.account_id AS BLOB)) BETWEEN 1 AND $identityCap THEN CAST(m.account_id AS BLOB) END,
               CASE WHEN typeof(l.account_id)='text' AND length(CAST(l.account_id AS BLOB)) BETWEEN 1 AND $identityCap THEN CAST(l.account_id AS BLOB) END,
               m.id IS NULL, l.id IS NULL, ma.id IS NULL, la.id IS NULL,
               m.account_id IS $account, l.account_id IS $account,
               m.account_id IS NOT l.account_id,
               (typeof(ml.message_id)!='text' OR length(CAST(ml.message_id AS BLOB)) NOT BETWEEN 1 AND $identityCap
                OR typeof(ml.label_id)!='text' OR length(CAST(ml.label_id AS BLOB)) NOT BETWEEN 1 AND $identityCap
                OR (m.id IS NOT NULL AND (typeof(m.account_id)!='text' OR length(CAST(m.account_id AS BLOB)) NOT BETWEEN 1 AND $identityCap))
                OR (l.id IS NOT NULL AND (typeof(l.account_id)!='text' OR length(CAST(l.account_id AS BLOB)) NOT BETWEEN 1 AND $identityCap)))
        FROM message_labels ml
        LEFT JOIN messages m ON m.id=ml.message_id
        LEFT JOIN labels l ON l.id=ml.label_id
        LEFT JOIN accounts ma ON ma.id=m.account_id
        LEFT JOIN accounts la ON la.id=l.account_id
        """;
}
