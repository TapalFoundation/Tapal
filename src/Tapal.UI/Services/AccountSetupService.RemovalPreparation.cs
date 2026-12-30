using Tapal.Data.Store;

namespace Tapal.App.Services;

/// <summary>
/// Durable checkpoint before credential revocation, photo cleanup, or local mail
/// deletion. It is not an account-removal success result.
/// </summary>
public sealed record AccountRemovalPreparationReceipt(
    string AccountId,
    Guid OperationId,
    string LocalGeneration,
    AccountRemovalSqlMode Mode,
    string? RemovalWriterGeneration,
    AccountRemovalSqlStage SqlStage,
    ContactMergeRemovalReceipt PrivateDecisionReceipt,
    string HeldStage,
    PendingRemovalCredentialWitness CredentialWitness);

/// <summary>
/// Exact-operation local cleanup prerequisites. The account is still configured
/// and neither credential removal nor cached-photo deletion has completed.
/// </summary>
public sealed record AccountRemovalLocalCleanupPreparationReceipt(
    AccountRemovalPreparationReceipt Admission,
    ContactProviderPhotoCleanupPreparationReceipt Photo,
    AccountRemovalSqlPersonalInformationReceipt PersonalInformation,
    AccountRemovalLocalCleanupHold HeldStage);

public enum AccountRemovalLocalCleanupHold
{
    CredentialAndOperationBoundPhotoPruneRequired
}

public sealed partial class AccountSetupService
{
    /// <summary>
    /// Prepare one reviewed removal operation through its private-decision receipt.
    /// The caller supplies and retains the operation ID for exact retries. An
    /// exception after a write is an uncertain checkpoint, not a rollback: retry
    /// this same ID and review token, or inspect the persisted operation.
    /// This method deliberately stops before credential, photo, and local data effects.
    /// New configured operations and matching in-flight retries currently hold
    /// before further writes until credential-retirement capability is available.
    /// </summary>
    public async Task<AccountRemovalPreparationReceipt> PrepareAccountRemovalOperationAsync(
        AccountRemovalRequest request, Guid operationId, CancellationToken cancellationToken)
    {
        var (sqlIntentStore, removalStore, decisionStore) =
            RequireRemovalPreparationCapabilities(request, operationId);
        RequireGeneralRemovalPreparationCapability(cancellationToken);

        // Lock order: retained account writer > independent SQL transaction or
        // configuration file lock > independent private-decision file lock.
        // Neither a SQL transaction nor a file lock is held across another store.
        await using var owner = await configurationStore.AcquireAccountSyncLeaseAsync(
            request.AccountId, cancellationToken);
        return await PrepareAccountRemovalOperationCoreAsync(owner, request, operationId,
            sqlIntentStore, removalStore, decisionStore, cancellationToken);
    }

    /// <summary>
    /// Continue the same reviewed operation through an exact photo-root hold and
    /// a transaction-bound SQL contact/calendar receipt. A retry must carry the
    /// original operation ID and review token; an exception can mean that one
    /// prerequisite committed and the next did not. This never deletes photo
    /// bytes, credentials, or mail and is not a removal-success result.
    /// Configured operations currently hold before this local cleanup stage.
    /// </summary>
    public async Task<AccountRemovalLocalCleanupPreparationReceipt> PrepareAccountRemovalLocalCleanupOperationAsync(
        AccountRemovalRequest request, Guid operationId, CancellationToken cancellationToken)
    {
        var (sqlIntentStore, removalStore, decisionStore) =
            RequireRemovalPreparationCapabilities(request, operationId);
        RequireGeneralRemovalPreparationCapability(cancellationToken);
        if (contactProviderPhotoService is not IOperationBoundContactPhotoCleanupService photoService ||
            !photoService.SupportsOperationBoundPreparation)
            throw new NotSupportedException("Operation-bound contact-photo cleanup is unavailable in this build.");

        // The retained writer spans the independent checkpoints. The photo
        // service holds its cache lock while observing SQL intent, but no SQL
        // transaction is held across cache or private-file operations.
        await using var owner = await configurationStore.AcquireAccountSyncLeaseAsync(
            request.AccountId, cancellationToken);
        var admission = await PrepareAccountRemovalOperationCoreAsync(owner, request, operationId,
            sqlIntentStore, removalStore, decisionStore, cancellationToken);
        var photo = await photoService.PrepareAccountPhotoCleanupForOperationAsync(
            request.AccountId, operationId, admission.LocalGeneration, cancellationToken);
        if (photo.AccountId != request.AccountId || photo.OperationId != operationId ||
            photo.LocalGeneration != admission.LocalGeneration ||
            photo.HeldStage != ContactProviderPhotoCleanupHold.SqlPointerAndOperationBoundPhotoPruneRequired)
            throw new InvalidOperationException("The operation-bound photo hold could not be confirmed.");

        var personalInformation = await sqlIntentStore.DeleteAccountPersonalInformationForIntentAsync(
            request.AccountId, operationId, admission.LocalGeneration, cancellationToken);
        if (personalInformation.AccountId != request.AccountId ||
            personalInformation.OperationId != operationId ||
            personalInformation.LocalGeneration != admission.LocalGeneration ||
            personalInformation.DeletedContactCount < 0 ||
            personalInformation.DeletedCalendarEventCount < 0 ||
            personalInformation.CompletedAtUtc.Offset != TimeSpan.Zero)
            throw new InvalidOperationException("The operation-bound SQL personal-information receipt could not be confirmed.");

        return new AccountRemovalLocalCleanupPreparationReceipt(admission, photo,
            personalInformation, AccountRemovalLocalCleanupHold.CredentialAndOperationBoundPhotoPruneRequired);
    }

