using System.Text.Json;
using Tapal.Data.Store;

namespace Tapal.App.Services;

/// <summary>
/// Configuration-only discovery. Even when a pending record retains its
/// reviewed address and kind, SQL and external cleanup evidence remain separate.
/// </summary>
public enum ConfiguredRemovalIdentityDiscoveryState
{
    AbsentUnproven,
    PendingIdentityPartial,
    HeldForReview
}

public sealed record ConfiguredRemovalIdentityDiscoveryObservation(
    ConfiguredRemovalIdentityDiscoveryState State,
    string AccountId,
    PendingAccountRemovalStart? PendingStart = null,
    string? RemovalWriterGeneration = null);

public sealed partial class AccountConfigurationStore
{
    /// <summary>
    /// Discover a partial pending identity for one configured account under its
    /// retained writer. Only an authenticated current document can yield a
    /// candidate. Absence never proves that a new operation may start; terminal
    /// receipts, plaintext, legacy and unsupported documents remain held.
    /// </summary>
    public Task<ConfiguredRemovalIdentityDiscoveryObservation>
        ObservePendingRemovalIdentityForAccountAsync(
            string accountId, ProviderAccountWriterLease owner,
            CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ObservePendingRemovalIdentityForAccountAsyncProfileDocumentCore1(accountId, owner, cancellationToken), cancellationToken);

    private async Task<ConfiguredRemovalIdentityDiscoveryObservation>
        ObservePendingRemovalIdentityForAccountAsyncProfileDocumentCore1(
            string accountId, ProviderAccountWriterLease owner,
            CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (!IsBoundedArchiveAccountId(accountId))
            throw new ArgumentException("A bounded account ID is required.", nameof(accountId));

        ConfiguredRemovalIdentityDiscoveryObservation Result(
            ConfiguredRemovalIdentityDiscoveryState state,
            PendingAccountRemovalStart? start = null,
            string? removalWriterGeneration = null) =>
            new(state, accountId, start, removalWriterGeneration);

        using var operation = owner.RetainOperation(Writer, accountId);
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
                    payload = await accountArrayDocumentOwner
                        .ReadForAuthenticatedRecoveryObservationAsync(cancellationToken);
                    reservations = await archiveRemovalReservationStore.LoadAsync(
                        AppJsonSerializer.TypeInfo<LocalArchiveRemovalReservationDocument>(JsonOptions),
                        ArchiveReservationDocumentIsValid,
                        static (_, _) => Task.CompletedTask,
                        cancellationToken, MaxArchiveReservationFileBytes,
                        rawJsonValidator: json =>
                            RequireUniqueArchiveReservationMembers(json, cancellationToken));
                }
                catch (Exception exception) when (exception is InvalidDataException or JsonException)
                {
                    return Result(ConfiguredRemovalIdentityDiscoveryState.HeldForReview);
                }

                if (reservations?.Reservations.Any(reservation =>
                        reservation.AccountId == accountId) == true)
                    return Result(ConfiguredRemovalIdentityDiscoveryState.HeldForReview);
                if (payload is null)
                    return Result(ConfiguredRemovalIdentityDiscoveryState.AbsentUnproven);
                var document = payload.Document;
                // A terminal configuration receipt is immutable but its completion
                // digest is not verified here. Historical receipts may also lack
                // the principals needed to reconstruct the original reviewed start.
                if (document.TerminalRemovalReceipts.Any(receipt =>
                        string.Equals(receipt.AccountId, accountId, StringComparison.Ordinal)))
                    return Result(ConfiguredRemovalIdentityDiscoveryState.HeldForReview);

                var account = document.Accounts.FirstOrDefault(candidate =>
                    string.Equals(candidate.AccountId, accountId, StringComparison.Ordinal));
                if (account is null || account.PendingRemoval is not { } pending)
                    return Result(ConfiguredRemovalIdentityDiscoveryState.HeldForReview);
                if (reservations?.Reservations.Any(reservation =>
                        reservation.OperationId == pending.OperationId) == true ||
                    pending.CredentialWitness is not { } witness ||
                    pending.ReviewedPrimaryAddress is not { } reviewedAddress ||
                    pending.ReviewedProviderKind is not { } reviewedKind ||
                    !PendingRemovalIsValid(account) ||
                    RecognizedRemovalProfileKind(account.ProviderProfileId) is null)
                    return Result(ConfiguredRemovalIdentityDiscoveryState.HeldForReview);

                var start = new PendingAccountRemovalStart(accountId, pending.OperationId,
                    pending.LocalGeneration, pending.Mode, pending.ReviewedWriterGeneration,
                    pending.AccountIncarnationId, pending.MicrosoftPrincipal,
                    pending.GooglePrincipal, witness, reviewedAddress, reviewedKind);
                return Result(ConfiguredRemovalIdentityDiscoveryState.PendingIdentityPartial,
                    start, pending.RemovalWriterGeneration);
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
}
