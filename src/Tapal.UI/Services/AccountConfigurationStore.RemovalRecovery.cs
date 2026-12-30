using System.Text.Json;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

/// <summary>
/// Configuration-side observations only. None of these states proves that SQL,
/// private data, photos, credentials, or provider work has completed.
/// </summary>
public enum AccountRemovalConfigurationRecoveryState
{
    AbsentUnproven,
    PendingConfigured,
    RetainedTerminalReceiptUnverified,
    HeldForReview
}

public sealed record AccountRemovalConfigurationObservation(
    AccountRemovalConfigurationRecoveryState State,
    string AccountId,
    Guid OperationId);

public sealed partial class AccountConfigurationStore
{
    /// <summary>
    /// Read an exact configured-removal candidate without promoting a legacy
    /// account array or treating a missing row as successful deletion. The
    /// retained account writer is the outer lifecycle lock. This diagnostic
    /// does not authorize a terminal mutation or cross-store completion.
    /// </summary>
    public Task<AccountRemovalConfigurationObservation> ObserveConfiguredRemovalRecoveryAsync(
        PendingAccountRemovalStart request, string expectedRemovalWriterGeneration,
        string reviewedPrimaryAddress, MailProviderKind reviewedProviderKind,
        ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ObserveConfiguredRemovalRecoveryAsyncProfileDocumentCore1(request, expectedRemovalWriterGeneration, reviewedPrimaryAddress, reviewedProviderKind, owner, cancellationToken), cancellationToken);