    private (IAccountRemovalSqlIntentStore SqlIntentStore,
        IAccountRemovalGenerationStore RemovalStore,
        ContactMergeResolutionStore DecisionStore) RequireRemovalPreparationCapabilities(
        AccountRemovalRequest request, Guid operationId)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.AccountId) || request.AccountId.Length > 4096 ||
            request.AccountId.Trim() != request.AccountId || request.AccountId.Any(char.IsControl) ||
            operationId == Guid.Empty)
            throw new ArgumentException("An exact bounded account and nonempty operation ID are required.", nameof(request));
        if (localMailStore is not IAccountRemovalSqlIntentStore sqlIntentStore ||
            localMailStore is not IAccountRemovalGenerationStore removalStore ||
            localMailStore is not IProviderAccountWriterStore writerStore ||
            !ReferenceEquals(writerStore.AccountWriter, configurationStore.Writer) ||
            contactMergeResolutionStore is null)
            throw new NotSupportedException("Durable account removal preparation is unavailable in this build.");
        return (sqlIntentStore, removalStore, contactMergeResolutionStore);
    }

    private static void RequireGeneralRemovalPreparationCapability(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Configured accounts lack operation-bound credential retirement;
        // absent-profile calls to this general route lack an executable private
        // custody protocol. Hold before any legacy configuration migration or
        // SQL initialization on the way to the existing inner holds.
        throw new NotSupportedException(
            "Account removal preparation is held before store observation until operation-bound custody and recovery are available.");
    }

    private async Task<AccountRemovalPreparationReceipt> PrepareAccountRemovalOperationCoreAsync(
        ProviderAccountWriterLease owner, AccountRemovalRequest request, Guid operationId,
        IAccountRemovalSqlIntentStore sqlIntentStore, IAccountRemovalGenerationStore removalStore,
        ContactMergeResolutionStore decisionStore, CancellationToken cancellationToken)
    {
        var account = await configurationStore.ObservePendingRemovalConfigurationAsync(
            request.AccountId, owner, cancellationToken);
        var existingIntent = await sqlIntentStore.ObserveAccountRemovalSqlIntentAsync(
            request.AccountId, cancellationToken);
        var mode = request.KeepLocalMail
            ? AccountRemovalSqlMode.KeepLocalArchive : AccountRemovalSqlMode.DeleteLocalData;
        PendingAccountRemovalStart start;
        string localGeneration;
        string? removalWriterGeneration = null;

        if (account is not null)
        {
            if (account.PendingRemoval is { } pending)
            {
                if (pending.OperationId != operationId || pending.Mode != mode ||
                    !ReviewMatchesPendingRemoval(request.ReviewToken, pending, account))
                    throw new InvalidOperationException("The reviewed request does not identify the pending removal operation.");
                localGeneration = pending.LocalGeneration;
                start = new PendingAccountRemovalStart(request.AccountId, operationId,
                    localGeneration, mode, pending.ReviewedWriterGeneration,
                    pending.AccountIncarnationId, pending.MicrosoftPrincipal, pending.GooglePrincipal,
                    PendingRemovalCredentialWitness.FromAccount(account),
                    pending.ReviewedPrimaryAddress, pending.ReviewedProviderKind);
                removalWriterGeneration = pending.RemovalWriterGeneration;
            }
            else
            {
                if (existingIntent is not null)
                    throw new InvalidOperationException("A SQL removal intent exists without the matching configured operation.");
                var local = await removalStore.ObserveAccountRemovalAsync(request.AccountId, cancellationToken);
                if (!MatchesRemovalReview(request, account, local))
                    throw new InvalidOperationException("The account changed since its removal review.");
                localGeneration = request.ReviewToken!.LocalAccountGeneration;
                start = new PendingAccountRemovalStart(request.AccountId, operationId,
                    localGeneration, mode, account.WriterGeneration!, account.AccountIncarnationId,
                    account.MicrosoftPrincipal, account.GooglePrincipal,
                    PendingRemovalCredentialWitness.FromAccount(account),
                    request.ReviewToken!.ReviewedPrimaryAddress,
                    request.ReviewToken!.ReviewedProviderKind);
            }
        }
        else
        {
            // Archive-only SQL admission needs a durable configuration-side
            // account-ID reservation. An ownerless profile Save could otherwise
            // cross SQL Begin after its final no-intent check. Do not start that
            // half of the protocol from this bounded service slice.
            throw new NotSupportedException(
                "Local archive removal preparation is held until same-ID configuration reservation is available.");
        }

        // A configured connection cannot be removed in either mode until its
        // selected credential can be retired under exact, durable custody.
        // Today's secret adapters expose only name-based deletion; no adapter
        // can prove an operation-bound, version-checked retirement. Hold new
        // operations before configuration/SQL admission and private pruning.
        // Previously admitted exact operations remain held for recovery rather
        // than repeating their private or SQL cleanup. The absent-profile local
        // archive preparation below has no configured credential and is separate.
        RequireConfiguredCredentialRetirementCapability(account.PendingRemoval is not null);

        if (existingIntent is null && localMailStore is IImapMoveSeparationStore imapIntentStore &&
            await imapIntentStore.HasRetainedImapDestinationScanIntentAsync(
                request.AccountId, cancellationToken))
            throw new InvalidOperationException("A retained IMAP move record holds removal before operation admission.");

        await decisionStore.ListAsync(cancellationToken);

        var admitted = await configurationStore.BeginPendingRemovalIfReviewedAsync(
            start, owner, cancellationToken);
        var admittedCredential = admitted.PendingRemoval?.CredentialWitness;
        if (admitted.PendingRemoval is not { } persisted ||
            persisted.OperationId != operationId || persisted.LocalGeneration != localGeneration ||
            persisted.Mode != mode || admittedCredential is null ||
            admittedCredential != start.ExpectedCredentialWitness ||
            persisted.ReviewedPrimaryAddress is null ||
            persisted.ReviewedProviderKind is null ||
            !string.Equals(persisted.ReviewedPrimaryAddress,
                start.ExpectedReviewedPrimaryAddress, StringComparison.Ordinal) ||
            persisted.ReviewedProviderKind != start.ExpectedReviewedProviderKind ||
            admitted.WriterGeneration != persisted.RemovalWriterGeneration)
            throw new InvalidOperationException("The configured removal admission could not be confirmed.");
        removalWriterGeneration = persisted.RemovalWriterGeneration;

        var sqlStart = new AccountRemovalSqlIntentStart(
            request.AccountId, operationId, localGeneration, mode,
            new AccountRemovalSqlReviewedIdentity(persisted.ReviewedPrimaryAddress!,
                persisted.AccountIncarnationId, persisted.ReviewedProviderKind!.Value));
        var begun = await sqlIntentStore.BeginAccountRemovalSqlIntentAsync(sqlStart, cancellationToken);
        if (begun.AccountId != request.AccountId || begun.OperationId != operationId ||
            begun.LocalGeneration != localGeneration ||
            begun.Mode != mode || begun.IsSealed)
            throw new InvalidOperationException("The SQL removal admission could not be confirmed.");
        var advanced = await sqlIntentStore.AdvanceAccountRemovalSqlIntentAsync(
            request.AccountId, operationId, localGeneration, cancellationToken);
        if (advanced.AccountId != request.AccountId || advanced.OperationId != operationId ||
            advanced.LocalGeneration != localGeneration || advanced.Mode != mode ||
            advanced.Stage != AccountRemovalSqlStage.MutationAdmitted || advanced.IsSealed)
            throw new InvalidOperationException("The SQL removal checkpoint could not be confirmed.");

        var decisionReceipt = await decisionStore.RemoveSourceAccountForOperationAsync(
            request.AccountId, operationId, localGeneration, cancellationToken);
        if (decisionReceipt.AccountId != request.AccountId ||
            decisionReceipt.OperationId != operationId ||
            decisionReceipt.LocalGeneration != localGeneration)
            throw new InvalidOperationException("The private decision receipt could not be confirmed.");
        return new AccountRemovalPreparationReceipt(request.AccountId, operationId,
            localGeneration, mode, removalWriterGeneration, advanced.Stage, decisionReceipt,
            "CredentialAndPhotoCleanupRequiresOperationBoundRecovery",
            admittedCredential);
    }

    private static void RequireConfiguredCredentialRetirementCapability(bool isExistingOperation)
    {
        if (isExistingOperation)
            throw new InvalidOperationException(
                "The exact configured removal operation is held for recovery until operation-bound credential retirement is available. No further cleanup began.");

        throw new NotSupportedException(
            "Configured account removal cannot begin until operation-bound credential retirement is available. No cleanup began.");
    }

    private static bool ReviewMatchesPendingRemoval(
        AccountRemovalReviewToken? review, PendingAccountRemoval pending,
        StoredImapSmtpAccount account) =>
        review is { IsLocalArchive: false } &&
        review.AccountId == pending.AccountId &&
        review.LocalAccountGeneration == pending.LocalGeneration &&
        review.ConfigurationWriterGeneration == pending.ReviewedWriterGeneration &&
        review.AccountIncarnationId == pending.AccountIncarnationId &&
        pending.ReviewedPrimaryAddress is { } reviewedAddress &&
        pending.ReviewedProviderKind is { } reviewedKind &&
        string.Equals(review.ReviewedPrimaryAddress, reviewedAddress,
            StringComparison.Ordinal) &&
        review.ReviewedProviderKind == reviewedKind &&
        string.Equals(review.ReviewedPrimaryAddress, account.EmailAddress,
            StringComparison.OrdinalIgnoreCase) &&
        review.ReviewedProviderKind is { } providerKind &&
        pending.CredentialWitness == PendingRemovalCredentialWitness.FromAccount(account) &&
        AccountConfigurationStore.ToAccountProfile(account).ProviderKind == providerKind;
}

