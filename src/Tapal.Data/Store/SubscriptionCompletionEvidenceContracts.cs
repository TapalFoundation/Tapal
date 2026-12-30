// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store;

/// <summary>Actual optional-purpose binding from the original native store.
/// Nominal interface support and default unavailable methods do not participate.
/// It grants no mail/provider permission; closing seals optional evidence only.</summary>
public abstract class OriginalSubscriptionCompletionNotificationBinding
{
    private protected OriginalSubscriptionCompletionNotificationBinding() { }
    public abstract IClaimedProviderCompletionStore Store { get; }
    // One prepaid native array/view owned through this same StateStore binding.
    // Null slots are empty capacity, never missing-positive observations.
    public abstract IReadOnlyList<OriginalSubscriptionCompletionCoverage?> Scopes { get; }
    public abstract Task CloseAsync();
}

/// <summary>Optional notification evidence only. It cannot admit a mail effect,
/// queue transition, provider request, or replay. The original native owner
/// creates the concrete scope and validates its exact source on every use.</summary>
public abstract class OriginalSubscriptionCompletionCoverage
{
    private protected OriginalSubscriptionCompletionCoverage() { }
    public abstract Guid CohortId { get; }
    public abstract Guid BatchId { get; }
    public abstract int PlannedRows { get; }
    public abstract int PlannedLegs { get; }
    public abstract bool MatchesProposed(CleaningOperationBatchActiveIntent proposed);
    public abstract Task SealExpectedSetAsync(CancellationToken cancellationToken);
    // Borrowed original-Close evidence pending delivery, never a fresh source
    // snapshot/permission. The original UI owner requalifies every retry.
    public abstract OriginalSubscriptionProviderFinishedObservation? PendingObservation { get; }
    public abstract ValueTask<OriginalSubscriptionProviderFinishedObservation> ObserveProviderFinishedAsync(
        CancellationToken cancellationToken);
    // Close-only rejection of optional evidence. Known mail/queue results and
    // their original receipts are never deleted, replayed or made successful.
    public abstract Task RejectAsync();
    public override string ToString() => "Original subscription completion coverage; identities omitted.";
}

/// <summary>These are notification-evidence observations, never mail outcomes
/// or full-close permission. NotApplicable includes an actual empty queue set;
/// it is not vacuous evidence that a provider finished.</summary>
public enum OriginalSubscriptionCompletionDisposition
{
    AwaitingOriginalClose, NotApplicable, SourceUnavailable, ProviderFinished
}

/// <summary>Only the original native concrete issuer can construct a returned
/// observation. A caller must still retain the original source/account/actor,
/// policy, notification receipt and delivery settlement.</summary>
public abstract class OriginalSubscriptionProviderFinishedObservation
{
    private protected OriginalSubscriptionProviderFinishedObservation() { }
    public abstract OriginalSubscriptionCompletionCoverage Coverage { get; }
    public abstract OriginalSubscriptionCompletionDisposition Disposition { get; }
    public abstract Guid SourceDatabaseEpoch { get; }
    public abstract Guid AccountIncarnationId { get; }
    public abstract Guid LocalAccountGeneration { get; }
    public abstract int MessageCount { get; }
    public abstract int QueuedLegCount { get; }
    public abstract int ClosedReadLegCount { get; }
    public abstract int ClosedMoveLegCount { get; }
    public override string ToString() => "Original provider completion observation; identities omitted.";
}

/// <summary>One original coordinator/manual/background invocation. This is a
/// bounded view of the notification owner's existing scopes, not another
/// cache, dispatcher, source snapshot or persisted positive marker.</summary>
public abstract class OriginalSubscriptionCompletionInvocation
{
    private protected OriginalSubscriptionCompletionInvocation() { }
    public abstract OriginalSubscriptionAccountReturn<T> StartAccountReturn<T>(
        ProviderAccountWriterLease actualOwner, string accountId,
        Func<OriginalSubscriptionAccountCaptureContext, CancellationToken, Task<T>> originalBody,
        CancellationToken cancellationToken) where T : class;
    // TakeClosedEvidence appends its genuine envelope to THIS invocation once.
    // This transfer joins those same owned nodes; no UI receipt list/array/map.
    public abstract Task AcceptAsync(object actualNotificationOwner, CancellationToken cancellationToken);
    // Settle every untransferred compact observation on all original producer
    // exits. No actor/profile/native admission may be required by this close.
    public abstract Task RejectAsync();
    public override string ToString() => "Original subscription completion invocation; identities omitted.";
}

/// <summary>The exact original account producer, provider operations and
/// account writer retirement stay joined here. A supplied Task or health DTO
/// cannot issue a clean account envelope. No whole task/lease graph is carried
/// into the returned compact account evidence.</summary>
public abstract class OriginalSubscriptionAccountReturn<T> where T : class
{
    private protected OriginalSubscriptionAccountReturn() { }
    public abstract Task<T> TakeResultAsync();
    // A successful take retains the envelope in its original invocation before
    // returning this borrowed handle. Returning it is not acceptance/delivery.
    public abstract OriginalSubscriptionClosedAccountBatch? TakeClosedEvidence();
    public abstract Task RejectAsync();
}

/// <summary>Native-issued purpose context for the SAME existing replay loop.
/// Recording a caught body failure is negative custody, never proof from the
/// health value returned by the original coordinator.</summary>
public abstract class OriginalSubscriptionAccountCaptureContext
{
    private protected OriginalSubscriptionAccountCaptureContext() { }
    public abstract void RecordBodyFailure(Exception error);
    public abstract ClaimedProviderCompletionOperation StartNextClaimedReplay(
        IClaimedProviderCompletionStore actualStore, string accountId, string leaseOwner,
        OperationReplayLeaseOptions options, IRetainedQueueCreationIdentityIssuer accountIssuer,
        object accountOwner, Func<ClaimedProviderCompletionContext, CancellationToken, Task> originalBody,
        CancellationToken cancellationToken);
    // Called only after the existing actual flight Close has returned. The
    // private original issuer does not use live membership or a public result.
    public abstract void ObserveClosedOperation(ClaimedProviderCompletionOperation actualOperation);
    public Exception? ObserveClosedOperationPreservingFailure(ClaimedProviderCompletionOperation actualOperation,
        ClaimedProviderCompletionResult? result,Exception? first)
    {
        try{ObserveClosedOperation(actualOperation);return first;}
        catch(Exception later){return AppendFailure(first??result?.FirstFailure,later);}
    }
    internal static Exception AppendFailure(Exception? first,Exception later)
    {
        if(first is null)return later;
        if(ReferenceEquals(first,later))return first;
        if(first is ProfileMutationRetirementException knownFirst && ReferenceEquals(knownFirst.InnerException,later))return first;
        if(later is ProfileMutationRetirementException knownLater && ReferenceEquals(knownLater.InnerException,first))return later;
        if(later is AggregateException combined && combined.InnerExceptions.Count==2 &&
            ReferenceEquals(combined.InnerExceptions[0],first))return later;
        return new AggregateException(first,later);
    }
}

/// <summary>Opaque compact evidence from a genuinely returned account attempt.
/// Different attempts have different authenticated retirement nonces while
/// their expected-set key remains the same. Never serialize this value.</summary>
public abstract class OriginalSubscriptionClosedAccountBatch
{
    private protected OriginalSubscriptionClosedAccountBatch() { }
    public abstract int ClosedLegCount { get; }
    internal abstract Task AcceptAsync(object actualNotificationOwner, CancellationToken cancellationToken);
    internal abstract Task RejectAsync();
    public override string ToString() => "Original closed account evidence; source values omitted.";
}
