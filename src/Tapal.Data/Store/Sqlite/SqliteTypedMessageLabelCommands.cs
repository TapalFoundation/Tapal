using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public Task<MessageLabelEffectResult> UpdateMessageLabelWithEffectAsync(
        MessageLabelEffectRequest request, CancellationToken cancellationToken) =>
        UpdateMessageLabelWithEffectCoreAsync(request, null, null,
            cancellationToken);

    public Task<MessageLabelEffectResult> UpdateMessageLabelWithEffectAsync(
        MessageLabelEffectRequest request, QueuedMailOperation operation,
        IQueueCreationIdentityAdmission admission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(admission);
        return UpdateMessageLabelWithEffectCoreAsync(request, operation, admission,
            cancellationToken);
    }

    private async Task<MessageLabelEffectResult> UpdateMessageLabelWithEffectCoreAsync(
        MessageLabelEffectRequest request, QueuedMailOperation? operation,
        IQueueCreationIdentityAdmission? admission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var attemptedQueueId = operation?.Id;
        MessageLabelEffectResult Result(MessageLabelEffectDisposition disposition,
            bool changed = false, string? detail = null) =>
            new(disposition, request.AccountId, request.MessageId, request.LabelId,
                request.Apply, changed,
                disposition == MessageLabelEffectDisposition.Committed
                    ? operation?.Id : null,
                disposition == MessageLabelEffectDisposition.NoEffect
                    ? null : attemptedQueueId,
                false, detail);

        // Runtime nulls, old imported identities and unproved provider routes
        // cannot downgrade an exact selected-reader operation to ID-only SQL.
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
            (request.LabelProviderPath is { } labelPath &&
                (labelPath.Length > MaximumProviderFetchIdentityCharacters ||
                 !string.IsNullOrWhiteSpace(labelPath) &&
                     !IsProviderFetchIdentity(labelPath))) ||
            (operation is null) != (admission is null))
            return Result(MessageLabelEffectDisposition.NoEffect,
                detail: "The original label or mail source receipt is unavailable.");

        MessageLabelEffectResult? settled = null;
        IDisposable? retainedWriter = null;
        var enteredMutation = false;
        var cleanupHeld = false;
        try
        {
            if (operation is not null)
            {
                if (string.IsNullOrWhiteSpace(request.LabelProviderPath) ||
                    operation.AccountId != request.AccountId ||
                    operation.MessageId != request.MessageId ||
                    !string.Equals(admission!.Identity.AccountIncarnationId,
                        request.AccountIncarnationId, StringComparison.Ordinal) ||
                    operation.Kind != (request.Apply
                        ? MessageOperationKind.ApplyLabel
                        : MessageOperationKind.RemoveLabel) ||
                    operation.CreationIdentity != admission.Identity)
                {
                    settled = Result(MessageLabelEffectDisposition.NoEffect,
                        detail: "The original selected label writer no longer matches.");
                }
                else
                {
                    ValidateFreshMessageOperation(operation, cancellationToken);
                    var payload = ProviderNeutralMailOperationPayloads
                        .Deserialize<LabelMailOperation>(operation);
                    RequireMessageCommandLocation(payload.Message);
                    if (payload.Message != request.SourceLocation ||
                        !string.Equals(payload.LabelName, request.LabelName,
                            StringComparison.Ordinal) ||
                        !string.Equals(payload.LabelProviderPath,
                            request.LabelProviderPath, StringComparison.Ordinal))
                        settled = Result(MessageLabelEffectDisposition.NoEffect,
                            detail: "The queued label route differs from the original selection.");
                    else
                    {
                        var issuer = Volatile.Read(ref boundQueueCreationIdentityIssuer)
                            ?? throw new InvalidOperationException(
                                "This mail store has no bound queue identity issuer.");
                        retainedWriter = issuer.RetainOperation(admission,
                            request.AccountId);
                    }
                }
            }

            if (settled is null)
            {
                var lifecycleLease =
                    await AcquireOperationLeaseAsync(cancellationToken);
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
                var exact = await ScalarAsync<long>(connection, """
                    SELECT EXISTS(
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
                          AND l.provider_path IS $labelPath);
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
                                ("$labelPath", request.LabelProviderPath));
                            if (exact != 1)
                                settled = Result(MessageLabelEffectDisposition.NoEffect,
                                    detail: "The original mail or label lifetime changed.");
                            else
                            {
                                var present = await IsVerifiedMessageLabelPresentAsync(
                                    connection, transaction, request.MessageId,
                                    request.LabelId, cancellationToken);
                                var changed = request.Apply ? !present : present;
                                if (!changed && operation is null)
                                    settled = Result(MessageLabelEffectDisposition.NoEffect,
                                        detail: "The exact local label membership is already settled.") with
                                    {
                                        VerifiedExactAlreadySettledMembership = true
                                    };
                                else
                                {
                                    enteredMutation = true;
                                    if (operation is not null)
                                        await InsertFreshMessageOperationAsync(connection,
                                            transaction, operation, cancellationToken);
                                    if (changed)
                                    {
                                        var sql = request.Apply
                                            ? "INSERT INTO message_labels (message_id, label_id) VALUES ($messageId, $labelId);"
                                            : "DELETE FROM message_labels WHERE message_id = $messageId AND label_id = $labelId;";
                                        await ExecuteNonQueryAsync(connection, sql,
                                            cancellationToken, transaction,
                                            ("$messageId", request.MessageId),
                                            ("$labelId", request.LabelId));
                                    }
                                    await transaction.CommitAsync(cancellationToken);
                                    // Save this callback-free acknowledgement before any
                                    // connection/transaction/issuer cleanup can fault.
                                    settled = Result(MessageLabelEffectDisposition.Committed,
                                        changed);
                                }
                            }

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
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            var hadSettledEffect = settled is not null;
            settled ??= Result(enteredMutation
                    ? MessageLabelEffectDisposition.Unconfirmed
                    : MessageLabelEffectDisposition.NoEffect,
                detail: error.GetType().Name);
            if (hadSettledEffect)
                cleanupHeld = true;
        }
        finally
        {
            if (retainedWriter is not null)
            {
                try { retainedWriter.Dispose(); }
                catch (Exception error) when (error is not OutOfMemoryException)
                { cleanupHeld = true; }
            }
        }
        return (settled ?? Result(MessageLabelEffectDisposition.Unconfirmed,
            detail: "The local label effect returned no receipt.")) with
        {
            CleanupHeld = cleanupHeld
        };
    }
}
