using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public Task UpdateMessageLabelAsync(string messageId, string labelId, bool apply,
        QueuedMailOperation? operation, CancellationToken cancellationToken) =>
        operation is not null
            ? Task.FromException(new InvalidOperationException(
                "Message-label queue creation requires a retained selected-account admission."))
            : UpdateMessageLabelCoreAsync(messageId, labelId, apply, null, cancellationToken);

    public async Task UpdateMessageLabelAsync(string messageId, string labelId, bool apply,
        QueuedMailOperation operation, IQueueCreationIdentityAdmission admission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(admission);
        var issuer = Volatile.Read(ref boundQueueCreationIdentityIssuer) ??
            throw new InvalidOperationException("This mail store has no bound queue identity issuer.");
        using var retained = issuer.RetainOperation(admission, operation.AccountId);
        if (admission.Identity != operation.CreationIdentity)
            throw new InvalidOperationException("The live label admission differs from the requested operation.");
        await UpdateMessageLabelCoreAsync(messageId, labelId, apply, operation, cancellationToken);
    }

    private async Task UpdateMessageLabelCoreAsync(string messageId, string labelId, bool apply,
        QueuedMailOperation? operation, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(labelId);
        cancellationToken.ThrowIfCancellationRequested();
        LabelMailOperation? payload = null;
        if (operation is not null)
        {
            ValidateFreshMessageOperation(operation, cancellationToken);
            if (operation.MessageId != messageId || operation.Kind !=
                (apply ? MessageOperationKind.ApplyLabel : MessageOperationKind.RemoveLabel)) throw InvalidPayload();
            payload = ProviderNeutralMailOperationPayloads.Deserialize<LabelMailOperation>(operation);
            RequireMessageCommandLocation(payload.Message);
            if (string.IsNullOrWhiteSpace(payload.LabelProviderPath)) throw InvalidPayload();
        }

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
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var accountId = await TryReadMessageAccountIdAsync(connection, messageId, cancellationToken, transaction);
                    if (accountId is null || (operation is not null && accountId != operation.AccountId))
                        throw new InvalidOperationException("The message no longer belongs to this label operation's account.");
                    if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId))
                        throw new InvalidOperationException("Historical sample mail is held for local ownership review.");
                    {
                        var label = CreateCommand(connection,
                            "SELECT name, provider_path FROM labels WHERE id = $labelId AND account_id = $accountId;", transaction);
                        await using var profilePhysical4 = RetainProfileSqlResource(label);
                        try
                        {
                            AddParameter(label, "$labelId", labelId);
                            AddParameter(label, "$accountId", accountId);
                            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await label.ExecuteReaderAsync(cancellationToken));
                            await using var profilePhysical5 = RetainProfileSqlResource(reader);
                            try
                            {
                                if (!await reader.ReadAsync(cancellationToken))
                                    throw new InvalidOperationException("The label must belong to the message's account.");
                                if (payload is not null &&
                                    (reader.IsDBNull(1) || payload.LabelProviderPath != reader.GetString(1) ||
                                        payload.LabelName != reader.GetString(0)))
                                    throw new InvalidOperationException("The label no longer matches the queued provider action.");

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    // An existing exact link is an idempotent no-op only after its message,
                    // folder, label, account, and other retained links are verified here.
                    var alreadyPresent = await IsVerifiedMessageLabelPresentAsync(
                        connection, transaction, messageId, labelId, cancellationToken);
                    if (operation is not null)
                        await InsertFreshMessageOperationAsync(connection, transaction, operation, cancellationToken);
                    // A delta, not replacement of the caller's earlier snapshot: concurrent
                    // commands for other labels must not disappear when this one commits.
                    if (!apply || !alreadyPresent)
                    {
                        var sql = apply
                            ? "INSERT INTO message_labels (message_id, label_id) VALUES ($messageId, $labelId);"
                            : "DELETE FROM message_labels WHERE message_id = $messageId AND label_id = $labelId;";
                        await ExecuteNonQueryAsync(connection, sql, cancellationToken, transaction,
                            ("$messageId", messageId), ("$labelId", labelId));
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

    // Every caller holds an immediate write transaction. Returning true only
    // skips an already-present valid association; malformed old links are held.
    private static async Task<bool> IsVerifiedMessageLabelPresentAsync(
        SqliteConnection connection, SqliteTransaction transaction,
        string messageId, string labelId, CancellationToken cancellationToken)
    {
        var disposition = await ScalarAsync<long>(connection, """
            SELECT CASE
                WHEN NOT EXISTS(SELECT 1 FROM messages m
                    JOIN accounts a ON a.id = m.account_id
                    JOIN folders f ON f.id = m.folder_id AND f.account_id = m.account_id
                    JOIN labels l ON l.id = $labelId AND l.account_id = m.account_id
                    WHERE m.id = $messageId
                      AND typeof(m.id) = 'text' AND typeof(m.account_id) = 'text'
                      AND typeof(m.folder_id) = 'text' AND typeof(f.id) = 'text'
                      AND typeof(f.account_id) = 'text' AND typeof(l.id) = 'text'
                      AND typeof(l.account_id) = 'text') THEN -1
                WHEN EXISTS(SELECT 1 FROM message_labels ml
                    JOIN messages m ON m.id = ml.message_id
                    LEFT JOIN labels l ON l.id = ml.label_id
                    WHERE m.id = $messageId AND
                        (typeof(ml.message_id) != 'text' OR typeof(ml.label_id) != 'text'
                         OR l.id IS NULL OR typeof(l.account_id) != 'text'
                         OR l.account_id IS NOT m.account_id)) THEN -1
                WHEN EXISTS(SELECT 1 FROM message_labels
                    WHERE message_id = $messageId AND label_id = $labelId) THEN 1
                ELSE 0 END;
            """, cancellationToken, transaction,
            ("$messageId", messageId), ("$labelId", labelId));
        if (disposition < 0)
            throw new InvalidOperationException("Message-label ownership needs review before this change.");
        return disposition == 1;
    }
}
