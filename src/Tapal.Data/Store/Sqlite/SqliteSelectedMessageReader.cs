using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Blob;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public async Task<MailReaderSnapshot?> ReadSelectedMessageSnapshotAsync(
        string accountId,
        string messageId,
        string localIncarnationToken,
        int maximumRawMimeBytes,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        if (!IsValidMessageIncarnation(localIncarnationToken))
            throw new InvalidOperationException("The selected message has no verified row incarnation.");
        if (maximumRawMimeBytes <= 0 || maximumRawMimeBytes > AccountBoundMailExportLimits.MaximumArtifactBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumRawMimeBytes));
        if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId)) return null;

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
                MailMessage message;
                IReadOnlyList<MailLabel> labels;
                string? rawStorageKey;
                string? accountIncarnationId;
                string? contentWitness;
                LocalArchiveMessageSource? localArchiveSource = null;
                {
                    var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                    using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                    try
                    {
                        var summary = await ReadSummaryAsync(connection, messageId, cancellationToken, transaction);
                        if (summary is null ||
                            !string.Equals(summary.AccountId, accountId, StringComparison.Ordinal) ||
                            !string.Equals(summary.Id, messageId, StringComparison.Ordinal) ||
                            !string.Equals(summary.LocalIncarnationToken, localIncarnationToken, StringComparison.Ordinal))
                            return null;

                        {
                var accountCommand = CreateCommand(connection, """
                SELECT CASE WHEN length(CAST(account_incarnation_id AS BLOB)) = 32
                    THEN account_incarnation_id ELSE NULL END FROM accounts
                WHERE typeof(id) = 'text' AND id COLLATE BINARY = $accountId
                  AND typeof(account_incarnation_id) = 'text';
                """, transaction);
                            await using var profilePhysical4 = RetainProfileSqlResource(accountCommand);
                            try
                            {
                                AddParameter(accountCommand, "$accountId", accountId);
                                if (await accountCommand.ExecuteScalarAsync(cancellationToken) is string incarnation &&
                                    IsCanonicalMailSourceAccountIncarnation(incarnation))
                                {
                                    accountIncarnationId = incarnation;
                                }
                                else
                                {
                                    // A local reader observes this exact inactive archive row;
                                    // it does not acquire a provider or selected-original lifetime.
                                    accountCommand.CommandText = """
                                        SELECT EXISTS(
                                          SELECT 1 FROM accounts AS account
                                          JOIN messages AS message
                                            ON message.account_id COLLATE BINARY = account.id
                                          JOIN folders AS folder
                                            ON folder.id COLLATE BINARY = message.folder_id
                                           AND folder.account_id COLLATE BINARY = account.id
                                          JOIN message_row_incarnations AS incarnation
                                            ON incarnation.message_id COLLATE BINARY = message.id
                                          WHERE typeof(account.id) = 'text'
                                            AND account.id COLLATE BINARY = $accountId
                                            AND typeof(account.provider_kind) = 'text'
                                            AND account.provider_kind COLLATE BINARY IN
                                                ('AppleMailImport', 'ThunderbirdImport', 'Maildir')
                                            AND typeof(account.is_enabled) = 'integer'
                                            AND account.is_enabled = 0
                                            AND account.account_incarnation_id IS NULL
                                            AND typeof(message.id) = 'text'
                                            AND message.id COLLATE BINARY = $messageId
                                            AND typeof(message.account_id) = 'text'
                                            AND message.account_id COLLATE BINARY = $accountId
                                            AND typeof(message.folder_id) = 'text'
                                            AND message.folder_id COLLATE BINARY = $folderId
                                            AND typeof(folder.id) = 'text'
                                            AND folder.id COLLATE BINARY = $folderId
                                            AND typeof(folder.account_id) = 'text'
                                            AND folder.account_id COLLATE BINARY = $accountId
                                            AND typeof(incarnation.message_id) = 'text'
                                            AND incarnation.message_id COLLATE BINARY = $messageId
                                            AND typeof(incarnation.incarnation) = 'text'
                                            AND incarnation.incarnation COLLATE BINARY = $messageIncarnation);
                                        """;
                                    AddParameter(accountCommand, "$messageId", messageId);
                                    AddParameter(accountCommand, "$folderId", summary.FolderId);
                                    AddParameter(accountCommand, "$messageIncarnation", localIncarnationToken);
                                    if (await accountCommand.ExecuteScalarAsync(cancellationToken) is not long localArchive ||
                                        localArchive != 1) return null;
                                    accountIncarnationId = null;
                                }
                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }

                        message = await ReadMessageInTransactionAsync(connection, transaction, summary, cancellationToken)
                            ?? throw new InvalidOperationException("The selected message body disappeared from its read snapshot.");
                        contentWitness = SelectedOriginalMessageContentWitness.Create(message);
                        labels = await ReadMessageLabelsInTransactionAsync(connection, transaction, messageId, cancellationToken);
                        rawStorageKey = await ReadSelectedRawStorageKeyAsync(
                            connection, transaction, accountId, messageId, cancellationToken);
                        if (accountIncarnationId is null)
                            localArchiveSource = await ObserveLocalArchiveSourceAsync(connection, transaction,
                                message, localIncarnationToken, rawStorageKey, cancellationToken);
                        await transaction.CommitAsync(cancellationToken);
                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                }

                if (rawStorageKey is null)
                    return new MailReaderSnapshot(message, labels, string.Empty, MailReaderRawStatus.AbsentPointer)
                        { AccountIncarnationId = accountIncarnationId, ContentWitness = contentWitness, LocalArchiveSource = localArchiveSource };
                var rawPointerWitness = FingerprintSelectedRawPointer(rawStorageKey);
                byte[]? rawBytes = null;
                try
                {
                    // The key is an immutable blob publication selected by the same
                    // SQL snapshot. A missing old artifact is a hold, never an ID retry.
                    rawBytes = await blobStore.ReadLegacyRawBytesWithoutMigrationAsync(
                        rawStorageKey, maximumRawMimeBytes, cancellationToken)
                        ?? throw new IOException("The selected message's captured raw source is unavailable.");
                    return new MailReaderSnapshot(message, labels, Encoding.UTF8.GetString(rawBytes),
                        MailReaderRawStatus.Complete) { RawPointerWitness = rawPointerWitness, AccountIncarnationId = accountIncarnationId, ContentWitness = contentWitness, LocalArchiveSource = localArchiveSource };
                }
                catch (BlobReadLimitExceededException)
                {
                    // The threshold-crossing record was authenticated, but its unread
                    // tail is not. Make no claim about complete raw bytes.
                    return new MailReaderSnapshot(message, labels, string.Empty,
                        MailReaderRawStatus.NotLoadedAtDisplayLimit) { RawPointerWitness = rawPointerWitness, AccountIncarnationId = accountIncarnationId, ContentWitness = contentWitness, LocalArchiveSource = localArchiveSource };
                }
                finally
                {
                    if (rawBytes is not null) CryptographicOperations.ZeroMemory(rawBytes);
                }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<string?> ReadSelectedRawStorageKeyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string accountId,
        string messageId,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, """
            SELECT CASE WHEN typeof(raw_mime_storage_key) = 'text'
                    AND length(CAST(raw_mime_storage_key AS BLOB)) BETWEEN 1 AND 16384
                    THEN raw_mime_storage_key ELSE NULL END,
                   raw_mime_storage_key IS NOT NULL
            FROM messages WHERE id = $messageId AND account_id = $accountId;
            """, transaction);
        await using var profilePhysical5 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$messageId", messageId);
            AddParameter(command, "$accountId", accountId);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical6 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(cancellationToken))
                    throw new InvalidOperationException("The selected message lost its raw source row.");
                if (reader.GetInt64(1) == 0) return null;
                return reader.GetValue(0) as string ?? throw new InvalidDataException(
                    "The selected message has an invalid raw source reference.");

            }
            catch (Exception profileBodyFailure)
            {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }
}