/// <summary>
/// The archive has no configured credential to retire. Its absent-profile
/// reservation, SQL intent, private-decision receipt, photo hold and SQL PIM
/// receipt are prerequisites; cached-photo prune and final mail deletion remain held.
/// </summary>
public sealed record LocalArchiveRemovalPreparationReceipt(
    string AccountId,
    Guid OperationId,
    string LocalGeneration,
    LocalArchiveRemovalReservation ConfigurationReservation,
    AccountRemovalSqlStage SqlStage,
    ContactMergeRemovalReceipt PrivateDecisionReceipt,
    ContactProviderPhotoCleanupPreparationReceipt Photo,
    AccountRemovalSqlPersonalInformationReceipt PersonalInformation,
    string HeldStage);

public sealed partial class AccountSetupService
{
    /// <summary>
    /// Reconstruct the original archive review from its retained reservation
    /// after restart. A different operation ID or changed SQL generation remains
    /// held by the ordinary preparation checks. Current calls hold before reading
    /// the reservation until private-decision custody is available.
    /// </summary>
    public async Task<LocalArchiveRemovalPreparationReceipt> ResumeLocalArchiveRemovalPreparationAsync(
        string accountId, Guid operationId, CancellationToken cancellationToken)
    {
        if (operationId == Guid.Empty)
            throw new ArgumentException("An exact archive-removal operation is required.", nameof(operationId));
        if (string.IsNullOrWhiteSpace(accountId) || accountId.Length > 4096 ||
            accountId.Trim() != accountId || accountId.Any(char.IsControl))
            throw new ArgumentException("A bounded archive account ID is required.", nameof(accountId));
        RequireArchivePrivateDecisionPreparationCapability(cancellationToken);
        var reservation = await configurationStore.ObserveLocalArchiveRemovalReservationAsync(
            accountId, cancellationToken);
        if (reservation is null || reservation.OperationId != operationId)
            throw new InvalidOperationException("The exact archive-removal reservation is unavailable.");
        var review = new AccountRemovalReviewToken(reservation.AccountId, true,
            reservation.AccountIncarnationId, null, reservation.LocalGeneration,
            reservation.ProviderKind, reservation.PrimaryAddress);
        return await PrepareLocalArchiveRemovalOperationAsync(
            new AccountRemovalRequest(accountId, KeepLocalMail: false, ReviewToken: review),
            operationId, cancellationToken);
    }

