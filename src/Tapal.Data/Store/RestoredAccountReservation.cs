using Tapal.Core.Domain;

namespace Tapal.Data.Store;

/// <summary>Local-only, non-releasing prerequisite for a held restored account.</summary>
/// <remarks>
/// The caller must supply the exact disabled account and captured configuration
/// generation under the store's canonical account writer. This contract does not
/// read configuration, verify a provider, or authorize clearing a connection hold.
/// </remarks>
public sealed record RestoredAccountReservationRequest(
    string OperationId, string WriterGeneration, MailAccount Account);

public sealed record RestoredAccountReservationReceipt(
    RestoredAccountReservationRequest Request, string ReservationToken, DateTimeOffset ReservedAt);

/// <summary>A point-in-time local observation, never a reusable release capability.</summary>
public sealed record RestoredAccountReservationObservation(
    RestoredAccountReservationReceipt Receipt, bool AccountMatches, bool HasLocalOrHistoricalData);

public enum RestoredAccountReservationOutcome { Reserved, Existing, Conflict, NotEligible }

public sealed record RestoredAccountReservationResult(
    RestoredAccountReservationOutcome Outcome, RestoredAccountReservationObservation? Observation = null);

/// <summary>
/// No release or delete operation is provided. Reserved account identity and all
/// same-account queue mutations stay fenced until a separate reviewed protocol exists.
/// </summary>
public interface IRestoredAccountReservationStore
{
    Task<RestoredAccountReservationResult> ReserveRestoredAccountAsync(
        ProviderAccountWriterLease owner, RestoredAccountReservationRequest request,
        CancellationToken cancellationToken);

    Task<RestoredAccountReservationObservation?> ObserveRestoredAccountReservationAsync(
        string accountId, CancellationToken cancellationToken);
}
