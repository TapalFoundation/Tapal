using System.Security.Cryptography;
using System.Text;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IAccountRemovalPhotoPointerPreimageStore
{
    private const int MaximumPhotoPointerPreimagePageSize = 128;

    public async Task<AccountRemovalPhotoPointerPreimagePage> ReadAccountRemovalPhotoPointerPreimagePageAsync(
        AccountRemovalSqlIntentStart request, AccountRemovalPhotoPointerPreimageCursor? cursor, int limit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var operation = ValidateRemovalIntentIdentity(
            request.AccountId, request.OperationId, request.ExpectedLocalGeneration);
        if (!Enum.IsDefined(request.Mode))
            throw new ArgumentOutOfRangeException(nameof(request));
        if (limit is < 1 or > MaximumPhotoPointerPreimagePageSize)
            throw new ArgumentOutOfRangeException(nameof(limit));
        var reviewed = request.ReviewedIdentity;
        if (reviewed is null || string.IsNullOrWhiteSpace(reviewed.PrimaryAddress) ||
            reviewed.PrimaryAddress.Length > 4096 || reviewed.PrimaryAddress.Any(char.IsControl) ||
            !Enum.IsDefined(reviewed.ProviderKind) ||
            !Guid.TryParseExact(reviewed.AccountIncarnationId, "N", out var incarnation) ||
            incarnation == Guid.Empty ||
            incarnation.ToString("N") != reviewed.AccountIncarnationId)
            throw new ArgumentException(
                "A reviewed account identity with a canonical incarnation is required.", nameof(request));
        if (cursor is not null &&
            (cursor.AccountId != request.AccountId || cursor.OperationId != request.OperationId ||
             cursor.LocalGeneration != request.ExpectedLocalGeneration || cursor.Mode != request.Mode ||
             cursor.AccountIncarnationId != reviewed.AccountIncarnationId ||
             cursor.AfterContactId is null || cursor.AfterContactId.Length is < 1 or > 512))
            throw new ArgumentException("The page cursor does not belong to this reviewed operation.", nameof(cursor));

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
                    var intent = await ReadAccountRemovalSqlIntentAsync(
                        connection, transaction, request.AccountId, cancellationToken)
                        ?? throw new InvalidOperationException("The exact SQL removal intent is missing.");
                    RequireMatchingRemovalIntent(intent, operation, request.ExpectedLocalGeneration, request.Mode);
                    if (intent.PersonalInformationReceipt is null)
                        throw new InvalidOperationException(
                            "The exact SQL personal-information receipt is missing; photo pointers remain held.");
                    await RequireAccountRemovalPopLifecycleOutcomeAsync(connection, transaction,
                        request.AccountId, operation, request.ExpectedLocalGeneration, request.Mode,
                        intent.Stage == AccountRemovalSqlStage.LocalDeleted, cancellationToken);
                    await RequireReviewedRemovalPreimageIdentityAsync(
                        connection, transaction, request, operation, cancellationToken);
                    await RequireAccountRemovalPhotoPointerPreimageAsync(
                        connection, transaction, intent, cancellationToken);
                    await RequireNoPostCheckpointAccountContactsOrEventsAsync(
                        connection, transaction, request.AccountId, cancellationToken);
                    // CAST(TEXT AS BLOB) can use the connection text encoding, which need
                    // not equal a UTF-16 database's storage encoding. Admit only UTF-8
                    // databases here; this checks the bounded SQL-observed bytes and the
                    // managed text bridge, not physical on-disk page bytes.
                    var encoding = await ReadContactScanEncodingAsync(connection, transaction, cancellationToken);
                    if (encoding.CodePage != Encoding.UTF8.CodePage)
                        throw new InvalidOperationException(
                            "Non-UTF-8 photo-pointer text needs a separately reviewed byte observation.");
                    if (cursor is not null)
                    {
                        // The 0082 ID limit is SQLite storage bytes, not UTF-16 chars.
                        // Only UTF-8 databases are admitted for this CAST-byte cursor bound.
                        try
                        {
                            if (encoding.GetByteCount(cursor.AfterContactId) is < 1 or > 512)
                                throw new ArgumentException("The page cursor exceeds the stored contact-ID bound.", nameof(cursor));
                        }
                        catch (EncoderFallbackException exception)
                        {
                            throw new ArgumentException("The page cursor cannot be encoded in this database.",
                                nameof(cursor), exception);
                        }
                    }

                    string accountIncarnationId;
                    long contactCount;
                    long pointerCount;
                    long pointerBytes;
                    {
            var command = CreateCommand(connection, """
            SELECT account_incarnation_id,contact_count,pointer_count,pointer_bytes
            FROM account_removal_photo_pointer_preimages
            WHERE account_id IS $account AND operation_id IS $operation
                AND local_generation IS $generation AND mode IS $mode
                AND account_incarnation_id IS $incarnation;
            """, transaction);
                        await using var profilePhysical4 = RetainProfileSqlResource(command);
                        try
                        {
                            AddParameter(command, "$account", request.AccountId);
                            AddParameter(command, "$operation", operation);
                            AddParameter(command, "$generation", request.ExpectedLocalGeneration);
                            AddParameter(command, "$mode", request.Mode.ToString());
                            AddParameter(command, "$incarnation", reviewed.AccountIncarnationId);
                            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                            await using var profilePhysical5 = RetainProfileSqlResource(reader);
                            try
                            {
                                if (!await reader.ReadAsync(cancellationToken) || reader.IsDBNull(0))
                                    throw new InvalidOperationException(
                                        "The reviewed account incarnation has no exact photo-pointer preimage.");
                                accountIncarnationId = reader.GetString(0);
                                contactCount = reader.GetInt64(1);
                                pointerCount = reader.GetInt64(2);
                                pointerBytes = reader.GetInt64(3);

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    var entries = new List<AccountRemovalPhotoPointerPreimageEntry>(limit);
                    var hasMore = false;
                    {
            var command = CreateCommand(connection, """
            SELECT length(CAST(contact_id AS BLOB)),length(CAST(raw_photo_uri AS BLOB)),
                CASE WHEN typeof(contact_id)='text'
                    AND length(CAST(contact_id AS BLOB)) BETWEEN 1 AND 512
                    THEN CAST(contact_id AS BLOB) END,
                CASE WHEN typeof(raw_photo_uri)='text'
                    AND length(CAST(raw_photo_uri AS BLOB)) BETWEEN 0 AND 4096
                    THEN CAST(raw_photo_uri AS BLOB) END
            FROM account_removal_photo_pointer_entries
            WHERE account_id IS $account
                AND ($after IS NULL OR contact_id COLLATE BINARY > $after)
            ORDER BY contact_id COLLATE BINARY LIMIT $limit;
            """, transaction);
                        await using var profilePhysical6 = RetainProfileSqlResource(command);
                        try
                        {
                            AddParameter(command, "$account", request.AccountId);
                            AddParameter(command, "$after", cursor?.AfterContactId);
                            AddParameter(command, "$limit", limit + 1);
                            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                            await using var profilePhysical7 = RetainProfileSqlResource(reader);
                            try
                            {
                                while (await reader.ReadAsync(cancellationToken))
                                {
                                    if (entries.Count == limit)
                                    {
                                        hasMore = true;
                                        break;
                                    }
                                    if (reader.GetInt64(0) is < 1 or > 512 || reader.GetInt64(1) is < 0 or > 4096)
                                        throw new InvalidDataException("A retained contact-photo pointer exceeds its storage bounds.");
                                    if (reader.IsDBNull(2) || reader.IsDBNull(3))
                                        throw new InvalidDataException("A retained contact-photo pointer is not bounded text.");
                                    byte[]? contactBytes = null;
                                    byte[]? uriBytes = null;
                                    try
                                    {
                                        contactBytes = reader.GetFieldValue<byte[]>(2);
                                        uriBytes = reader.GetFieldValue<byte[]>(3);
                                        if (contactBytes.LongLength != reader.GetInt64(0) ||
                                            uriBytes.LongLength != reader.GetInt64(1))
                                            throw new InvalidDataException("A retained contact-photo pointer changed during observation.");
                                        var contactId = DecodeExactPhotoPointerCastText(contactBytes, encoding);
                                        var rawUri = DecodeExactPhotoPointerCastText(uriBytes, encoding);
                                        if (rawUri.Contains('\0'))
                                            throw new InvalidDataException("A retained contact-photo pointer contains NUL text.");
                                        entries.Add(new AccountRemovalPhotoPointerPreimageEntry(contactId, rawUri));
                                    }
                                    finally
                                    {
                                        if (contactBytes is not null) CryptographicOperations.ZeroMemory(contactBytes);
                                        if (uriBytes is not null) CryptographicOperations.ZeroMemory(uriBytes);
                                    }
                                }

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    await transaction.CommitAsync(cancellationToken);
                    return new AccountRemovalPhotoPointerPreimagePage(
                        request.AccountId, request.OperationId, request.ExpectedLocalGeneration,
                        request.Mode, accountIncarnationId, contactCount, pointerCount, pointerBytes,
                        Array.AsReadOnly(entries.ToArray()), hasMore
                            ? new AccountRemovalPhotoPointerPreimageCursor(request.AccountId,
                                request.OperationId, request.ExpectedLocalGeneration, request.Mode,
                                accountIncarnationId, entries[^1].ContactId)
                            : null);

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

    private static string DecodeExactPhotoPointerCastText(byte[] castBytes, Encoding encoding)
    {
        try
        {
            var value = encoding.GetString(castBytes);
            var roundTripBytes = encoding.GetBytes(value);
            try
            {
                if (!roundTripBytes.AsSpan().SequenceEqual(castBytes))
                    throw new InvalidDataException("Retained contact-photo pointer text changed during decoding.");
                return value;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(roundTripBytes);
            }
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("Retained contact-photo pointer CAST bytes are malformed text.", exception);
        }
        catch (EncoderFallbackException exception)
        {
            throw new InvalidDataException("Retained contact-photo pointer text cannot round-trip.", exception);
        }
    }
}
