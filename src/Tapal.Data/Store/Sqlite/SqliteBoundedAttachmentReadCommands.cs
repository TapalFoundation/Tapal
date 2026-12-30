using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    /// <summary>
    /// Reads and verifies a bounded attachment without migrating its blob. The
    /// caller owns successful output and must clear it when no longer needed.
    /// Parent content admission and attachment metadata share one read snapshot.
    /// </summary>
    public Task<byte[]?> ReadAttachmentBoundedAsync(
        string attachmentId, int maximumBytes, CancellationToken cancellationToken) =>
        ReadAttachmentBytesCoreAsync(attachmentId, maximumBytes, strictVerification: true, cancellationToken);

    public Task<byte[]?> ReadAttachmentBytesForMessageAccountAsync(
        string attachmentId, string expectedMessageId, string expectedAccountId,
        int maximumBytes, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedMessageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAccountId);
        if (maximumBytes <= 0 || maximumBytes > AccountBoundMailExportLimits.MaximumArtifactBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes),
                "Account-bound export requires a positive maximum of at most 64 MiB.");
        if (LegacySampleMailboxIdentity.IsReservedAccountId(expectedAccountId)) return Task.FromResult<byte[]?>(null);
        return ReadAttachmentBytesCoreAsync(attachmentId, maximumBytes, strictVerification: true,
            cancellationToken, expectedMessageId, expectedAccountId);
    }

    private sealed record OriginalAttachmentReadClaim(
        AttachmentMetadata Attachment,
        string AccountIncarnationId,
        string MessageLocalIncarnationToken);

    public Task<byte[]?> ReadAttachmentBytesForOriginalMessageAsync(
        AttachmentMetadata expectedAttachment,
        string expectedMessageId,
        string expectedAccountId,
        string expectedAccountIncarnationId,
        string expectedMessageLocalIncarnationToken,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expectedAttachment);
        if (maximumBytes <= 0 || maximumBytes > AccountBoundMailExportLimits.MaximumArtifactBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes),
                "An original-lifetime read requires a positive maximum of at most 64 MiB.");
        // Do not reinterpret missing or malformed lifetime claims as the older
        // message/account-ID-only read. Reject them before opening storage.
        if (!IsExactMailSourceLifetimeId(expectedMessageId) ||
            !IsExactMailSourceLifetimeId(expectedAccountId) ||
            LegacySampleMailboxIdentity.IsReservedAccountId(expectedAccountId) ||
            !IsCanonicalMailSourceAccountIncarnation(expectedAccountIncarnationId) ||
            !IsValidMessageIncarnation(expectedMessageLocalIncarnationToken) ||
            !IsValidMessageIncarnation(expectedAttachment.AttachmentRowIncarnationToken) ||
            !IsProviderFetchIdentity(expectedAttachment.Id) ||
            expectedAttachment.StorageKey is not { Length: > 0 and <= 16384 } ||
            string.IsNullOrWhiteSpace(expectedAttachment.StorageKey) ||
            !IsAttachmentSourceHash(expectedAttachment.ContentHash) ||
            expectedAttachment.SizeBytes < 0 ||
            expectedAttachment.SizeBytes > maximumBytes)
            return Task.FromResult<byte[]?>(null);

        return ReadAttachmentBytesCoreAsync(
            expectedAttachment.Id, maximumBytes, strictVerification: true,
            cancellationToken, expectedMessageId, expectedAccountId,
            new OriginalAttachmentReadClaim(expectedAttachment,
                expectedAccountIncarnationId,
                expectedMessageLocalIncarnationToken));
    }

    private async Task<byte[]?> ReadAttachmentBytesCoreAsync(
        string attachmentId, int maximumBytes, bool strictVerification, CancellationToken cancellationToken,
        string? expectedMessageId = null, string? expectedAccountId = null,
        OriginalAttachmentReadClaim? originalClaim = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attachmentId);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumBytes, Array.MaxLength);
        cancellationToken.ThrowIfCancellationRequested();
        byte[]? bytes = null;
        var transferred = false;
        try
        {
            // Release database resources and the lease before transferring bytes:
            // an exception during disposal must not strand owned plaintext.
            {
                var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
                await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
                using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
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
                            var metadata = await ReadAdmittedAttachmentMetadataAsync(
                                connection, transaction, attachmentId, cancellationToken,
                                expectedMessageId, expectedAccountId, originalClaim);
                            if (metadata is null) return null;
                            var (storageKey, contentHash) = metadata.Value;
                            if (storageKey is null || contentHash is null)
                            {
                                if (!strictVerification) return null;
                                throw new InvalidDataException("Attachment verification metadata is invalid or exceeds its limit.");
                            }
                            byte[] expectedHash;
                            try { expectedHash = Convert.FromHexString(contentHash); }
                            catch (FormatException exception)
                            {
                                if (!strictVerification) return null;
                                throw new InvalidDataException("Attachment content hash is invalid.", exception);
                            }
                            // General reads retain the explicitly supported legacy/plaintext
                            // compatibility policy. Both readers are nonmutating; bounded
                            // consumers keep their stricter authenticated-format admission.
                            bytes = strictVerification
                                ? await blobStore.ReadBytesWithoutMigrationAsync(storageKey, maximumBytes, cancellationToken)
                                : await blobStore.ReadBytesAsync(storageKey, cancellationToken);
                            if (bytes is null) return null;
                            cancellationToken.ThrowIfCancellationRequested();
                            if (originalClaim is not null &&
                                bytes.LongLength != originalClaim.Attachment.SizeBytes)
                                throw new InvalidDataException(
                                    "Attachment bytes do not match the original saved length.");
                            var actualHash = SHA256.HashData(bytes);
                            if (!CryptographicOperations.FixedTimeEquals(expectedHash, actualHash))
                            {
                                if (!strictVerification) return null;
                                throw new InvalidDataException("Attachment content does not match its saved hash.");
                            }
                            await transaction.CommitAsync(cancellationToken);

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
            cancellationToken.ThrowIfCancellationRequested();
            transferred = true;
            return bytes;
        }
        finally
        {
            if (!transferred && bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static async Task<(string? StorageKey, string? ContentHash)?> ReadAdmittedAttachmentMetadataAsync(
        SqliteConnection connection, SqliteTransaction transaction, string attachmentId, CancellationToken ct,
        string? expectedMessageId, string? expectedAccountId,
        OriginalAttachmentReadClaim? originalClaim)
    {
        var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, ct);
        string messageId, accountId;
        string? storageKey, contentHash;
        var query = originalClaim is null ? """
            SELECT
                CASE WHEN typeof(a.storage_key) = 'text'
                    AND length(CAST(a.storage_key AS BLOB)) BETWEEN 1 AND 16384
                    THEN CAST(a.storage_key AS BLOB) ELSE NULL END,
                CASE WHEN typeof(a.content_hash) = 'text'
                    AND length(CAST(a.content_hash AS BLOB)) BETWEEN 64 AND 256
                    THEN CAST(a.content_hash AS BLOB) ELSE NULL END,
                CASE WHEN typeof(m.id) = 'text'
                    AND length(CAST(m.id AS BLOB)) BETWEEN 1 AND 16384
                    THEN CAST(m.id AS BLOB) ELSE NULL END,
                CASE WHEN typeof(m.account_id) = 'text'
                    AND length(CAST(m.account_id AS BLOB)) BETWEEN 1 AND 16384
                    THEN CAST(m.account_id AS BLOB) ELSE NULL END
            FROM attachments a LEFT JOIN messages m ON m.id = a.message_id
            WHERE a.id = $attachmentId
              AND ($expectedMessageId IS NULL OR m.id = $expectedMessageId)
              AND ($expectedAccountId IS NULL OR m.account_id = $expectedAccountId)
              AND (m.account_id IS NULL OR m.account_id COLLATE BINARY <> $legacySampleAccountId);
            """ : """
            SELECT
                CAST(a.storage_key AS BLOB),
                CAST(a.content_hash AS BLOB),
                CAST(m.id AS BLOB),
                CAST(m.account_id AS BLOB)
            FROM attachments AS a
            JOIN messages AS m ON m.id COLLATE BINARY = a.message_id
            JOIN accounts AS account ON account.id COLLATE BINARY = m.account_id
            JOIN message_row_incarnations AS incarnation
              ON incarnation.message_id COLLATE BINARY = m.id
            JOIN attachment_row_incarnations AS attachment_incarnation
              ON attachment_incarnation.attachment_id COLLATE BINARY = a.id
            WHERE typeof(a.id) = 'text'
              AND a.id COLLATE BINARY = $attachmentId
              AND typeof(a.message_id) = 'text'
              AND a.message_id COLLATE BINARY = $expectedMessageId
              AND typeof(m.id) = 'text'
              AND m.id COLLATE BINARY = $expectedMessageId
              AND typeof(m.account_id) = 'text'
              AND m.account_id COLLATE BINARY = $expectedAccountId
              AND typeof(account.id) = 'text'
              AND account.id COLLATE BINARY = $expectedAccountId
              AND typeof(account.account_incarnation_id) = 'text'
              AND account.account_incarnation_id COLLATE BINARY = $expectedAccountIncarnationId
              AND typeof(incarnation.message_id) = 'text'
              AND incarnation.message_id COLLATE BINARY = $expectedMessageId
              AND typeof(incarnation.incarnation) = 'text'
              AND incarnation.incarnation COLLATE BINARY = $expectedMessageIncarnation
              AND typeof(attachment_incarnation.incarnation) = 'text'
              AND attachment_incarnation.incarnation COLLATE BINARY = $expectedAttachmentIncarnation
              AND typeof(a.storage_key) = 'text'
              AND length(CAST(a.storage_key AS BLOB)) BETWEEN 1 AND 16384
              AND a.storage_key COLLATE BINARY = $expectedStorageKey
              AND typeof(a.content_hash) = 'text'
              AND length(CAST(a.content_hash AS BLOB)) = 64
              AND a.content_hash COLLATE BINARY = $expectedContentHash
              AND typeof(a.size_bytes) = 'integer'
              AND a.size_bytes = $expectedSizeBytes;
            """;
        {
            var command = CreateCommand(connection, query, transaction);
            await using var profilePhysical4 = RetainProfileSqlResource(command);
            try
            {
                AddParameter(command, "$attachmentId", attachmentId);
                AddParameter(command, "$expectedMessageId", expectedMessageId);
                AddParameter(command, "$expectedAccountId", expectedAccountId);
                if (originalClaim is null)
                    AddParameter(command, "$legacySampleAccountId", LegacySampleMailboxIdentity.AccountId);
                else
                {
                    AddParameter(command, "$expectedAccountIncarnationId",
                        originalClaim.AccountIncarnationId);
                    AddParameter(command, "$expectedMessageIncarnation",
                        originalClaim.MessageLocalIncarnationToken);
                    AddParameter(command, "$expectedAttachmentIncarnation",
                        originalClaim.Attachment.AttachmentRowIncarnationToken);
                    AddParameter(command, "$expectedStorageKey",
                        originalClaim.Attachment.StorageKey);
                    AddParameter(command, "$expectedContentHash",
                        originalClaim.Attachment.ContentHash);
                    AddParameter(command, "$expectedSizeBytes",
                        originalClaim.Attachment.SizeBytes);
                }
                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
                await using var profilePhysical5 = RetainProfileSqlResource(reader);
                try
                {
                    if (!await reader.ReadAsync(ct)) return null;
                    messageId = ReadProviderFetchText(reader, 2, encoding)
                        ?? throw new InvalidDataException("The attachment message is unavailable or invalid.");
                    accountId = ReadProviderFetchText(reader, 3, encoding)
                        ?? throw new InvalidDataException("The attachment account is unavailable or invalid.");
                    if (!IsProviderFetchIdentity(messageId) || !IsProviderFetchIdentity(accountId))
                        throw new InvalidDataException("The attachment owner identity is invalid.");
                    if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId)) return null;
                    storageKey = ReadProviderFetchText(reader, 0, encoding);
                    contentHash = ReadProviderFetchText(reader, 1, encoding);
                    if (contentHash?.Length != 64) contentHash = null;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        var observation = await ReadProviderContentObservationAsync(connection, transaction, messageId, accountId, ct);
        if (observation.RequiresProjectionHold)
            throw new MessageContentUnavailableException(messageId, observation);
        return (storageKey, contentHash);
    }
}
