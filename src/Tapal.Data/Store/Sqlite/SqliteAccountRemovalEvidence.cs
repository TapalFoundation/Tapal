namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IAccountRemovalSqlEvidenceStore
{
    public async Task<AccountRemovalSqlEvidenceObservation> ObserveAccountRemovalSqlEvidenceAsync(
        AccountRemovalSqlIntentStart request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var operation = ValidateRemovalIntentIdentity(
            request.AccountId, request.OperationId, request.ExpectedLocalGeneration);
        if (!Enum.IsDefined(request.Mode)) throw new ArgumentOutOfRangeException(nameof(request));
        if (request.ReviewedIdentity is { } reviewed &&
            (string.IsNullOrWhiteSpace(reviewed.PrimaryAddress) ||
             reviewed.PrimaryAddress.Length > 4096 || reviewed.PrimaryAddress.Any(char.IsControl) ||
             !Enum.IsDefined(reviewed.ProviderKind) ||
             (reviewed.AccountIncarnationId is not null &&
              (!Guid.TryParseExact(reviewed.AccountIncarnationId, "N", out var incarnation) ||
               incarnation == Guid.Empty || incarnation.ToString("N") != reviewed.AccountIncarnationId))))
            throw new ArgumentException("The reviewed SQL account identity is invalid.", nameof(request));

        AccountRemovalSqlEvidenceObservation Result(
            AccountRemovalSqlRecoveryState state, AccountRemovalSqlIntent? intent) =>
            new(request.AccountId, request.OperationId, request.ExpectedLocalGeneration,
                request.Mode, request.ReviewedIdentity, state, intent);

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
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {

                    AccountRemovalSqlIntent? intent;
                    try
                    {
                        // An unexpected or transient raw SQL stage is a hold. The ordinary
                        // intent reader intentionally exposes only stable public stages.
                        intent = await ReadAccountRemovalSqlIntentAsync(connection, transaction,
                            request.AccountId, cancellationToken);
                    }
                    catch (Exception exception) when (exception is InvalidDataException or FormatException or InvalidCastException)
                    {
                        await transaction.CommitAsync(cancellationToken);
                        return Result(AccountRemovalSqlRecoveryState.HeldForReview, null);
                    }

                    if (intent is null)
                    {
            var orphanReceipt = await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM account_removal_pop_preimages WHERE account_id IS $account)
                    OR EXISTS(SELECT 1 FROM account_removal_pop_outcomes WHERE account_id IS $account)
                    OR EXISTS(SELECT 1 FROM account_removal_photo_pointer_preimages WHERE account_id IS $account);
                """, cancellationToken, transaction, ("$account", request.AccountId));
                        await transaction.CommitAsync(cancellationToken);
                        return Result(orphanReceipt == 0
                            ? AccountRemovalSqlRecoveryState.IntentAbsent
                            : AccountRemovalSqlRecoveryState.HeldForReview, null);
                    }
                    if (intent.AccountId != request.AccountId ||
                        intent.OperationId.ToString("N") != operation ||
                        intent.LocalGeneration != request.ExpectedLocalGeneration ||
                        intent.Mode != request.Mode)
                    {
                        await transaction.CommitAsync(cancellationToken);
                        return Result(AccountRemovalSqlRecoveryState.HeldForReview, null);
                    }

                    // Zero/zero is the only historical-missing classification. A partial or
                    // differently bound receipt is a general hold, never reconstructed.
        var preimages = await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM account_removal_pop_preimages WHERE account_id IS $account;
            """, cancellationToken, transaction, ("$account", request.AccountId));
        var outcomes = await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM account_removal_pop_outcomes WHERE account_id IS $account;
            """, cancellationToken, transaction, ("$account", request.AccountId));
                    if (preimages == 0 && outcomes == 0)
                    {
                        await transaction.CommitAsync(cancellationToken);
                        return Result(AccountRemovalSqlRecoveryState.HistoricalOrMissingPopReceipt, null);
                    }
                    if (preimages != 1 || outcomes != 1)
                    {
                        await transaction.CommitAsync(cancellationToken);
                        return Result(AccountRemovalSqlRecoveryState.HeldForReview, null);
                    }

                    var terminalDeleted = intent.Stage == AccountRemovalSqlStage.LocalDeleted;
                    try
                    {
                        await RequireAccountRemovalPopLifecycleOutcomeAsync(connection, transaction,
                            request.AccountId, operation, request.ExpectedLocalGeneration, request.Mode,
                            terminalDeleted, cancellationToken);
                        if (request.ReviewedIdentity is not null)
                        {
                            if (terminalDeleted)
                                await RequireReviewedRemovalPreimageIdentityAsync(
                                    connection, transaction, request, operation, cancellationToken);
                            else
                                await RequireReviewedRemovalIdentityAsync(
                                    connection, transaction, request, cancellationToken);
                        }
                        if (intent.PersonalInformationReceipt is not null)
                        {
                            await RequireAccountRemovalPhotoPointerPreimageAsync(
                                connection, transaction, intent, cancellationToken);
                            await RequireNoPostCheckpointAccountContactsOrEventsAsync(
                                connection, transaction, request.AccountId, cancellationToken);
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        await transaction.CommitAsync(cancellationToken);
                        return Result(AccountRemovalSqlRecoveryState.HeldForReview, null);
                    }

                    AccountRemovalSqlRecoveryState state;
                    if (intent.Stage == AccountRemovalSqlStage.Begun && !intent.IsSealed &&
                        intent.PersonalInformationReceipt is null)
                        state = AccountRemovalSqlRecoveryState.Prepared;
                    else if (intent.Stage == AccountRemovalSqlStage.MutationAdmitted && !intent.IsSealed)
                        state = AccountRemovalSqlRecoveryState.MutationAdmitted;
                    else if ((intent.Stage is AccountRemovalSqlStage.LocalDeleted or AccountRemovalSqlStage.LocalArchived) &&
                             intent.PersonalInformationReceipt is not null &&
                             (intent.Stage == AccountRemovalSqlStage.LocalDeleted) ==
                             (intent.Mode == AccountRemovalSqlMode.DeleteLocalData))
                        state = intent.IsSealed
                            ? AccountRemovalSqlRecoveryState.SealedSqlExternalCleanupUnverified
                            : AccountRemovalSqlRecoveryState.TerminalSqlPendingExternalCleanup;
                    else
                        state = AccountRemovalSqlRecoveryState.HeldForReview;

                    await transaction.CommitAsync(cancellationToken);
                    return Result(state, state == AccountRemovalSqlRecoveryState.HeldForReview ? null : intent);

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
