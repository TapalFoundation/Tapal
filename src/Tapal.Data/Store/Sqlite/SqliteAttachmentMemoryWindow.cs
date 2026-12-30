using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IAttachmentMemoryWindowService
{
    public async Task<AttachmentMemoryWindowPage> SearchAttachmentWindowAsync(
        AttachmentMemoryQuery query,
        PageRequest page,
        AttachmentMemoryWindowReceipt? expectedWindow,
        CancellationToken cancellationToken)
    {
        var result = await SearchAttachmentMemoryCoreAsync(
            query, page, expectedWindow, coherentWindow: true,
            cancellationToken).ConfigureAwait(false);
        return new AttachmentMemoryWindowPage(result.Page,
            result.Receipt ?? throw new InvalidDataException(
                "The Files search did not establish a local source cohort."));
    }

    private static void ValidateAttachmentMemoryFilters(AttachmentMemoryQuery query)
    {
        if (query.SenderContains is { Length: > AttachmentMemoryQuery.MaximumSenderCharacters } ||
            query.ExactContentType is { Length: > AttachmentMemoryQuery.MaximumContentTypeCharacters } ||
            query.ExactContentType is not null && string.IsNullOrWhiteSpace(query.ExactContentType) ||
            query.ExactContentType is not null && query.ContentTypePrefix is not null ||
            query.MinimumSizeBytes is < 0 || query.MaximumSizeBytes is < 0 ||
            query.MinimumSizeBytes is { } minimum && query.MaximumSizeBytes is { } maximum && minimum > maximum ||
            query.DateAtOrAfterUtc is { } start && query.DateBeforeUtc is { } end && start >= end)
            throw new ArgumentException("The Files metadata filters are invalid.", nameof(query));
        if (query.ScopedAccountIncarnationId is { } incarnation &&
            (query.AccountIds is not { Count: 1 } || string.IsNullOrWhiteSpace(query.AccountIds[0]) ||
             !Guid.TryParseExact(incarnation, "N", out var parsed) || parsed == Guid.Empty ||
             !string.Equals(parsed.ToString("N"), incarnation, StringComparison.Ordinal)))
            throw new ArgumentException("The Files account incarnation needs one exact account.", nameof(query));
    }

    private static (AttachmentMemoryQuery Snapshot, string Fingerprint)
        CaptureAttachmentMemoryQuery(AttachmentMemoryQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(query.AccountIds);
        ValidateAttachmentMemoryFilters(query);
        if (query.Query is { Length: > AttachmentMemoryQuery.MaximumQueryCharacters } ||
            query.ContentTypePrefix is { Length: > AttachmentMemoryQuery.MaximumContentTypeCharacters })
            throw new ArgumentException("The Files search is too large.", nameof(query));
        // Bound raw caller work before filtering whitespace or duplicates.
        // The legacy search truncates to 64 distinct accounts; this coherent
        // route refuses an oversized or malformed scope instead.
        if (query.AccountIds.Count > 64)
            throw new ArgumentException("The Files account scope is too large.", nameof(query));
        var accounts = new List<string>(query.AccountIds.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rawCount = 0;
        foreach (var account in query.AccountIds)
        {
            if (++rawCount > 64 || account is null or { Length: > 1024 })
                throw new ArgumentException("The Files account scope is too large.", nameof(query));
            if (!string.IsNullOrWhiteSpace(account) && seen.Add(account))
                accounts.Add(account);
        }
        var snapshot = query with { AccountIds = accounts.ToArray() };
        // JSON carries unambiguous field/array boundaries and the exact
        // normalized account scope later passed to BuildAttachmentMemorySql.
        var scope = JsonSerializer.Serialize(new
        {
            Text = snapshot.Query,
            Accounts = accounts,
            TypePrefix = snapshot.ContentTypePrefix,
            snapshot.ExactContentType, snapshot.SenderContains,
            DateAtOrAfterUtc = snapshot.DateAtOrAfterUtc?.ToUniversalTime(),
            DateBeforeUtc = snapshot.DateBeforeUtc?.ToUniversalTime(),
            snapshot.MinimumSizeBytes, snapshot.MaximumSizeBytes,
            snapshot.ScopedAccountIncarnationId
        });
        return (snapshot,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)))
                .ToLowerInvariant());
    }

    private static bool IsCanonicalWindowFingerprint(string? value) =>
        value is { Length: 64 } && value.All(static character =>
            character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private async Task<(PageResult<AttachmentMemoryItem> Page,
        AttachmentMemoryWindowReceipt? Receipt)> SearchAttachmentMemoryCoreAsync(
        AttachmentMemoryQuery query,
        PageRequest page,
        AttachmentMemoryWindowReceipt? expectedWindow, bool coherentWindow,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(page);
        if (expectedWindow is not null &&
            (!coherentWindow ||
             !IsValidMessageIncarnation(expectedWindow.CohortToken) ||
             !IsCanonicalWindowFingerprint(expectedWindow.QueryFingerprint)))
            throw new InvalidDataException(
                "The Files source receipt is invalid. Refresh from the first page.");
        if (coherentWindow && page.Offset > 0 && expectedWindow is null)
            throw new InvalidDataException(
                "A Files continuation needs its first page's source receipt.");
        string? fingerprint = null;
        // New metadata callers use the same bounded immutable capture even on
        // the legacy result API. Default legacy text/account behavior is retained.
        if (coherentWindow || query.SenderContains is not null || query.ExactContentType is not null ||
            query.DateAtOrAfterUtc is not null || query.DateBeforeUtc is not null ||
            query.MinimumSizeBytes is not null || query.MaximumSizeBytes is not null ||
            query.ScopedAccountIncarnationId is not null)
        {
            var captured = CaptureAttachmentMemoryQuery(query);
            query = captured.Snapshot;
            if (coherentWindow) fingerprint = captured.Fingerprint;
        }
        else
            ValidateAttachmentMemoryFilters(query);
        if (page.Offset < 0 || page.Limit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(page), "Attachment paging requires a nonnegative offset and positive limit.");
        }

        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            var limit = Math.Clamp(page.Limit, 1, 200);
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
                // The coherent API sources membership directly from base tables. Its
                // cohort cannot certify direct writes to the optional FTS virtual index.
                var (fromClause, whereClause, parameters) = BuildAttachmentMemorySql(
                    query, coherentWindow ? false : options.EnableFullTextSearch);
                // Cohort (or legacy COUNT) and page rows share one SQLite snapshot.
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    // Live coherent Files still uses the original relational substring source.
                    // Only an explicitly selected legacy prefix query admits the new index.
                    FilesSearchIndexSnapshot? selectedIndex = null;
                    if (!coherentWindow && options.EnableFullTextSearch && !string.IsNullOrWhiteSpace(query.Query))
                        selectedIndex = await RequireFilesSearchIndexSnapshotAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                    AttachmentMemoryWindowReceipt? receipt = null;
                    if (coherentWindow)
                    {
                        // This first read pins the same SQLite snapshot used by COUNT and
                        // SELECT. A continuation must name both this source cohort and the
                        // exact normalized search scope.
                        var cohortCommand = CreateCommand(connection,
                            "SELECT token FROM attachment_memory_cohort WHERE singleton = 1;",
                            transaction);
                        await using var profilePhysical4 = RetainProfileSqlResource(cohortCommand);
                        try
                        {
                            var observed = await cohortCommand.ExecuteScalarAsync(cancellationToken);
                            if (observed is not string cohortToken ||
                                !IsValidMessageIncarnation(cohortToken))
                                throw new InvalidDataException("The Files source cohort is unavailable.");
                            receipt = new AttachmentMemoryWindowReceipt(cohortToken, fingerprint!);
                            if (expectedWindow is not null &&
                                (!string.Equals(expectedWindow.CohortToken, cohortToken,
                                    StringComparison.Ordinal) ||
                                 !string.Equals(expectedWindow.QueryFingerprint, fingerprint,
                                    StringComparison.Ordinal)))
                                throw new InvalidDataException(
                                    "The Files source changed. Refresh from the first page.");

                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    if (query.ScopedAccountIncarnationId is { } expectedAccountIncarnation)
                    {
                        // Membership alone could turn a removed/replaced account into an
                        // apparent empty result. Observe the actual account in this same
                        // cohort/count/page transaction before certifying an empty page.
                        var accountCommand = CreateCommand(connection,
                            "SELECT account_incarnation_id FROM accounts WHERE id = $filesAccountId;",
                            transaction);
                        await using var profilePhysicalScopedFilesAccount = RetainProfileSqlResource(accountCommand);
                        try
                        {
                            AddParameter(accountCommand, "$filesAccountId", query.AccountIds[0]);
                            var observedAccount = await accountCommand.ExecuteScalarAsync(cancellationToken);
                            if (observedAccount is not string actualAccountIncarnation ||
                                !string.Equals(actualAccountIncarnation, expectedAccountIncarnation, StringComparison.Ordinal))
                                throw new InvalidDataException("The selected Files account changed. Select its current source and refresh.");
                        }
                        catch (Exception profileBodyFailure)
                        {
                            profilePhysicalScopedFilesAccount.RecordBodyFailure(profileBodyFailure);
                            ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure);
                            throw;
                        }
                    }
                    var countCommand = CreateCommand(
                        connection,
                        $"SELECT COUNT(*) {fromClause} {whereClause};", transaction);
                    await using var profilePhysical5 = RetainProfileSqlResource(countCommand);
                    try
                    {
                        foreach (var parameter in parameters)
                        {
                            AddParameter(countCommand, parameter.Name, parameter.Value);
                        }

                        var total = Convert.ToInt64(
                            await countCommand.ExecuteScalarAsync(cancellationToken),
                            CultureInfo.InvariantCulture);
                        if (total < 0)
                            throw new InvalidDataException("The attachment index count is invalid.");
                        if (total > int.MaxValue)
                            throw new InvalidDataException("The Files result exceeds the supported paging range. Narrow the search.");
                        // A continuation outside the current snapshot is stale, not a proven
                        // empty or terminal page. Offset zero is the only valid empty query.
                        if (page.Offset > 0 && page.Offset >= total)
                            throw new InvalidDataException("The requested attachment page is no longer within the index. Refresh Files.");

                        var command = CreateCommand(
                            connection,
            $"""
            SELECT attachment.id,
                   attachment.file_name,
                   attachment.content_type,
                   attachment.size_bytes,
                   attachment.content_hash,
                   attachment.storage_key,
                   message.id,
                   account.id,
                   account.display_name,
                   account.primary_address,
                   account.is_enabled,
                   message.subject,
                   message.from_address,
                   message.date_utc,
                   (
                       SELECT COUNT(*)
                       FROM attachments AS matching_attachment
                       JOIN messages AS matching_message ON matching_message.id = matching_attachment.message_id
                       WHERE matching_attachment.content_hash = attachment.content_hash
                         AND matching_message.account_id <> '{LegacySampleMailboxIdentity.AccountId}'
                   ) AS matching_content_count,
                   attachment.mime_metadata_known,
                   attachment.content_id,
                   attachment.disposition,
                   message.has_known_date,
                   (SELECT v.incarnation FROM message_row_incarnations AS v
                    WHERE v.message_id = message.id) AS source_message_incarnation,
                   account.account_incarnation_id,
                   (SELECT v.incarnation FROM attachment_row_incarnations AS v
                    WHERE v.attachment_id = attachment.id) AS attachment_row_incarnation
            {fromClause}
            {whereClause}
            ORDER BY message.date_utc DESC, attachment.file_name COLLATE NOCASE, attachment.id
            LIMIT $limit OFFSET $offset;
            """, transaction);
                        await using var profilePhysical6 = RetainProfileSqlResource(command);
                        try
                        {
                            foreach (var parameter in parameters)
                            {
                                AddParameter(command, parameter.Name, parameter.Value);
                            }

                            AddParameter(command, "$limit", limit);
                            AddParameter(command, "$offset", page.Offset);

                            var items = new List<AttachmentMemoryItem>(limit);
                            {
                                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                                await using var profilePhysical7 = RetainProfileSqlResource(reader);
                                try
                                {
                                    while (await reader.ReadAsync(cancellationToken))
                                    {
                                        var attachment = new AttachmentMetadata(
                                            Id: reader.GetString(0),
                                            FileName: reader.GetString(1),
                                            ContentType: reader.GetString(2),
                                            SizeBytes: reader.GetInt64(3),
                                            ContentHash: reader.GetString(4),
                                            StorageKey: reader.GetString(5))
                                        {
                                            MimeMetadata = reader.GetInt32(15) == 1
                                                ? new AttachmentMimeMetadata(
                                                    reader.IsDBNull(16) ? null : reader.GetString(16),
                                                    reader.IsDBNull(17) ? null : reader.GetString(17))
                                                : null
                                        };
                                        items.Add(new AttachmentMemoryItem(
                                            attachment,
                                            MessageId: reader.GetString(6),
                                            AccountId: reader.GetString(7),
                                            AccountDisplayName: reader.GetString(8),
                                            AccountAddress: reader.GetString(9),
                                            IsAccountEnabled: reader.GetInt64(10) != 0,
                                            MessageSubject: reader.GetString(11),
                                            Sender: reader.GetString(12),
                                            MessageDate: ParseInstant(reader.GetString(13)),
                                            MatchingContentCount: checked((int)reader.GetInt64(14)),
                                            IsAvailableLocally: File.Exists(blobStore.ResolveStorageKey(attachment.StorageKey)))
                                        {
                                            HasKnownMessageDate = reader.GetInt64(18) == 1,
                                            SourceMessageLocalIncarnationToken = reader.GetValue(19) is string messageIncarnation &&
                                                IsValidMessageIncarnation(messageIncarnation) ? messageIncarnation : null,
                                            AccountIncarnationId = reader.GetValue(20) is string accountIncarnation &&
                                                Guid.TryParseExact(accountIncarnation, "N", out var parsedAccountIncarnation) &&
                                                parsedAccountIncarnation != Guid.Empty &&
                                                string.Equals(parsedAccountIncarnation.ToString("N"), accountIncarnation, StringComparison.Ordinal)
                                                    ? accountIncarnation : null,
                                            AttachmentRowIncarnationToken = reader.GetValue(21) is string attachmentIncarnation &&
                                                IsValidMessageIncarnation(attachmentIncarnation)
                                                    ? attachmentIncarnation : null
                                        });
                                        if (coherentWindow &&
                                            (items[^1].AttachmentRowIncarnationToken is null ||
                                             items[^1].SourceMessageLocalIncarnationToken is null ||
                                             items[^1].AccountIncarnationId is null))
                                            throw new InvalidDataException(
                                                "A Files result has no verified local source incarnation.");
                                    }
                                }
                                catch (Exception profileBodyFailure)
                                {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                            }

                            if (items.Count != Math.Min((long)limit, total - page.Offset))
                                throw new InvalidDataException("The attachment index page does not match its snapshot count.");
                            // An index receipt is scoped to this exact original read transaction.
                            // A live coherent receipt continues to name its base-table cohort only.
                            if (selectedIndex is not null)
                                await RequireSameFilesSearchIndexSnapshotAsync(connection, transaction, selectedIndex, cancellationToken).ConfigureAwait(false);
                            await transaction.CommitAsync(cancellationToken);

                            return (new PageResult<AttachmentMemoryItem>(
                                items,
                                page.Offset,
                                limit,
                                total,
                                (long)page.Offset + items.Count < total), receipt);

                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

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
