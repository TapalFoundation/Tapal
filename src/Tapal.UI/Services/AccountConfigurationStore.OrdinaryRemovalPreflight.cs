using System.Security.Cryptography;
using System.Text.Json;

namespace Tapal.App.Services;

// An ordinary preview or direct removal request can only report a hold today.
// This observation never grants permission to start or resume a removal.
internal enum OrdinaryRemovalPreflightState
{
    NoKnownConfigurationOperation,
    PendingOperation,
    HeldForReview
}

internal sealed record OrdinaryRemovalPreflightObservation(
    OrdinaryRemovalPreflightState State,
    StoredImapSmtpAccount? Account);

public sealed partial class AccountConfigurationStore
{
    /// <summary>
    /// Read current authenticated configuration and retained archive reservations
    /// without a configuration publication, legacy promotion, SQL initialization,
    /// or a newly created file lock. Atomic file replacement can race these
    /// independent reads; every possible result still holds ordinary removal.
    /// A SQL-only intent is deliberately unproven here.
    /// </summary>
    internal Task<OrdinaryRemovalPreflightObservation>
        ObserveOrdinaryRemovalPreflightAsync(string accountId, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ObserveOrdinaryRemovalPreflightAsyncProfileDocumentCore1(accountId, cancellationToken), cancellationToken);

    private async Task<OrdinaryRemovalPreflightObservation>
        ObserveOrdinaryRemovalPreflightAsyncProfileDocumentCore1(string accountId, CancellationToken cancellationToken)
    {
        if (!IsBoundedArchiveAccountId(accountId))
            throw new ArgumentException("A bounded account ID is required.", nameof(accountId));
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var payload = await accountArrayDocumentOwner
                .ReadForAuthenticatedRecoveryObservationAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var account = payload?.Document.Accounts.FirstOrDefault(candidate =>
                string.Equals(candidate.AccountId, accountId, StringComparison.Ordinal));
            // A confirmed pending configured operation must not be masked by
            // a separate unavailable or malformed archive-reservation document.
            // This observation grants no mutation authority in either case.
            if (account?.PendingRemoval is not null)
                return new(OrdinaryRemovalPreflightState.PendingOperation, account);

            var reservations = await archiveRemovalReservationStore.LoadAsync(
                AppJsonSerializer.TypeInfo<LocalArchiveRemovalReservationDocument>(JsonOptions),
                ArchiveReservationDocumentIsValid,
                static (_, _) => Task.CompletedTask,
                cancellationToken, MaxArchiveReservationFileBytes,
                rawJsonValidator: json =>
                    RequireUniqueArchiveReservationMembers(json, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            if (reservations?.Reservations.Any(reservation =>
                    string.Equals(reservation.AccountId, accountId, StringComparison.Ordinal)) == true)
                return new(OrdinaryRemovalPreflightState.PendingOperation, account);
            if (payload?.Document.TerminalRemovalReceipts.Any(receipt =>
                    string.Equals(receipt.AccountId, accountId, StringComparison.Ordinal)) == true)
                return new(OrdinaryRemovalPreflightState.HeldForReview, account);
            return new(OrdinaryRemovalPreflightState.NoKnownConfigurationOperation, account);
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or
            CryptographicException or IOException or UnauthorizedAccessException or
            InvalidOperationException or NotSupportedException or TimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(OrdinaryRemovalPreflightState.HeldForReview, null);
        }
    }
}
