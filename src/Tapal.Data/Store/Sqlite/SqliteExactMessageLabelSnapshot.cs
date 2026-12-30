using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public async Task<bool> VerifyExactMessageLabelSnapshotAsync(
        MessageLabelEffectRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsExactMailSourceLifetimeId(request.AccountId) ||
            LegacySampleMailboxIdentity.IsReservedAccountId(request.AccountId) ||
            !IsCanonicalMailSourceAccountIncarnation(
                request.AccountIncarnationId) ||
            !IsExactMailSourceLifetimeId(request.MessageId) ||
            !IsValidMessageIncarnation(request.MessageLocalIncarnationToken) ||
            !IsExactMailSourceLifetimeId(request.SourceFolderId) ||
            request.SourceLocation is null ||
            !IsProviderFetchIdentity(request.SourceLocation.FolderProviderPath) ||
            !IsProviderFetchIdentity(request.SourceLocation.ProviderMessageId) ||
            request.SourceLocation.UidValidity is not null ||
            !IsExactMailSourceLifetimeId(request.LabelId) ||
            !IsProviderFetchIdentity(request.LabelName) ||
            request.LabelProviderPath is { } labelPath &&
                (labelPath.Length > MaximumProviderFetchIdentityCharacters ||
                 !string.IsNullOrWhiteSpace(labelPath) &&
                     !IsProviderFetchIdentity(labelPath)))
            return false;

        var lifecycleLease = await AcquireOperationLeaseAsync(
            cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            // An ordinary first-use InitializeCoreAsync can migrate or repair the
            // database. This exact observation must not start that work.
            await initializationGate.WaitAsync(cancellationToken);
            try
            {
                if (!initialized)
                    return false;
            }
            finally { initializationGate.Release(); }
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
        var matched = await ScalarAsync<long>(connection, """
            SELECT CASE WHEN EXISTS(
                SELECT 1 FROM messages m
                JOIN accounts a ON a.id COLLATE BINARY = m.account_id
                JOIN message_row_incarnations r
                    ON r.message_id COLLATE BINARY = m.id
                JOIN folders f ON f.id COLLATE BINARY = m.folder_id
                    AND f.account_id COLLATE BINARY = m.account_id
                JOIN labels l ON l.id COLLATE BINARY = $labelId
                    AND l.account_id COLLATE BINARY = m.account_id
                WHERE typeof(m.id) = 'text'
                  AND m.id COLLATE BINARY = $messageId
                  AND typeof(m.account_id) = 'text'
                  AND m.account_id COLLATE BINARY = $accountId
                  AND typeof(a.account_incarnation_id) = 'text'
                  AND a.account_incarnation_id COLLATE BINARY = $accountIncarnation
                  AND typeof(r.incarnation) = 'text'
                  AND r.incarnation COLLATE BINARY = $messageIncarnation
                  AND typeof(m.folder_id) = 'text'
                  AND m.folder_id COLLATE BINARY = $folderId
                  AND typeof(f.provider_path) IN ('text','null')
                  AND (CASE WHEN f.provider_path IS NULL OR trim(f.provider_path) = ''
                      THEN f.name ELSE f.provider_path END)
                      COLLATE BINARY = $folderPath
                  AND COALESCE(m.provider_message_id,m.id)
                      COLLATE BINARY = $providerMessageId
                  AND typeof(l.name) = 'text'
                  AND l.name COLLATE BINARY = $labelName
                  AND l.provider_path IS $labelPath)
              AND NOT EXISTS(
                  SELECT 1 FROM message_labels ml
                  JOIN messages m ON m.id COLLATE BINARY = ml.message_id
                  LEFT JOIN labels l ON l.id COLLATE BINARY = ml.label_id
                  WHERE ml.message_id COLLATE BINARY = $messageId
                    AND (typeof(ml.message_id) != 'text' OR
                         typeof(ml.label_id) != 'text' OR
                         l.id IS NULL OR typeof(l.account_id) != 'text' OR
                         l.account_id IS NOT m.account_id))
              AND (EXISTS(SELECT 1 FROM message_labels ml
                  WHERE ml.message_id COLLATE BINARY = $messageId
                    AND ml.label_id COLLATE BINARY = $labelId) = $apply)
              THEN 1 ELSE 0 END;
            """, cancellationToken, transaction,
                        ("$messageId", request.MessageId),
                        ("$accountId", request.AccountId),
                        ("$accountIncarnation", request.AccountIncarnationId),
                        ("$messageIncarnation", request.MessageLocalIncarnationToken),
                        ("$folderId", request.SourceFolderId),
                        ("$folderPath", request.SourceLocation.FolderProviderPath),
                        ("$providerMessageId", request.SourceLocation.ProviderMessageId),
                        ("$labelId", request.LabelId),
                        ("$labelName", request.LabelName),
                        ("$labelPath", request.LabelProviderPath),
                        ("$apply", request.Apply ? 1 : 0));
                    if (matched is not (0 or 1))
                        throw new InvalidDataException(
                            "The exact local label snapshot observation is invalid.");
                    await transaction.CommitAsync(cancellationToken);
                    return matched == 1;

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
