using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store;

// These data describe actual observations. They do not authorize replay, a new
// provider request, initialization, or a terminal write on another claim.
public enum ClaimedProviderObservation
{
    Unconfirmed, Acknowledged, RecoveredApplied, Rejected, LocalNoAction, MoveResponse
}

public sealed record ClaimedProviderCompletionResult(
    bool ClaimSnapshotCommitted, bool HadClaim, string? OperationId, ClaimedProviderObservation ProviderObservation,
    ClaimedProviderMoveObservation? MoveResponse, bool TerminalCommitted, string? TerminalDisposition,
    Exception? FirstFailure, Exception? RetirementFailure, bool BodyFailed,
    ClaimedGraphTrackedSendSummary? GraphTrackedSend = null);

public sealed record ClaimedProviderMoveObservation(RemoteMessageLocation? Destination,
    uint SourceUidValidity, uint? DestinationUidValidity, bool DestinationWasPresent, bool DestinationWithinBound);

public interface IClaimedProviderCompletionStore
{
    bool RequiresOwnedClaimedCompletion { get; }
    ClaimedProviderCompletionOperation StartNextClaimedReplay(
        string accountId, string leaseOwner, OperationReplayLeaseOptions options,
        IRetainedQueueCreationIdentityIssuer accountIssuer, object accountOwner,
        Func<ClaimedProviderCompletionContext, CancellationToken, Task> body,
        CancellationToken cancellationToken);
    ClaimedProviderCompletionOperation StartExactFutureRuleReplay(string accountId,string leaseOwner,
        OperationReplayLeaseOptions options,IRetainedQueueCreationIdentityIssuer accountIssuer,object accountOwner,
        IRetainedMailRuleDocumentAdmission document,string executionId,
        Func<ClaimedProviderCompletionContext,CancellationToken,Task> body,CancellationToken token) =>
        throw new InvalidOperationException("Original future replay ownership is unavailable.");
    bool OwnsClaimedCompletionOperation(ClaimedProviderCompletionOperation operation);
    // Optional notification capacity/custody only. These operands cannot
    // admit a mail effect or issue evidence from a caller-shaped value.
    OriginalSubscriptionCompletionNotificationBinding? TryBindOriginalSubscriptionCompletionNotifications(
        object actualNotificationOwner) => null;
    OriginalSubscriptionCompletionCoverage? TryReserveOriginalSubscriptionCompletionCoverage(
        CleaningOperationBatchActiveIntent proposed, object actualNotificationOwner) => null;
    OriginalSubscriptionCompletionInvocation? CreateOriginalSubscriptionCompletionInvocation(
        object actualNotificationOwner, IReadOnlyList<OriginalSubscriptionCompletionCoverage?> scopes) => null;
    Task<OriginalMailingListFrozenActionBatch> ReserveOriginalSubscriptionCompletionBatchAsync(
        CleaningOperationBatchActiveIntent proposed, OriginalSubscriptionCompletionCoverage coverage,
        CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Original completion evidence reservation is unavailable.");
}

public interface IClaimedProviderCompletionLifetime
{
    // Close-only: synchronous DI disposal cannot stand in for this actual join.
    Task CloseClaimedProviderCompletionsAsync();
}

public abstract class ClaimedProviderCompletionOperation
{
    public abstract Task ProducerSettlement { get; }
    public abstract Task<ClaimedProviderCompletionResult> TakeResultAsync();
    public abstract Task CloseAsync();
}

public abstract class ClaimedProviderCompletionContext
{
    public virtual ClaimedGraphTrackedSendPhase RetainGraphTrackedSendPhase() =>
        throw new InvalidOperationException("This claim has no original tracked-send phase owner.");
    public virtual ClaimedGraphTrackedSendPhase? RetainedGraphTrackedSendPhase => null;
    public abstract ILocalMailStore Store { get; }
    public abstract QueuedMailOperation Claim { get; }
    public abstract string LeaseOwner { get; }
    public abstract bool TerminalCommitted { get; }
    public abstract void RecordFirstFailure(Exception error);
    public abstract void RecordProviderObservation(ClaimedProviderObservation observation);
    public virtual void RequireOriginalSubscriptionReadSource(RemoteMessageLocation source) =>
        throw new InvalidOperationException("Original subscription Read source ownership is unavailable.");
    public virtual void RecordOriginalSubscriptionReadObservation(MailSubscriptionReadProviderObservation observation,RemoteMessageLocation source) =>
        throw new InvalidOperationException("Original subscription Read observation ownership is unavailable.");
    public virtual Task VerifyRequiredSubscriptionReadBeforeMoveAsync(
        Func<RemoteMessageLocation, CancellationToken, Task<bool>> observe, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Original subscription Read prerequisite ownership is unavailable.");
    public virtual int? TakeRequiredSubscriptionReadResponseLimit(MailProviderKind provider, string providerMessageId,
        RemoteMessageLocation? exactLocation = null) => null;
    public virtual void AdmitRequiredSubscriptionReadJson(ReadOnlyMemory<byte> responseBytes) =>
        throw new InvalidOperationException("Original subscription state response working is unavailable.");
    public virtual void RequireKnownSubscriptionReadBeforeMove() =>
        throw new InvalidOperationException("Original subscription Read prerequisite is unconfirmed.");
    public virtual Task<ProviderOperationStateMatch> ObserveSubscriptionMoveRecoveryStateAsync(
        Func<CancellationToken, Task<ProviderOperationStateMatch>> observe, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Original subscription Move recovery ownership is unavailable.");
    public abstract void RecordProviderMoveResponse(RemoteMessageLocation? destination, uint sourceUidValidity, uint? destinationUidValidity);
    public abstract void RecordProviderMoveNotStarted();
    public abstract void RecordMoveIntentCommitted(RemoteMessageLocation source, string destination);
    public abstract Task RunOwnedProviderAsync(Func<CancellationToken, Task> body, CancellationToken cancellationToken);
    public abstract Task<bool> RenewAsync(DateTimeOffset renewedAt, DateTimeOffset expiresAt);
    public abstract Task<bool> CompleteAsync(DateTimeOffset at);
    public abstract Task<bool> FailAsync(string reason, DateTimeOffset at);
    public abstract Task<bool> HoldAsync(string reason, DateTimeOffset at);
    public abstract Task<bool> ConflictAsync(string reason, DateTimeOffset at);
    public abstract Task<bool> CompleteMoveAsync(RemoteMessageLocation destination, DateTimeOffset at);
    public abstract Task<bool> AbortMoveAsync(RemoteMessageLocation source, string destination, string reason, DateTimeOffset at);
}

// Data-only account exclusion. This surface cannot claim, authenticate, send,
// renew or complete a provider operation.
public enum TrackedSendHistoryRemovalOutcome { Removed, Changed, Busy }
public sealed record TrackedSendHistoryRemovalResult(
    TrackedSendHistoryRemovalOutcome Outcome, bool DocumentRemovalKnown,
    Exception? FirstFailure, Exception? RetirementFailure);
public interface ITrackedSendHistoryRemovalStore
{
    TrackedSendHistoryRemovalOperation? TryStartTrackedSendHistoryRemoval(
        TrackedSendIntent original,
        Func<TrackedSendHistoryRemovalContext, CancellationToken, Task<bool>> inactiveOriginBody,
        CancellationToken cancellationToken);
}
public abstract class TrackedSendHistoryRemovalOperation
{
    public abstract Task ProducerSettlement { get; }
    public abstract Task<TrackedSendHistoryRemovalResult> TakeResultAsync();
    public abstract Task CloseAsync();
}
public abstract class TrackedSendHistoryRemovalContext
{
    private protected TrackedSendHistoryRemovalContext() { }
    public abstract Task<bool> RemoveHistoryAsync(object originalDocumentObservation,
        Func<Task<bool>> originalCurrent, CancellationToken cancellationToken);
}
