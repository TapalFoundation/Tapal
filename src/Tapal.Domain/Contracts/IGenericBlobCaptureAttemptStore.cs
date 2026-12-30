namespace Tapal.Core.Contracts;

/// <summary>
/// Optional unselected one-shot admission/observation, separate from blob saves.
/// No stream is accepted or consumed. Implementations may initialize their normal
/// store before access. Old captures cannot be enrolled, retried or renewed.
/// </summary>
public interface IGenericBlobCaptureAttemptStore
{
    Task<GenericBlobCaptureClaimResult> ClaimGenericBlobCaptureAttemptAsync(
        GenericBlobPublicationIdentity identity, CancellationToken cancellationToken);

    Task<GenericBlobCaptureAttemptObservation> ObserveGenericBlobCaptureAttemptAsync(
        string accountId, string operationId, CancellationToken cancellationToken);
}
