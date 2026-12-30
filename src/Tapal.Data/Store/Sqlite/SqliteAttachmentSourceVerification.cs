using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IAttachmentSourceVerificationService
{
    public async Task<AttachmentSourceVerificationReceipt> VerifyAttachmentSourceAsync(
        AttachmentMemoryItem captured, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(captured);
        cancellationToken.ThrowIfCancellationRequested();
        var attachment = captured.Attachment;
        if (attachment is null ||
            !IsProviderFetchIdentity(captured.AccountId) ||
            LegacySampleMailboxIdentity.IsReservedAccountId(captured.AccountId) ||
            !IsProviderFetchIdentity(captured.MessageId) ||
            !IsProviderFetchIdentity(attachment.Id) ||
            !IsValidMessageIncarnation(captured.SourceMessageLocalIncarnationToken) ||
            !IsValidMessageIncarnation(captured.AttachmentRowIncarnationToken) ||
            !IsCanonicalAttachmentSourceAccountIncarnation(captured.AccountIncarnationId) ||
            attachment.StorageKey is not { Length: > 0 and <= 16384 } ||
            string.IsNullOrWhiteSpace(attachment.StorageKey) ||
            !IsAttachmentSourceHash(attachment.ContentHash) ||
            attachment.SizeBytes < 0)
            return new(AttachmentSourceVerificationStatus.Held);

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
                    // All owner, incarnation, membership and content-metadata predicates
                    // are observed by one read statement in this same SQLite snapshot.
        var matched = await ScalarAsync<long>(connection, """
            SELECT EXISTS(
                SELECT 1 FROM attachments AS attachment
                JOIN messages AS message ON message.id = attachment.message_id
                JOIN accounts AS account ON account.id = message.account_id
                JOIN message_row_incarnations AS incarnation ON incarnation.message_id = message.id
                JOIN attachment_row_incarnations AS attachment_incarnation
                  ON attachment_incarnation.attachment_id = attachment.id
                WHERE typeof(attachment.id) = 'text'
                  AND attachment.id COLLATE BINARY = $attachmentId
                  AND typeof(attachment.message_id) = 'text'
                  AND attachment.message_id COLLATE BINARY = $messageId
                  AND typeof(message.id) = 'text'
                  AND message.id COLLATE BINARY = $messageId
                  AND typeof(message.account_id) = 'text'
                  AND message.account_id COLLATE BINARY = $accountId
                  AND typeof(account.id) = 'text'
                  AND account.id COLLATE BINARY = $accountId
                  AND typeof(account.account_incarnation_id) = 'text'
                  AND account.account_incarnation_id COLLATE BINARY = $accountIncarnation
                  AND typeof(incarnation.incarnation) = 'text'
                  AND incarnation.incarnation COLLATE BINARY = $messageIncarnation
                  AND typeof(attachment_incarnation.incarnation) = 'text'
                  AND attachment_incarnation.incarnation COLLATE BINARY = $attachmentIncarnation
                  AND typeof(attachment.storage_key) = 'text'
                  AND length(CAST(attachment.storage_key AS BLOB)) BETWEEN 1 AND 16384
                  AND attachment.storage_key COLLATE BINARY = $storageKey
                  AND typeof(attachment.content_hash) = 'text'
                  AND length(CAST(attachment.content_hash AS BLOB)) = 64
                  AND attachment.content_hash COLLATE BINARY = $contentHash
                  AND typeof(attachment.size_bytes) = 'integer'
                  AND attachment.size_bytes = $sizeBytes);
            """, cancellationToken, transaction,
                        ("$attachmentId", attachment.Id),
                        ("$messageId", captured.MessageId),
                        ("$accountId", captured.AccountId),
                        ("$accountIncarnation", captured.AccountIncarnationId),
                        ("$messageIncarnation", captured.SourceMessageLocalIncarnationToken),
                        ("$attachmentIncarnation", captured.AttachmentRowIncarnationToken),
                        ("$storageKey", attachment.StorageKey),
                        ("$contentHash", attachment.ContentHash),
                        ("$sizeBytes", attachment.SizeBytes));
                    if (matched is not (0 or 1))
                        throw new InvalidDataException("The Files source observation is invalid.");
                    await transaction.CommitAsync(cancellationToken);
                    return new(matched == 1
                        ? AttachmentSourceVerificationStatus.Verified
                        : AttachmentSourceVerificationStatus.Held);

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

    private static bool IsCanonicalAttachmentSourceAccountIncarnation(string? value) =>
        value is not null && Guid.TryParseExact(value, "N", out var parsed) &&
        parsed != Guid.Empty && string.Equals(parsed.ToString("N"), value, StringComparison.Ordinal);

    private static bool IsAttachmentSourceHash(string? value) =>
        value is { Length: 64 } && value.All(static character =>
            character is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');
}