    /// <summary>
    /// Prepare a reviewed local archive through exact, durable cleanup
    /// prerequisites. Each checkpoint is independently recoverable under the
    /// same operation ID; no returned receipt claims photo or mail deletion.
    /// Current calls hold before reservation or SQL admission until private-decision
    /// custody is available.
    /// </summary>
    public async Task<LocalArchiveRemovalPreparationReceipt> PrepareLocalArchiveRemovalOperationAsync(
        AccountRemovalRequest request, Guid operationId, CancellationToken cancellationToken)
    {
        var (sqlIntentStore, removalStore, decisionStore) =
            RequireRemovalPreparationCapabilities(request, operationId);
        if (request.KeepLocalMail || request.ReviewToken?.IsLocalArchive != true ||
            request.ReviewToken.AccountId != request.AccountId ||
            request.ReviewToken.ConfigurationWriterGeneration is not null ||
            request.ReviewToken.ReviewedProviderKind is null ||
            string.IsNullOrWhiteSpace(request.ReviewToken.ReviewedPrimaryAddress))
            throw new ArgumentException("An exact reviewed local-archive deletion is required.", nameof(request));
        RequireArchivePrivateDecisionPreparationCapability(cancellationToken);
        if (contactProviderPhotoService is not IOperationBoundContactPhotoCleanupService photoService ||
            !photoService.SupportsOperationBoundPreparation)
            throw new NotSupportedException("Operation-bound contact-photo cleanup is unavailable in this build.");

        await using var owner = await configurationStore.AcquireAccountSyncLeaseAsync(
            request.AccountId, cancellationToken);
        if (await configurationStore.ObservePendingRemovalConfigurationAsync(
                request.AccountId, owner, cancellationToken) is not null)
            throw new InvalidOperationException("A configured profile now owns this account ID.");
        var review = request.ReviewToken!;
        var existingIntent = await sqlIntentStore.ObserveAccountRemovalSqlIntentAsync(
            request.AccountId, cancellationToken);
        var existingReservation = await configurationStore.ObserveLocalArchiveRemovalReservationAsync(
            request.AccountId, cancellationToken);
        if (existingReservation is not null &&
            (existingReservation.AccountId != request.AccountId ||
             existingReservation.OperationId != operationId ||
             existingReservation.LocalGeneration != review.LocalAccountGeneration ||
             existingReservation.AccountIncarnationId != review.AccountIncarnationId ||
             existingReservation.ProviderKind != review.ReviewedProviderKind ||
             !string.Equals(existingReservation.PrimaryAddress, review.ReviewedPrimaryAddress,
                 StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The reviewed archive does not match its retained configuration reservation.");
        if (existingIntent is not null &&
            (existingReservation is null ||
             existingIntent.OperationId != operationId ||
             existingIntent.LocalGeneration != existingReservation.LocalGeneration ||
             existingIntent.Mode != AccountRemovalSqlMode.DeleteLocalData ||
             existingIntent.IsSealed ||
             existingIntent.Stage is not (AccountRemovalSqlStage.Begun or AccountRemovalSqlStage.MutationAdmitted)))
            throw new InvalidOperationException("Another or later SQL removal stage owns this archive.");

        LocalArchiveRemovalReservation requestedReservation;
        if (existingIntent is null)
        {
            // Normal observation intentionally hides an account with an active
            // removal intent. Use it only before SQL Begin. Existing-intent
            // retries use the retained reservation and SQL's transaction-local
            // reviewed-identity check below.
            var local = await removalStore.ObserveAccountRemovalAsync(
                request.AccountId, cancellationToken);
            if (!MatchesRemovalReview(request, null, local))
                throw new InvalidOperationException("The local archive changed since its removal review.");
            if (localMailStore is IImapMoveSeparationStore imapIntentStore &&
                await imapIntentStore.HasRetainedImapDestinationScanIntentAsync(
                    request.AccountId, cancellationToken))
                throw new InvalidOperationException("A retained IMAP move record holds archive removal before admission.");
            var reviewed = local!.Account;
            requestedReservation = existingReservation ?? new LocalArchiveRemovalReservation(
                request.AccountId, operationId, local.LocalGeneration,
                reviewed.AccountIncarnationId, reviewed.ProviderKind,
                reviewed.PrimaryAddress, DateTimeOffset.UtcNow);
        }
        else
        {
            requestedReservation = existingReservation!;
        }
        // Fail before a new reservation if this private store cannot be read.
        await decisionStore.ListAsync(cancellationToken);
        var reservation = await configurationStore.BeginLocalArchiveRemovalReservationAsync(
            requestedReservation, owner, cancellationToken);
        var begun = await sqlIntentStore.BeginAccountRemovalSqlIntentAsync(
            new AccountRemovalSqlIntentStart(request.AccountId, operationId,
                reservation.LocalGeneration, AccountRemovalSqlMode.DeleteLocalData,
                new AccountRemovalSqlReviewedIdentity(reservation.PrimaryAddress,
                    reservation.AccountIncarnationId, reservation.ProviderKind)), cancellationToken);
        if (begun.AccountId != request.AccountId || begun.OperationId != operationId ||
            begun.LocalGeneration != reservation.LocalGeneration ||
            begun.Mode != AccountRemovalSqlMode.DeleteLocalData || begun.IsSealed)
            throw new InvalidOperationException("The archive's SQL removal admission could not be confirmed.");
        var advanced = await sqlIntentStore.AdvanceAccountRemovalSqlIntentAsync(
            request.AccountId, operationId, reservation.LocalGeneration, cancellationToken);
        if (advanced.Stage != AccountRemovalSqlStage.MutationAdmitted || advanced.IsSealed ||
            advanced.OperationId != operationId ||
            advanced.LocalGeneration != reservation.LocalGeneration)
            throw new InvalidOperationException("The archive's SQL removal checkpoint could not be confirmed.");

        var decisions = await decisionStore.RemoveSourceAccountForOperationAsync(
            request.AccountId, operationId, reservation.LocalGeneration, cancellationToken);
        if (decisions.AccountId != request.AccountId || decisions.OperationId != operationId ||
            decisions.LocalGeneration != reservation.LocalGeneration)
            throw new InvalidOperationException("The archive's private-decision receipt could not be confirmed.");
        var photo = await photoService.PrepareAccountPhotoCleanupForOperationAsync(
            request.AccountId, operationId, reservation.LocalGeneration, cancellationToken);
        if (photo.AccountId != request.AccountId || photo.OperationId != operationId ||
            photo.LocalGeneration != reservation.LocalGeneration ||
            photo.HeldStage != ContactProviderPhotoCleanupHold.SqlPointerAndOperationBoundPhotoPruneRequired)
            throw new InvalidOperationException("The archive's operation-bound photo hold could not be confirmed.");
        var personalInformation = await sqlIntentStore.DeleteAccountPersonalInformationForIntentAsync(
            request.AccountId, operationId, reservation.LocalGeneration, cancellationToken);
        if (personalInformation.AccountId != request.AccountId ||
            personalInformation.OperationId != operationId ||
            personalInformation.LocalGeneration != reservation.LocalGeneration ||
            personalInformation.DeletedContactCount < 0 ||
            personalInformation.DeletedCalendarEventCount < 0 ||
            personalInformation.CompletedAtUtc.Offset != TimeSpan.Zero)
            throw new InvalidOperationException("The archive's SQL personal-information receipt could not be confirmed.");
        return new LocalArchiveRemovalPreparationReceipt(request.AccountId, operationId,
            reservation.LocalGeneration, reservation, advanced.Stage, decisions, photo,
            personalInformation, "OperationBoundPhotoPruneAndLocalDeleteRequired");
    }

    private static void RequireArchivePrivateDecisionPreparationCapability(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // The private decision store cannot yet establish original account and
        // encryption-key custody. Hold both first admission and exact retries
        // before reservation, SQL intent, or local account state can change.
        throw new NotSupportedException(
            "Local archive removal preparation is held before reservation and SQL admission until private decision custody is available.");
    }
}