    private async Task<AccountRemovalConfigurationObservation> ObserveConfiguredRemovalRecoveryAsyncProfileDocumentCore1(
        PendingAccountRemovalStart request, string expectedRemovalWriterGeneration,
        string reviewedPrimaryAddress, MailProviderKind reviewedProviderKind,
        ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(owner);
        ValidatePendingRemovalStart(request);
        if (!IsBoundedArchiveAccountId(request.AccountId) ||
            !IsCanonicalNonemptyGuid(expectedRemovalWriterGeneration) ||
            !BoundedCredentialReference(reviewedPrimaryAddress) ||
            !Enum.IsDefined(reviewedProviderKind))
            throw new ArgumentException("An exact bounded configured-removal identity is required.", nameof(request));

        AccountRemovalConfigurationObservation Result(AccountRemovalConfigurationRecoveryState state) =>
            new(state, request.AccountId, request.OperationId);

        using var operation = owner.RetainOperation(Writer, request.AccountId);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                AccountConfigurationPayload? payload;
                LocalArchiveRemovalReservationDocument? reservations;
                try
                {
                    // Recovery may classify a reviewed pending identity only from
                    // an authenticated current document, without migration.
                    payload = await accountArrayDocumentOwner
                        .ReadForAuthenticatedRecoveryObservationAsync(cancellationToken);
                    // The reservation read also retains a no-op migration callback.
                    reservations = await archiveRemovalReservationStore.LoadAsync(
                        AppJsonSerializer.TypeInfo<LocalArchiveRemovalReservationDocument>(JsonOptions),
                        ArchiveReservationDocumentIsValid,
                        static (_, _) => Task.CompletedTask,
                        cancellationToken, MaxArchiveReservationFileBytes,
                        rawJsonValidator: json => RequireUniqueArchiveReservationMembers(json, cancellationToken));
                }
                catch (Exception exception) when (exception is InvalidDataException or JsonException)
                {
                    return Result(AccountRemovalConfigurationRecoveryState.HeldForReview);
                }

                if (reservations?.Reservations.Any(reservation =>
                        reservation.AccountId == request.AccountId ||
                        reservation.OperationId == request.OperationId) == true)
                    return Result(AccountRemovalConfigurationRecoveryState.HeldForReview);

                // The old pending shape has no immutable reviewed SQL identity.
                // A caller cannot replace those missing fields with today's row.
                if (request.ExpectedReviewedPrimaryAddress is null ||
                    request.ExpectedReviewedProviderKind is null ||
                    !string.Equals(request.ExpectedReviewedPrimaryAddress,
                        reviewedPrimaryAddress, StringComparison.Ordinal) ||
                    request.ExpectedReviewedProviderKind != reviewedProviderKind)
                    return Result(AccountRemovalConfigurationRecoveryState.HeldForReview);

                if (payload is null)
                    return Result(AccountRemovalConfigurationRecoveryState.AbsentUnproven);
                var document = payload.Document;
                // A newer document-level field may change the meaning of a
                // pending or completed operation even though ordinary writers can
                // preserve it. Do not classify it as a recoverable admission.
                if (document.ExtensionData is { Count: > 0 })
                    return Result(AccountRemovalConfigurationRecoveryState.HeldForReview);

                var account = document.Accounts.FirstOrDefault(candidate =>
                    string.Equals(candidate.AccountId, request.AccountId, StringComparison.Ordinal));
                var receipt = document.TerminalRemovalReceipts.FirstOrDefault(candidate =>
                    string.Equals(candidate.AccountId, request.AccountId, StringComparison.Ordinal));
                if (document.TerminalRemovalReceipts.Any(candidate =>
                        candidate.OperationId == request.OperationId &&
                        candidate.AccountId != request.AccountId) ||
                    document.Accounts.Any(candidate =>
                        candidate.PendingRemoval?.OperationId == request.OperationId &&
                        candidate.AccountId != request.AccountId) ||
                    (account is not null && receipt is not null))
                    return Result(AccountRemovalConfigurationRecoveryState.HeldForReview);

                if (account is not null)
                {
                    if (account.ExtensionData is { Count: > 0 } ||
                        account.PendingRemoval is not { } pending ||
                        !PendingMatchesStart(pending, request) ||
                        pending.RemovalWriterGeneration != expectedRemovalWriterGeneration ||
                        !PendingRemovalIsValid(account) ||
                        RecognizedRemovalProfileKind(account.ProviderProfileId) != reviewedProviderKind ||
                        !string.Equals(account.EmailAddress, reviewedPrimaryAddress,
                            StringComparison.OrdinalIgnoreCase))
                        return Result(AccountRemovalConfigurationRecoveryState.HeldForReview);
                    return Result(AccountRemovalConfigurationRecoveryState.PendingConfigured);
                }

                if (receipt is null)
                    return Result(AccountRemovalConfigurationRecoveryState.AbsentUnproven);
                // The v2 receipt is only a retained configuration witness. Older
                // shapes lack explicit reviewed kind or principal snapshots and
                // remain held. Even exact matches do not verify the evidence digest.
                if (receipt.ExtensionData is { Count: > 0 } ||
                    receipt.ReviewedProviderKind != reviewedProviderKind ||
                    receipt.PrincipalSnapshot is not { } principals ||
                    principals.MicrosoftPrincipal != request.ExpectedMicrosoftPrincipal ||
                    principals.GooglePrincipal != request.ExpectedGooglePrincipal ||
                    receipt.OperationId != request.OperationId ||
                    receipt.LocalGeneration != request.ExpectedLocalGeneration ||
                    receipt.Mode != request.Mode ||
                    receipt.AccountIncarnationId != request.ExpectedAccountIncarnationId ||
                    receipt.ReviewedProviderProfileId != request.ExpectedCredentialWitness!.ProviderProfileId ||
                    RecognizedRemovalProfileKind(receipt.ReviewedProviderProfileId) != reviewedProviderKind ||
                    !string.Equals(receipt.ReviewedPrimaryAddress, reviewedPrimaryAddress,
                        StringComparison.OrdinalIgnoreCase) ||
                    receipt.ReviewedWriterGeneration != request.ExpectedWriterGeneration ||
                    receipt.RemovalWriterGeneration != expectedRemovalWriterGeneration ||
                    receipt.CredentialWitness != request.ExpectedCredentialWitness)
                    return Result(AccountRemovalConfigurationRecoveryState.HeldForReview);
                return Result(AccountRemovalConfigurationRecoveryState.RetainedTerminalReceiptUnverified);
            }
            catch (Exception documentBodyFailure)
            {
                processLock.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    // Recovery recognizes only profile IDs whose configured kind is modeled
    // today. Unknown or future IDs must not inherit ToAccountProfile's ordinary
    // display fallback to IMAP/SMTP as evidence for a reviewed SQL identity.
    private static MailProviderKind? RecognizedRemovalProfileKind(string profileId) => profileId switch
    {
        "gmail" => MailProviderKind.Gmail,
        "microsoft-graph" or "godaddy-microsoft-365" => MailProviderKind.MicrosoftGraph,
        "imap-smtp" or "custom-imap-smtp" or "icloud" or "yahoo" or "fastmail" or
        "zoho" or "godaddy-professional" or "gmail-imap" or "outlook-imap" =>
            MailProviderKind.ImapSmtp,
        _ => null
    };
}
