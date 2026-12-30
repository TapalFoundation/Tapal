using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // The approved Cleaning Move source is checked before an effect and again
    // by its final guarded UPDATE. Both queued and local paths use these exact
    // account/lifetime terms inside their own original transaction.
    private const string ApprovedMoveAccountSourceSql =
        "FROM accounts AS account JOIN account_removal_generations AS lifetime " +
        "ON lifetime.account_id COLLATE BINARY = account.id " +
        "WHERE account.id = $accountId COLLATE BINARY " +
        "AND account.provider_kind = $approvedProviderKind COLLATE BINARY " +
        "AND typeof(account.is_enabled) = 'integer' AND account.is_enabled = 1 " +
        "AND NOT EXISTS(SELECT 1 FROM account_removal_intents AS removal " +
        "WHERE removal.account_id COLLATE BINARY = account.id) " +
        "AND NOT EXISTS(SELECT 1 FROM restored_account_reservations AS restored " +
        "WHERE restored.account_id COLLATE BINARY = account.id) " +
        "AND ((account.account_incarnation_id IS NULL AND $approvedAccountIncarnation IS NULL) " +
        "OR (typeof(account.account_incarnation_id) = 'text' " +
        "AND account.account_incarnation_id COLLATE BINARY = $approvedAccountIncarnation))";

    private static readonly string ApprovedMoveAccountGenerationSql =
        "SELECT COALESCE((SELECT lifetime.generation " +
        ApprovedMoveAccountSourceSql + "), '');";

    private static readonly string ApprovedMoveAccountGuardSql =
        "EXISTS(SELECT 1 " + ApprovedMoveAccountSourceSql +
        " AND lifetime.generation COLLATE BINARY = $approvedAccountGeneration)";

    public async Task<MessageMoveEffectResult> ApplyMessageMoveOperationWithEffectAsync(
        QueuedMailOperation operation, string destinationFolderId,
        string expectedLocalIncarnationToken, MessageMoveExpectedRoute expectedRoute,
        IQueueCreationIdentityAdmission admission, CancellationToken cancellationToken) =>
        await ApplyMessageMoveOperationWithEffectCoreAsync(operation,
            destinationFolderId, expectedLocalIncarnationToken, expectedRoute,
            expectedAccountIncarnationId: null, expectedPlacementGeneration: null,
            expectedProviderKind: null, expectedLocalAccountGeneration: null,
            admission: admission, cancellationToken: cancellationToken);

    public async Task<MessageMoveEffectResult> ApplyMessageMoveOperationWithEffectAsync(
        QueuedMailOperation operation, string destinationFolderId,
        string expectedLocalIncarnationToken, MessageMoveExpectedRoute expectedRoute,
        MailProviderKind expectedProviderKind, string expectedLocalAccountGeneration,
        IQueueCreationIdentityAdmission admission, CancellationToken cancellationToken) =>
        await ApplyMessageMoveOperationWithEffectCoreAsync(operation,
            destinationFolderId, expectedLocalIncarnationToken, expectedRoute,
            expectedAccountIncarnationId: null, expectedPlacementGeneration: null,
            expectedProviderKind: expectedProviderKind,
            expectedLocalAccountGeneration: expectedLocalAccountGeneration,
            admission: admission, cancellationToken: cancellationToken);

    public Task<MessageMoveEffectResult> ApplyMessageMoveOperationWithEffectAsync(
        QueuedMailOperation operation, string destinationFolderId,
        string expectedLocalIncarnationToken, MessageMoveExpectedRoute expectedRoute,
        MailProviderKind expectedProviderKind, string expectedLocalAccountGeneration,
        OriginalMailingListCleaningExpectation expectedCleaning,
        IQueueCreationIdentityAdmission admission, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expectedCleaning);
        var cleaningOutput = new OriginalCleaningOutputAdmission();
        if (!cleaningOutput.Charge(32768, 16384))
            throw new InvalidOperationException("The fixed original cleaning input allowance is unavailable.");
        // Retain the actual unwrapped full Task; provider SQLite may be inline.
        // Only this new explicit predicate route changes scheduling.
        return Task.Run(() => ApplyMessageMoveOperationWithEffectCoreAsync(operation,
            destinationFolderId, expectedLocalIncarnationToken, expectedRoute,
            expectedAccountIncarnationId: null, expectedPlacementGeneration: null,
            expectedProviderKind, expectedLocalAccountGeneration, admission, cancellationToken,
            expectedCleaning, cleaningOutput), cancellationToken);
    }

    public Task<MessageMoveEffectResult> ApplyMessageMoveOperationWithEffectAsync(
        QueuedMailOperation operation,string destinationFolderId,string expectedLocalIncarnationToken,
        MessageMoveExpectedRoute expectedRoute,MailProviderKind expectedProviderKind,string expectedLocalAccountGeneration,
        OriginalMailingListFrozenMoveExpectation expectedFrozen,IQueueCreationIdentityAdmission admission,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(expectedFrozen);
        var output=new OriginalCleaningOutputAdmission();
        if(!output.Charge(32768,16384))throw InvalidFrozenCleaningProjection();
        return Task.Run(async ()=>
        {
            using var retained=RetainFrozenCleaningPublication(expectedFrozen.Publication);
            return await ApplyMessageMoveOperationWithEffectCoreAsync(operation,destinationFolderId,
                expectedLocalIncarnationToken,expectedRoute,null,null,expectedProviderKind,expectedLocalAccountGeneration,
                admission,token,expectedFrozen.CurrentOriginal,output,expectedFrozen,retained).ConfigureAwait(false);
        },token);
    }

    public async Task<MessageMoveEffectResult> RestoreMessageMoveOperationWithEffectAsync(
        QueuedMailOperation operation, string destinationFolderId,
        string expectedAccountIncarnationId, string expectedLocalIncarnationToken,
        string expectedPlacementGeneration, MessageMoveExpectedRoute expectedRoute,
        IQueueCreationIdentityAdmission admission, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation.AccountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation.MessageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationFolderId);
        if (operation.Kind != MessageOperationKind.Restore ||
            !CanonicalMoveAccountIncarnation(expectedAccountIncarnationId) ||
            !IsValidMessageIncarnation(expectedPlacementGeneration) ||
            !IsValidMessageIncarnation(expectedLocalIncarnationToken))
            return QueuedResult(MessageMoveEffectDisposition.NoEffect, operation,
                destinationFolderId, null, null, null, accountGeneration: null,
                imapSourceLocation: null, cleanupHeld: false,
                reviewDetail: "The original move lifetime or placement receipt is unavailable.");
        return await ApplyMessageMoveOperationWithEffectCoreAsync(operation,
            destinationFolderId, expectedLocalIncarnationToken, expectedRoute,
            expectedAccountIncarnationId, expectedPlacementGeneration,
            expectedProviderKind: null,
            expectedLocalAccountGeneration: null,
            admission: admission, cancellationToken: cancellationToken);
    }

    private static bool CanonicalMoveAccountIncarnation(string? value) =>
        Guid.TryParseExact(value, "N", out var parsed) && parsed != Guid.Empty &&
        string.Equals(parsed.ToString("N"), value, StringComparison.Ordinal);

    private async Task<MessageMoveEffectResult> ApplyMessageMoveOperationWithEffectCoreAsync(
        QueuedMailOperation operation, string destinationFolderId,
        string expectedLocalIncarnationToken, MessageMoveExpectedRoute expectedRoute,
        string? expectedAccountIncarnationId, string? expectedPlacementGeneration,
        MailProviderKind? expectedProviderKind, string? expectedLocalAccountGeneration,
        IQueueCreationIdentityAdmission admission, CancellationToken cancellationToken,
        OriginalMailingListCleaningExpectation? expectedCleaning = null,
        OriginalCleaningOutputAdmission? cleaningOutput = null,
        OriginalMailingListFrozenMoveExpectation? expectedFrozen = null,
        IRetainedOriginalCleaningBatchOperation? retainedFrozen = null,
        SubscriptionActionTransaction? subscription = null)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation.AccountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation.MessageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationFolderId);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedLocalIncarnationToken);
        ArgumentNullException.ThrowIfNull(expectedRoute);
        if ((expectedAccountIncarnationId is null) !=
            (expectedPlacementGeneration is null) ||
            expectedPlacementGeneration is not null &&
            operation.Kind != MessageOperationKind.Restore)
            throw new ArgumentException("Restore requires the original lifetime, placement, and Restore operation.");
        if ((expectedLocalAccountGeneration is null) != (expectedProviderKind is null) ||
            expectedLocalAccountGeneration is not null &&
            (!IsValidMessageIncarnation(expectedLocalAccountGeneration) ||
             !Enum.IsDefined(expectedProviderKind!.Value)))
            return QueuedResult(MessageMoveEffectDisposition.NoEffect, operation,
                destinationFolderId, null, null, null, accountGeneration: null,
                imapSourceLocation: null, cleanupHeld: false,
                reviewDetail: "The approved local account generation is unavailable.");

        string? acknowledgedPreviousFolder = null;
        string? acknowledgedPreviousPlacement = null;
        string? acknowledgedPlacement = null;
        string? acknowledgedAccountGeneration = null;
        RemoteMessageLocation? acknowledgedImapSourceLocation = null;
        try
        {
            await ApplyMessageMoveOperationCoreAsync(operation, destinationFolderId,
                admission, expectedLocalIncarnationToken, expectedRoute,
                expectedAccountIncarnationId, expectedPlacementGeneration,
                expectedProviderKind,
                expectedLocalAccountGeneration,
                (previous, predecessorPlacement, placement, accountGeneration, imapSourceLocation) =>
                {
                    acknowledgedPreviousFolder = previous;
                    acknowledgedPreviousPlacement = predecessorPlacement;
                    acknowledgedPlacement = placement;
                    acknowledgedAccountGeneration = accountGeneration;
                    acknowledgedImapSourceLocation = imapSourceLocation;
                }, cancellationToken, expectedCleaning, cleaningOutput, expectedFrozen, retainedFrozen, subscription);
            return QueuedResult(acknowledgedPreviousFolder is null
                    ? MessageMoveEffectDisposition.Unconfirmed
                    : MessageMoveEffectDisposition.Committed,
                operation, destinationFolderId, acknowledgedPreviousFolder,
                acknowledgedPlacement,
                acknowledgedPreviousPlacement, acknowledgedAccountGeneration,
                acknowledgedImapSourceLocation,
                cleanupHeld: false,
                reviewDetail: acknowledgedPreviousFolder is null
                    ? "The store returned without a commit acknowledgement."
                    : null);
        }
        catch (StaleMessageMoveIncarnationException exception) when (acknowledgedPreviousFolder is null)
        {
            // The exact selected row was absent or changed before effect.
            return QueuedResult(MessageMoveEffectDisposition.NoEffect, operation,
                destinationFolderId, null, committedPlacementGeneration: null,
                previousPlacementGeneration: null, accountGeneration: null,
                imapSourceLocation: null,
                cleanupHeld: false, reviewDetail: exception.Message);
        }
        catch (StaleMessageMoveRouteException exception) when (acknowledgedPreviousFolder is null)
        {
            // A route mismatch is proven before effect, or a guarded UPDATE
            // held and its transaction was disposed without a commit.
            return QueuedResult(MessageMoveEffectDisposition.NoEffect, operation,
                destinationFolderId, null, committedPlacementGeneration: null,
                previousPlacementGeneration: null, accountGeneration: null,
                imapSourceLocation: null,
                cleanupHeld: false, reviewDetail: exception.Message);
        }
        catch (ImapQueuedMoveNeedsReviewException exception) when (acknowledgedPreviousFolder is null)
        {
            // These typed holds occur before queue insertion or SQL commit.
            return QueuedResult(MessageMoveEffectDisposition.NoEffect, operation,
                destinationFolderId, null, committedPlacementGeneration: null,
                previousPlacementGeneration: null, accountGeneration: null,
                imapSourceLocation: null,
                cleanupHeld: false, reviewDetail: exception.Message);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var committed = acknowledgedPreviousFolder is not null;
            return QueuedResult(committed
                    ? MessageMoveEffectDisposition.Committed
                    : MessageMoveEffectDisposition.Unconfirmed,
                operation, destinationFolderId, acknowledgedPreviousFolder,
                acknowledgedPlacement, acknowledgedPreviousPlacement,
                acknowledgedAccountGeneration, acknowledgedImapSourceLocation,
                cleanupHeld: committed, reviewDetail: exception.GetType().Name);
        }
    }

    private static MessageMoveEffectResult QueuedResult(
        MessageMoveEffectDisposition disposition,
        QueuedMailOperation operation,
        string destinationFolderId,
        string? previousFolderId,
        string? committedPlacementGeneration,
        string? previousPlacementGeneration,
        string? accountGeneration,
        RemoteMessageLocation? imapSourceLocation,
        bool cleanupHeld,
        string? reviewDetail) =>
        new(disposition, operation.AccountId, operation.MessageId!, destinationFolderId,
            previousFolderId,
            disposition == MessageMoveEffectDisposition.Committed ? operation.Id : null,
            operation.Id, cleanupHeld, reviewDetail)
        {
            CommittedPlacementGeneration = disposition == MessageMoveEffectDisposition.Committed
                ? committedPlacementGeneration : null,
            PreviousPlacementGeneration = disposition == MessageMoveEffectDisposition.Committed
                ? previousPlacementGeneration : null,
            CommittedLocalAccountGeneration = disposition == MessageMoveEffectDisposition.Committed
                ? accountGeneration : null,
            CommittedImapSourceLocation = disposition == MessageMoveEffectDisposition.Committed
                ? imapSourceLocation : null
        };

    public async Task<MessageMoveEffectResult> MoveMessageToFolderWithEffectAsync(
        string accountId, string messageId, string destinationFolderId,
        string expectedLocalIncarnationToken, MessageMoveExpectedRoute expectedRoute,
        CancellationToken cancellationToken) =>
        await MoveMessageToFolderWithEffectCoreAsync(accountId, null, messageId,
            destinationFolderId, expectedLocalIncarnationToken, expectedRoute,
            expectedPlacementGeneration: null, expectedProviderKind: null,
            expectedLocalAccountGeneration: null,
            cancellationToken: cancellationToken);

    public async Task<MessageMoveEffectResult> MoveMessageToFolderWithEffectAsync(
        string accountId, string expectedAccountIncarnationId,
        string messageId, string destinationFolderId,
        string expectedLocalIncarnationToken, MessageMoveExpectedRoute expectedRoute,
        CancellationToken cancellationToken) =>
        await MoveMessageToFolderWithEffectCoreAsync(accountId,
            expectedAccountIncarnationId, messageId, destinationFolderId,
            expectedLocalIncarnationToken, expectedRoute,
            expectedPlacementGeneration: null, expectedProviderKind: null,
            expectedLocalAccountGeneration: null,
            cancellationToken: cancellationToken);

    public async Task<MessageMoveEffectResult> MoveMessageToFolderWithEffectAsync(
        string accountId, string? expectedAccountIncarnationId,
        string messageId, string destinationFolderId,
        string expectedLocalIncarnationToken, MessageMoveExpectedRoute expectedRoute,
        MailProviderKind expectedProviderKind,
        string expectedLocalAccountGeneration, CancellationToken cancellationToken) =>
        await MoveMessageToFolderWithEffectCoreAsync(accountId,
            expectedAccountIncarnationId, messageId, destinationFolderId,
            expectedLocalIncarnationToken, expectedRoute,
            expectedPlacementGeneration: null,
            expectedProviderKind: expectedProviderKind,
            expectedLocalAccountGeneration: expectedLocalAccountGeneration,
            cancellationToken: cancellationToken);

    public Task<MessageMoveEffectResult> MoveMessageToFolderWithEffectAsync(
        string accountId, string? expectedAccountIncarnationId,
        string messageId, string destinationFolderId,
        string expectedLocalIncarnationToken, MessageMoveExpectedRoute expectedRoute,
        MailProviderKind expectedProviderKind, string expectedLocalAccountGeneration,
        OriginalMailingListCleaningExpectation expectedCleaning, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expectedCleaning);
        var cleaningOutput = new OriginalCleaningOutputAdmission();
        if (!cleaningOutput.Charge(32768, 16384))
            throw new InvalidOperationException("The fixed original cleaning input allowance is unavailable.");
        return Task.Run(() => MoveMessageToFolderWithEffectCoreAsync(accountId,
            expectedAccountIncarnationId, messageId, destinationFolderId,
            expectedLocalIncarnationToken, expectedRoute, expectedPlacementGeneration: null,
            expectedProviderKind, expectedLocalAccountGeneration, cancellationToken,
            expectedCleaning, cleaningOutput), cancellationToken);
    }

    public Task<MessageMoveEffectResult> MoveMessageToFolderWithEffectAsync(
        string accountId,string? expectedAccountIncarnationId,string messageId,string destinationFolderId,
        string expectedLocalIncarnationToken,MessageMoveExpectedRoute expectedRoute,MailProviderKind expectedProviderKind,
        string expectedLocalAccountGeneration,OriginalMailingListFrozenMoveExpectation expectedFrozen,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(expectedFrozen);
        var output=new OriginalCleaningOutputAdmission();
        if(!output.Charge(32768,16384))throw InvalidFrozenCleaningProjection();
        return Task.Run(async ()=>
        {
            using var retained=RetainFrozenCleaningPublication(expectedFrozen.Publication);
            return await MoveMessageToFolderWithEffectCoreAsync(accountId,expectedAccountIncarnationId,messageId,
                destinationFolderId,expectedLocalIncarnationToken,expectedRoute,null,expectedProviderKind,
                expectedLocalAccountGeneration,token,expectedFrozen.CurrentOriginal,output,expectedFrozen,retained).ConfigureAwait(false);
        },token);
    }

    public async Task<MessageMoveEffectResult> RestoreMessageToFolderWithEffectAsync(
        string accountId, string expectedAccountIncarnationId,
        string messageId, string destinationFolderId,
        string expectedLocalIncarnationToken, string expectedPlacementGeneration,
        MessageMoveExpectedRoute expectedRoute, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationFolderId);
        if (!CanonicalMoveAccountIncarnation(expectedAccountIncarnationId) ||
            !IsValidMessageIncarnation(expectedPlacementGeneration) ||
            !IsValidMessageIncarnation(expectedLocalIncarnationToken))
            return LocalResult(MessageMoveEffectDisposition.NoEffect,
                accountId, messageId, destinationFolderId, null, false,
                "The original move lifetime or placement receipt is unavailable.");
        return await MoveMessageToFolderWithEffectCoreAsync(accountId,
            expectedAccountIncarnationId, messageId, destinationFolderId,
            expectedLocalIncarnationToken, expectedRoute,
            expectedPlacementGeneration, expectedProviderKind: null,
            expectedLocalAccountGeneration: null,
            cancellationToken: cancellationToken);
    }

    private async Task<MessageMoveEffectResult> MoveMessageToFolderWithEffectCoreAsync(
        string accountId, string? expectedAccountIncarnationId,
        string messageId, string destinationFolderId,
        string expectedLocalIncarnationToken, MessageMoveExpectedRoute expectedRoute,
        string? expectedPlacementGeneration, MailProviderKind? expectedProviderKind,
        string? expectedLocalAccountGeneration,
        CancellationToken cancellationToken,
        OriginalMailingListCleaningExpectation? expectedCleaning = null,
        OriginalCleaningOutputAdmission? cleaningOutput = null,
        OriginalMailingListFrozenMoveExpectation? expectedFrozen = null,
        IRetainedOriginalCleaningBatchOperation? retainedFrozen = null,
        SubscriptionActionTransaction? subscription = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationFolderId);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedLocalIncarnationToken);
        ArgumentNullException.ThrowIfNull(expectedRoute);
        if (expectedAccountIncarnationId is not null &&
            (!Guid.TryParseExact(expectedAccountIncarnationId, "N", out var parsedAccount) ||
             parsedAccount == Guid.Empty ||
             !string.Equals(parsedAccount.ToString("N"),
                 expectedAccountIncarnationId, StringComparison.Ordinal)))
            return LocalResult(MessageMoveEffectDisposition.NoEffect,
                accountId, messageId, destinationFolderId, null, false,
                "The original account lifetime is unavailable.");
        if (expectedPlacementGeneration is not null &&
            (!IsValidMessageIncarnation(expectedPlacementGeneration) ||
             expectedAccountIncarnationId is null))
            return LocalResult(MessageMoveEffectDisposition.NoEffect,
                accountId, messageId, destinationFolderId, null, false,
                "The original placement receipt is unavailable.");
        if ((expectedLocalAccountGeneration is null) != (expectedProviderKind is null) ||
            expectedLocalAccountGeneration is not null &&
            (!IsValidMessageIncarnation(expectedLocalAccountGeneration) ||
             !Enum.IsDefined(expectedProviderKind!.Value)))
            return LocalResult(MessageMoveEffectDisposition.NoEffect,
                accountId, messageId, destinationFolderId, null, false,
                "The approved local account generation is unavailable.");

        MessageMoveEffectResult? settled = null;
        try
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
                    var transaction = await AcquireProfileSqlPhysicalResourceAsync(async () => (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken));
                    await using var profilePhysical3 = RetainProfileSqlResource(transaction);
                    try
                    {
                        MailMessageSummary? cleaningSummary = null;
                        if (expectedCleaning is not null)
                        {
                            cleaningSummary = await MatchOriginalCleaningMoveAsync(connection, transaction, expectedCleaning,
                                cleaningOutput!, accountId, messageId, destinationFolderId, expectedLocalIncarnationToken,
                                expectedProviderKind, expectedLocalAccountGeneration, cancellationToken);
                            if (cleaningSummary is null)
                            {
                                settled = LocalResult(MessageMoveEffectDisposition.NoEffect,
                                    accountId, messageId, destinationFolderId, null, false,
                                    "The original exact-list source or protection review changed. Review again before moving.");
                                return settled;
                            }
                        }
                        if(subscription is not null && !await PrepareSubscriptionActionAsync(connection,transaction,
                            subscription,cleaningSummary,cancellationToken).ConfigureAwait(false))
                            throw new StaleMessageMoveRouteException();
                        if(expectedFrozen is not null)
                            await RequireFrozenCleaningMoveAdmissionAsync(connection,transaction,expectedFrozen,
                                retainedFrozen ?? throw InvalidFrozenCleaningProjection(),accountId,messageId,
                                expectedFrozen.OperationId,destinationFolderId,cleaningOutput!,cancellationToken).ConfigureAwait(false);
                        string? admittedAccountGeneration = null;
                        if (expectedAccountIncarnationId is not null)
                        {
                var originalAccount = await ScalarAsync<long>(connection, """
                    SELECT EXISTS(SELECT 1 FROM accounts AS account
                        WHERE typeof(account.id) = 'text'
                          AND account.id COLLATE BINARY = $accountId
                          AND typeof(account.account_incarnation_id) = 'text'
                          AND account.account_incarnation_id COLLATE BINARY = $accountIncarnation);
                    """, cancellationToken, transaction,
                                ("$accountId", accountId),
                                ("$accountIncarnation", expectedAccountIncarnationId));
                            if (originalAccount != 1)
                            {
                                settled = LocalResult(MessageMoveEffectDisposition.NoEffect,
                                    accountId, messageId, destinationFolderId, null, false,
                                    "The original account lifetime changed before this move.");
                                return settled;
                            }
                        }
                        if (expectedLocalAccountGeneration is not null)
                        {
                            admittedAccountGeneration = await ScalarAsync<string>(connection,
                                ApprovedMoveAccountGenerationSql, cancellationToken, transaction,
                                ("$accountId", accountId),
                                ("$approvedProviderKind", expectedProviderKind!.Value.ToString()),
                                ("$approvedAccountIncarnation", expectedAccountIncarnationId));
                            if (!string.Equals(admittedAccountGeneration,
                                    expectedLocalAccountGeneration, StringComparison.Ordinal))
                            {
                                settled = LocalResult(MessageMoveEffectDisposition.NoEffect,
                                    accountId, messageId, destinationFolderId, null, false,
                                    "The approved local account lifetime changed before this move.");
                                return settled;
                            }
                        }
                        var summary = expectedCleaning is null
                            ? await ReadSummaryAsync(connection, messageId, cancellationToken, transaction)
                            : cleaningSummary;
                        if (summary is null || !string.Equals(summary.AccountId, accountId, StringComparison.Ordinal))
                        {
                            settled = LocalResult(MessageMoveEffectDisposition.NoEffect,
                                accountId, messageId, destinationFolderId, null, false,
                                "The message no longer belongs to the requested account.");
                            return settled;
                        }
                        if (!IsValidMessageIncarnation(expectedLocalIncarnationToken) ||
                            !string.Equals(summary.LocalIncarnationToken, expectedLocalIncarnationToken,
                                StringComparison.Ordinal))
                        {
                            settled = LocalResult(MessageMoveEffectDisposition.NoEffect,
                                accountId, messageId, destinationFolderId, null, false,
                                "The selected message row has changed. Refresh before moving it.");
                            return settled;
                        }
                        if (expectedPlacementGeneration is not null &&
                await ScalarAsync<long>(connection, """
                    SELECT EXISTS(SELECT 1 FROM message_folder_placements AS placement
                        WHERE placement.message_id COLLATE BINARY = $messageId
                          AND placement.generation COLLATE BINARY = $generation);
                    """, cancellationToken, transaction,
                                ("$messageId", messageId),
                                ("$generation", expectedPlacementGeneration)) != 1)
                        {
                            settled = LocalResult(MessageMoveEffectDisposition.NoEffect,
                                accountId, messageId, destinationFolderId, null, false,
                                "The original folder placement changed before restore.");
                            return settled;
                        }
                        if (!string.Equals(summary.FolderId, expectedRoute.SourceFolderId, StringComparison.Ordinal) ||
                            !string.Equals(summary.ProviderMessageId ?? summary.Id,
                                expectedRoute.SourceProviderMessageId, StringComparison.Ordinal))
                        {
                            settled = LocalResult(MessageMoveEffectDisposition.NoEffect,
                                accountId, messageId, destinationFolderId, null, false,
                                "The selected message source route changed. Refresh before moving it.");
                            return settled;
                        }
                        if (LegacySampleMailboxIdentity.IsReservedAccountId(summary.AccountId))
                        {
                            settled = LocalResult(MessageMoveEffectDisposition.NoEffect,
                                accountId, messageId, destinationFolderId, null, false,
                                "Historical sample mail is held for local ownership review.");
                            return settled;
                        }
            var validSource = await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM folders AS source
                    WHERE source.id = $sourceFolderId COLLATE BINARY
                      AND source.account_id = $accountId COLLATE BINARY
                      AND source.kind = $sourceKind COLLATE BINARY
                      AND COALESCE(source.provider_path, source.name) COLLATE BINARY = $sourcePath);
                """, cancellationToken, transaction,
                            ("$sourceFolderId", expectedRoute.SourceFolderId),
                            ("$accountId", accountId),
                            ("$sourceKind", expectedRoute.SourceFolderKind.ToString()),
                            ("$sourcePath", expectedRoute.SourceFolderProviderPath));
                        if (validSource != 1)
                        {
                            settled = LocalResult(MessageMoveEffectDisposition.NoEffect,
                                accountId, messageId, destinationFolderId, null, false,
                                "The selected source folder route changed. Refresh before moving it.");
                            return settled;
                        }
            var validDestination = await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM folders AS destination
                    WHERE destination.id = $folderId COLLATE BINARY
                      AND destination.account_id = $accountId COLLATE BINARY
                      AND destination.kind = $destinationKind COLLATE BINARY
                      AND COALESCE(destination.provider_path, destination.name) COLLATE BINARY = $destinationPath);
                """, cancellationToken, transaction,
                            ("$folderId", destinationFolderId), ("$accountId", accountId),
                            ("$destinationKind", expectedRoute.DestinationFolderKind.ToString()),
                            ("$destinationPath", expectedRoute.DestinationFolderProviderPath));
                        if (validDestination != 1)
                        {
                            settled = LocalResult(MessageMoveEffectDisposition.NoEffect,
                                accountId, messageId, destinationFolderId, null, false,
                                "The selected destination folder route changed. Refresh before moving it.");
                            return settled;
                        }

            if (await ScalarAsync<long>(connection, """
                    SELECT EXISTS(SELECT 1 FROM message_folder_placements
                        WHERE message_id COLLATE BINARY = $messageId);
                    """, cancellationToken, transaction,
                                ("$messageId", messageId)) != 1)
                            throw new StaleMessageMoveRouteException();
            var previousPlacement = await ScalarAsync<string>(connection, """
                SELECT generation FROM message_folder_placements
                WHERE message_id COLLATE BINARY = $messageId;
                """, cancellationToken, transaction,
                            ("$messageId", messageId));
                        if (!IsValidMessageIncarnation(previousPlacement) ||
                            expectedPlacementGeneration is not null &&
                            !string.Equals(previousPlacement,
                                expectedPlacementGeneration, StringComparison.Ordinal))
                            throw new StaleMessageMoveRouteException();

                        await PreserveInitialProviderLocationAsync(connection, transaction,
                            accountId, messageId, cancellationToken);
                        if(subscription is not null)
                            await ApplySubscriptionReadProjectionAsync(connection,transaction,subscription,cancellationToken).ConfigureAwait(false);
                        {
                            var update = CreateCommand(connection,
                                "UPDATE messages SET folder_id = $folderId " +
                                "WHERE id = $messageId AND account_id = $accountId " +
                                "AND folder_id = $sourceFolderId COLLATE BINARY " +
                                "AND COALESCE(provider_message_id, id) COLLATE BINARY = $sourceProviderMessageId " +
                                "AND EXISTS(SELECT 1 FROM message_row_incarnations AS v " +
                                "WHERE v.message_id = $messageId AND v.incarnation COLLATE BINARY = $incarnation) " +
                                "AND EXISTS(SELECT 1 FROM message_folder_placements AS p " +
                                "WHERE p.message_id COLLATE BINARY = $messageId " +
                                "AND p.generation COLLATE BINARY = $placement) " +
                                "AND ($accountIncarnation IS NULL OR EXISTS(SELECT 1 FROM accounts AS account " +
                                "WHERE account.id COLLATE BINARY = $accountId " +
                                "AND typeof(account.account_incarnation_id) = 'text' " +
                                "AND account.account_incarnation_id COLLATE BINARY = $accountIncarnation)) " +
                                "AND ($approvedAccountGeneration IS NULL OR " + ApprovedMoveAccountGuardSql + ") " +
                                "AND EXISTS(SELECT 1 FROM folders AS source WHERE source.id = $sourceFolderId COLLATE BINARY " +
                                "AND source.account_id = $accountId COLLATE BINARY " +
                                "AND source.kind = $sourceKind COLLATE BINARY " +
                                "AND COALESCE(source.provider_path, source.name) COLLATE BINARY = $sourcePath) " +
                                "AND EXISTS(SELECT 1 FROM folders AS destination WHERE destination.id = $folderId COLLATE BINARY " +
                                "AND destination.account_id = $accountId COLLATE BINARY " +
                                "AND destination.kind = $destinationKind COLLATE BINARY " +
                                "AND COALESCE(destination.provider_path, destination.name) COLLATE BINARY = $destinationPath) " +
                                "RETURNING id;",
                                transaction);
                            await using var profilePhysical4 = RetainProfileSqlResource(update);
                            try
                            {
                                AddParameter(update, "$messageId", messageId);
                                AddParameter(update, "$folderId", destinationFolderId);
                                AddParameter(update, "$accountId", accountId);
                                AddParameter(update, "$incarnation", expectedLocalIncarnationToken);
                                AddParameter(update, "$placement", previousPlacement);
                                AddParameter(update, "$accountIncarnation", expectedAccountIncarnationId);
                                AddParameter(update, "$approvedAccountGeneration", expectedLocalAccountGeneration);
                                AddParameter(update, "$approvedProviderKind", expectedProviderKind?.ToString());
                                AddParameter(update, "$approvedAccountIncarnation", expectedAccountIncarnationId);
                                AddParameter(update, "$sourceFolderId", expectedRoute.SourceFolderId);
                                AddParameter(update, "$sourceProviderMessageId", expectedRoute.SourceProviderMessageId);
                                AddParameter(update, "$sourceKind", expectedRoute.SourceFolderKind.ToString());
                                AddParameter(update, "$sourcePath", expectedRoute.SourceFolderProviderPath);
                                AddParameter(update, "$destinationKind", expectedRoute.DestinationFolderKind.ToString());
                                AddParameter(update, "$destinationPath", expectedRoute.DestinationFolderProviderPath);
                                var changed = await AcquireProfileSqlPhysicalResourceAsync(async () => await update.ExecuteReaderAsync(cancellationToken));
                                await using var profilePhysical5 = RetainProfileSqlResource(changed);
                                try
                                {
                                    if (!await changed.ReadAsync(cancellationToken) ||
                                        !string.Equals(changed.GetString(0), messageId, StringComparison.Ordinal))
                                        throw new StaleMessageMoveRouteException();

                                }
                                catch (Exception profileBodyFailure)
                                {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
            var committedPlacement = await ScalarAsync<string>(connection, """
                SELECT generation FROM message_folder_placements
                WHERE message_id COLLATE BINARY = $messageId;
                """, cancellationToken, transaction,
                            ("$messageId", messageId));
                        if (!IsValidMessageIncarnation(committedPlacement) ||
                            string.Equals(committedPlacement, previousPlacement,
                                StringComparison.Ordinal))
                            throw new StaleMessageMoveRouteException();
                        await RecalculateFolderCountsAsync(connection, accountId, cancellationToken, transaction);
                        if(expectedFrozen is not null)
                            await LinkFrozenCleaningMoveCommitAsync(connection,transaction,expectedFrozen,
                                retainedFrozen ?? throw InvalidFrozenCleaningProjection(),expectedFrozen.OperationId,
                                committedPlacement!,queueId:null,cancellationToken).ConfigureAwait(false);
                        if(subscription is not null)
                            await LinkSubscriptionCurrentActionCommitAsync(connection,transaction,subscription,
                                committedPlacement,null,null,admittedAccountGeneration,null,cancellationToken).ConfigureAwait(false);
                        await transaction.CommitAsync(cancellationToken);
                        subscription?.ObserveCommitReturned();
                        settled = LocalResult(MessageMoveEffectDisposition.Committed,
                            accountId, messageId, destinationFolderId, summary.FolderId, false, null) with
                            {
                                PreviousPlacementGeneration = previousPlacement,
                                CommittedPlacementGeneration = committedPlacement,
                                CommittedLocalAccountGeneration = admittedAccountGeneration
                            };
                        // Return runs async disposal. A later disposal fault is caught
                        // below with the committed receipt already captured.
                        return settled;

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
        catch (StaleMessageMoveRouteException exception) when (settled is null)
        {
            // The guarded UPDATE failed before commit and transaction disposal
            // completed. A cleanup fault instead reaches the generic catch.
            return LocalResult(MessageMoveEffectDisposition.NoEffect,
                accountId, messageId, destinationFolderId, null, false,
                exception.Message);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (settled is not null)
                return settled with { CleanupHeld = true, ReviewDetail = exception.GetType().Name };
            return LocalResult(MessageMoveEffectDisposition.Unconfirmed,
                accountId, messageId, destinationFolderId, null, false,
                exception.GetType().Name);
        }
    }

    private static MessageMoveEffectResult LocalResult(
        MessageMoveEffectDisposition disposition,
        string accountId,
        string messageId,
        string destinationFolderId,
        string? previousFolderId,
        bool cleanupHeld,
        string? reviewDetail) =>
        new(disposition, accountId, messageId, destinationFolderId, previousFolderId,
            null, null, cleanupHeld, reviewDetail);
}
