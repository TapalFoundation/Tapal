using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public Task<QueuedMailOperation> ApplyMessageStateOperationAsync(
        QueuedMailOperation operation, CancellationToken cancellationToken) =>
        Task.FromException<QueuedMailOperation>(new InvalidOperationException(
            "Message-state queue creation requires a retained selected-account admission."));

    public async Task<QueuedMailOperation> ApplyMessageStateOperationAsync(
        QueuedMailOperation operation, IQueueCreationIdentityAdmission admission,
        CancellationToken cancellationToken)
    {
        _ = await ApplyMessageStateOperationCoreAsync(
            operation, admission, null, null, cancellationToken);
        return operation;
    }

    public async Task<AutomaticMarkReadResult> MarkOriginalMessageReadIfUnreadAsync(
        SelectedOriginalMessageSource source, QueuedMailOperation operation,
        IQueueCreationIdentityAdmission admission,
        Action<AutomaticMarkReadResult> onDurableCommit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(onDurableCommit);
        var committed = await ApplyMessageStateOperationCoreAsync(
            operation, admission, source, onDurableCommit, cancellationToken);
        return new(source, committed ? AutomaticMarkReadDisposition.Committed
                : AutomaticMarkReadDisposition.AlreadyRead,
            committed ? operation.Id : null);
    }

    private async Task<bool> ApplyMessageStateOperationCoreAsync(
        QueuedMailOperation operation, IQueueCreationIdentityAdmission admission,
        SelectedOriginalMessageSource? originalSource,
        Action<AutomaticMarkReadResult>? onAutomaticCommit,
        CancellationToken cancellationToken,
        MessageStateEffectRequest? exactRequest = null, Action? onExactCommit = null,
        Action? onExactNoEffect = null, SubscriptionActionTransaction? subscription = null)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(admission);
        var issuer = Volatile.Read(ref boundQueueCreationIdentityIssuer) ??
            throw new InvalidOperationException("This mail store has no bound queue identity issuer.");
        using var retained = issuer.RetainOperation(admission, operation.AccountId);
        if (admission.Identity != operation.CreationIdentity)
            throw new InvalidOperationException("The live state admission differs from the requested operation.");
        if (originalSource is not null &&
            (operation.Kind != MessageOperationKind.MarkRead ||
             operation.AccountId != originalSource.AccountId ||
             operation.MessageId != originalSource.MessageId ||
             admission.Identity.AccountIncarnationId != originalSource.AccountIncarnationId))
            throw new InvalidOperationException("The automatic read operation differs from its original lifetimes.");
        ValidateFreshMessageOperation(operation, cancellationToken);

        bool? isRead = null;
        bool? isFlagged = null;
        RemoteMessageLocation location;
        switch (operation.Kind)
        {
            case MessageOperationKind.MarkRead:
            case MessageOperationKind.MarkUnread:
                var read = ProviderNeutralMailOperationPayloads.Deserialize<MarkReadMailOperation>(operation);
                if (read.IsRead != (operation.Kind == MessageOperationKind.MarkRead)) throw InvalidPayload();
                isRead = read.IsRead;
                location = read.Message;
                break;
            case MessageOperationKind.Flag:
            case MessageOperationKind.Unflag:
                var flag = ProviderNeutralMailOperationPayloads.Deserialize<FlagMailOperation>(operation);
                if (flag.IsFlagged != (operation.Kind == MessageOperationKind.Flag)) throw InvalidPayload();
                isFlagged = flag.IsFlagged;
                location = flag.Message;
                break;
            default:
                throw InvalidPayload();
        }
        RequireMessageCommandLocation(location);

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
                await using var profilePhysical3 = RetainProfileSqlResource(transaction);
                try
                {
                    if (subscription is not null &&
                        !await PrepareSubscriptionActionAsync(connection,transaction,subscription,null,cancellationToken).ConfigureAwait(false))
                        return false;
                    var accountId = await TryReadMessageAccountIdAsync(connection, operation.MessageId!, cancellationToken, transaction);
                    if (!string.Equals(accountId, operation.AccountId, StringComparison.Ordinal))
                        throw new InvalidOperationException("The message no longer belongs to this operation's account.");
                    if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId))
                        throw new InvalidOperationException("Historical sample mail is held for local ownership review.");

                    if (subscription is null && exactRequest is not null &&
                        !await MatchesOriginalMessageStateRequestAsync(
                            connection, transaction, exactRequest, cancellationToken))
                    {
                        onExactNoEffect?.Invoke();
                        return false;
                    }
                    if (originalSource is not null &&
                        await IsOriginalAutomaticMessageAlreadyReadAsync(
                            connection, transaction, originalSource, cancellationToken))
                    {
                        await transaction.CommitAsync(cancellationToken);
                        return false;
                    }
                    if(subscription is not null)
                        await ApplySubscriptionReadProjectionAsync(connection,transaction,subscription,cancellationToken).ConfigureAwait(false);
                    else
                    {
                    await InsertFreshMessageOperationAsync(connection, transaction, operation, cancellationToken);
                    await ExecuteNonQueryAsync(connection,
            """
            UPDATE messages
            SET is_read = COALESCE($isRead, is_read), is_flagged = COALESCE($isFlagged, is_flagged)
            WHERE id = $messageId AND account_id = $accountId;
            """, cancellationToken, transaction,
                        ("$isRead", isRead is { } readValue ? readValue ? 1 : 0 : null),
                        ("$isFlagged", isFlagged is { } flaggedValue ? flaggedValue ? 1 : 0 : null),
                        ("$messageId", operation.MessageId), ("$accountId", operation.AccountId));
                    if (exactRequest is not null &&
                        await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken, transaction) != 1)
                        throw new InvalidOperationException("The original message state update did not affect its exact row.");
                    }
                    if (isRead is not null)
                        await RecalculateFolderCountsAsync(connection, operation.AccountId, cancellationToken, transaction);
                    if(subscription is not null)
                        await LinkSubscriptionCurrentActionCommitAsync(connection,transaction,subscription,null,null,null,null,null,cancellationToken).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken);
                    subscription?.ObserveCommitReturned();
                    if (originalSource is not null)
                        onAutomaticCommit!(new(originalSource,
                            AutomaticMarkReadDisposition.Committed, operation.Id));
                    onExactCommit?.Invoke();
                    return true;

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

    private async Task<bool> IsOriginalAutomaticMessageAlreadyReadAsync(
        SqliteConnection connection, SqliteTransaction transaction,
        SelectedOriginalMessageSource source, CancellationToken cancellationToken)
    {
        if (!IsValidSelectedOriginalMessageSource(source) ||
            !await MatchesSelectedOriginalMessageSourceAsync(
                connection, transaction, source, cancellationToken))
            throw new InvalidOperationException("The original automatic read account or message lifetime changed.");
        var summary = await ReadSummaryAsync(
            connection, source.MessageId, cancellationToken, transaction);
        if (summary is null || summary.AccountId != source.AccountId ||
            summary.LocalIncarnationToken != source.MessageLocalIncarnationToken)
            throw new InvalidOperationException("The original automatic read state is unavailable.");
        return summary.IsRead;
    }

    private static void ValidateFreshMessageOperation(QueuedMailOperation operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        cancellationToken.ThrowIfCancellationRequested();
        if (operation.RulesOriginFormat!=0 || string.IsNullOrWhiteSpace(operation.Id) || string.IsNullOrWhiteSpace(operation.AccountId) ||
            string.IsNullOrWhiteSpace(operation.MessageId) || operation.AttemptCount != 0 ||
            operation.LastAttemptAt is not null || operation.LastError is not null ||
            operation.ReplayLeaseExpiresAt is not null || operation.RequiresReview || operation.HasConflict ||
            operation.IsPaused || operation.IsAwaitingUndoWindow || operation.UndoPresentationGeneration is not null ||
            operation.QueueStatus != "pending")
            throw new InvalidOperationException("A message command requires a fresh pending operation.");
    }

    private static void RequireMessageCommandLocation(RemoteMessageLocation? location)
    {
        if (location is null || string.IsNullOrWhiteSpace(location.FolderProviderPath) ||
            string.IsNullOrWhiteSpace(location.ProviderMessageId)) throw InvalidPayload();
    }

    private static async Task InsertFreshMessageOperationAsync(SqliteConnection connection,
        SqliteTransaction transaction, QueuedMailOperation operation, CancellationToken cancellationToken,
        MailSubscriptionCurrentActionQueueOrigin? subscriptionOrigin = null)
    {
        // Insert-only: reusing any queue ID must roll back, never reset a lease,
        // resurrect terminal work, or apply a second projection for another payload.
        var creationIdentity = await RequireQueueCreationIdentityForInsertAsync(
            connection, transaction, operation, cancellationToken);
        var insert = CreateCommand(connection,
            $"""
            INSERT INTO operation_queue (
                id, kind, account_id, message_id, created_at_utc, payload,
                attempt_count, available_at_utc, status, {QueueCreationIdentityColumnsSql},rules_origin_format,{SubscriptionActionQueueColumnsSql})
            VALUES ($id, $kind, $accountId, $messageId, $createdAt, $payload,
                    0, $availableAt, 'pending', {QueueCreationIdentityValuesSql},$rulesOrigin,{SubscriptionActionQueueValuesSql});
            """, transaction);
        await using var profilePhysical4 = RetainProfileSqlResource(insert);
        try
        {
            AddParameter(insert, "$id", operation.Id);
            AddParameter(insert, "$kind", operation.Kind.ToString());
            AddParameter(insert, "$accountId", operation.AccountId);
            AddParameter(insert, "$messageId", operation.MessageId);
            AddParameter(insert, "$createdAt", FormatInstant(operation.CreatedAt));
            AddParameter(insert, "$payload", operation.SerializedPayload);
            AddParameter(insert, "$availableAt", operation.AvailableAt is { } available ? FormatInstant(available) : null);
            if(operation.RulesOriginFormat is not (0 or 4))throw InvalidPayload();
            AddParameter(insert,"$rulesOrigin",operation.RulesOriginFormat);
            AddQueueCreationIdentityParameters(insert, creationIdentity);
            AddSubscriptionActionQueueParameters(insert,operation,subscriptionOrigin);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException("This operation ID is already queued and cannot be re-enqueued.");

        }
        catch (Exception profileBodyFailure)
        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static InvalidOperationException InvalidPayload() =>
        new("The queued message command payload does not match its operation kind.");
}
