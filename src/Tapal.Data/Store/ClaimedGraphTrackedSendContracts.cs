// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store;

// A returned observation only; it neither replays nor releases original custody.
public sealed record ClaimedGraphTrackedSendSummary(bool CreateEntered, bool RawDraftObserved,
    bool DraftTransferred, bool SendEntered, bool SendAccepted, bool RequiresCustody, Exception? FirstFailure);

public enum GraphTrackedSendPublicationOutcome { Written, RefusedBeforeCriticalPublication }

// An exact original transition request is issued by the already registered
// claim flight. These in-memory references are never serialized or restored.
public sealed class GraphTrackedSendHistoryTransition
{
    internal readonly object OriginalPhase;
    internal readonly object OriginalReceiver;
    internal readonly QueuedMailOperation OriginalClaim;
    internal Task<GraphTrackedSendHistoryReceipt>? ActualOuterTask;
    private object? actualDocumentObservation;
    private Task<GraphTrackedSendPublicationCandidate>? actualInnerTask;
    public GraphTrackedSendTransitionPurpose Purpose { get; }
    public TrackedSendPayloadWitness Payload { get; }
    public TrackedSendIntent Expected { get; }
    public TrackedSendIntent? Proposed { get; }
    public QueuedMailOperation Operation => OriginalClaim;
    public Task<GraphTrackedSendPublicationCandidate>? ActualInnerTask => actualInnerTask;

    internal GraphTrackedSendHistoryTransition(object originalPhase, object originalReceiver,
        QueuedMailOperation originalClaim, TrackedSendPayloadWitness payload,
        GraphTrackedSendTransitionPurpose purpose, TrackedSendIntent expected, TrackedSendIntent? proposed)
    {
        OriginalPhase = originalPhase; OriginalReceiver = originalReceiver; OriginalClaim = originalClaim;
        Payload = payload; Purpose = purpose; Expected = expected; Proposed = proposed;
    }

    internal void RetainDocumentObservation(object observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (actualDocumentObservation is not null) throw Held();
        actualDocumentObservation = observation;
    }

    internal void RetainActualInnerTask(Task<GraphTrackedSendPublicationCandidate> task, object observation)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (!ReferenceEquals(actualDocumentObservation, observation) || actualInnerTask is not null) throw Held();
        actualInnerTask = task;
    }

    internal bool MatchesObservation(object observation) => ReferenceEquals(actualDocumentObservation, observation);
    internal static InvalidOperationException Held() => new("The original tracked-send history transition is held.");
}

// Created only by the original bound Doc24 body after its exact publication or
// a known refusal before a critical publication. It is not a retirement receipt.
public sealed record GraphTrackedSendPublicationCandidate(
    GraphTrackedSendHistoryTransition OriginalTransition,
    GraphTrackedSendPublicationOutcome Outcome,
    TrackedSendIntent? Observed);

// Only the trusted product receiver can mint this after the INNER observed
// operation and all actual required retirement have returned. The donor awaits
// its separately retained OUTER task; this receipt never contains its own task.
public sealed class GraphTrackedSendHistoryReceipt
{
    internal readonly GraphTrackedSendHistoryTransition Transition;
    internal readonly GraphTrackedSendPublicationCandidate Candidate;
    internal readonly object OriginalDocumentObservation;
    internal readonly Task<GraphTrackedSendPublicationCandidate> InnerTask;
    internal readonly ProfileOwnedDatabaseLease? ActualLease;
    internal readonly Task? ActualLeaseRetirement;
    internal readonly IProfileMutationWriter ActualWriter;

    internal GraphTrackedSendHistoryReceipt(GraphTrackedSendHistoryTransition transition,
        GraphTrackedSendPublicationCandidate candidate, object originalObservation,
        Task<GraphTrackedSendPublicationCandidate> actualInnerTask,
        ProfileOwnedDatabaseLease? actualLease, Task? actualLeaseRetirement,
        IProfileMutationWriter actualWriter)
    {
        if (!ReferenceEquals(candidate.OriginalTransition, transition) ||
            !transition.MatchesObservation(originalObservation) ||
            !ReferenceEquals(transition.ActualInnerTask, actualInnerTask) ||
            !actualInnerTask.IsCompletedSuccessfully || !ReferenceEquals(actualInnerTask.Result, candidate) ||
            !actualWriter.Settlement.IsCompleted || actualWriter.RetirementFailures.Count != 0 ||
            (actualLease is not null && actualLeaseRetirement is not { IsCompletedSuccessfully: true }) ||
            (candidate.Outcome == GraphTrackedSendPublicationOutcome.Written &&
                (actualLease is null || actualLeaseRetirement is null)))
            throw GraphTrackedSendHistoryTransition.Held();
        Transition = transition; Candidate = candidate; OriginalDocumentObservation = originalObservation;
        InnerTask = actualInnerTask; ActualLease = actualLease; ActualLeaseRetirement = actualLeaseRetirement;
        ActualWriter = actualWriter;
    }
}

// Installed once by the original selected-profile composition. A nominal
// observer, path, copied DTO or restored record cannot replace this receiver.
public interface IGraphTrackedSendHistoryReceiver
{
    object ActualDocumentOwner { get; }
    Task<TrackedSendIntent?> ReadOriginalAsync(QueuedMailOperation operation,
        TrackedSendPayloadWitness payload, CancellationToken cancellationToken);
    Task<GraphTrackedSendHistoryReceipt> PublishTransitionAsync(
        GraphTrackedSendHistoryTransition transition, Task originalReceiverStart,
        CancellationToken cancellationToken);
    Task<TrackedSendHistoryRemovalReceipt> RemoveTerminalHistoryAsync(
        TrackedSendHistoryRemovalRequest request, Task originalReceiverStart,
        CancellationToken cancellationToken);
}

// One private product memory sink under the existing flight. The two public
// capture shapes share its retention surface without duplicating an engine.
internal interface IClaimedGraphTransportMemory
{
    Task OriginalStart { get; }
    void RecordTransportEntry(object originalRequest);
    void RecordActualHeadersTask(Task actualTask);
    void RecordResponseHeaders(object originalResponse, int statusCode);
    void RecordAdmittedResponseHeaders(object originalResponse, int statusCode);
    void RecordActualBodyTask(Task actualTask);
    void RecordActualResponseStream(object actualStream);
    void RecordBodyFailure(Exception error);
    void RecordEffectiveFailure(Exception error);
    void RecordRetirementFailure(Exception error);
    void RecordParsedResponse(GraphDraftCreateResponse actual);
    void RecordAcceptedResponse(GraphTrackedSendResponse actual);
}

// Retention is callback-free data, not a permission check. Only the actual
// registered flight can construct the private sink/capture before invocation.
public abstract class ClaimedGraphTransportCapture
{
    private readonly IClaimedGraphTransportMemory memory;
    private protected ClaimedGraphTransportCapture(IClaimedGraphTransportMemory memory) => this.memory = memory;
    public Task OriginalStart => memory.OriginalStart;
    public void RecordTransportEntry(object originalRequest) => memory.RecordTransportEntry(originalRequest);
    public void RecordActualHeadersTask(Task actualTask) => memory.RecordActualHeadersTask(actualTask);
    public void RecordResponseHeaders(object originalResponse, int statusCode) => memory.RecordResponseHeaders(originalResponse, statusCode);
    public void RecordAdmittedResponseHeaders(object originalResponse, int statusCode) => memory.RecordAdmittedResponseHeaders(originalResponse, statusCode);
    public void RecordActualBodyTask(Task actualTask) => memory.RecordActualBodyTask(actualTask);
    public void RecordActualResponseStream(object actualStream) => memory.RecordActualResponseStream(actualStream);
    public void RecordBodyFailure(Exception error) => memory.RecordBodyFailure(error);
    public void RecordEffectiveFailure(Exception error) => memory.RecordEffectiveFailure(error);
    public void RecordRetirementFailure(Exception error) => memory.RecordRetirementFailure(error);
}

public sealed class ClaimedGraphDraftCapture : ClaimedGraphTransportCapture
{
    private readonly IClaimedGraphTransportMemory memory;
    internal ClaimedGraphDraftCapture(IClaimedGraphTransportMemory memory) : base(memory) => this.memory = memory;
    public void RecordParsedResponse(GraphDraftCreateResponse actual) => memory.RecordParsedResponse(actual);
}

public sealed class ClaimedGraphSendCapture : ClaimedGraphTransportCapture
{
    private readonly IClaimedGraphTransportMemory memory;
    internal ClaimedGraphSendCapture(IClaimedGraphTransportMemory memory) : base(memory) => this.memory = memory;
    public void RecordAcceptedResponse(GraphTrackedSendResponse actual) => memory.RecordAcceptedResponse(actual);
}

// The implementation is a typed extension of the original CompletionFlight.
// It cannot be created by a caller, restored, or used on an ordinary store.
public abstract class ClaimedGraphTrackedSendPhase
{
    private protected ClaimedGraphTrackedSendPhase() { }
    public abstract TrackedSendPayloadWitness Payload { get; }
    public abstract string OriginalLeaseOwner { get; }
    public abstract Task<TrackedSendIntent?> ReadOriginalAsync(CancellationToken cancellationToken);
    public abstract Task<GraphTrackedSendHistoryReceipt> PublishTransitionAsync(
        TrackedSendIntent expected, TrackedSendIntent? proposed,
        GraphTrackedSendTransitionPurpose purpose, CancellationToken cancellationToken);
    public abstract Task<GraphDraftCreateResponse> RunCreateAsync(
        Func<ClaimedGraphDraftCapture, Task<GraphDraftCreateResponse>> actualProducer);
    public abstract Task<GraphTrackedSendResponse> RunSendAsync(
        Func<ClaimedGraphSendCapture, Task<GraphTrackedSendResponse>> actualProducer);
    public abstract TrackedSendIntent? LastKnownHistory { get; }
    public abstract GraphDraftCreateResponse? ObservedDraft { get; }
    public abstract GraphTrackedSendResponse? ObservedSend { get; }
    public abstract bool CanConfirmCreateNotEntered { get; }
    public abstract bool CanConfirmSendNotEntered { get; }
}

// A potential presentation state, never SQL/exclusion or retirement authority.
public static class TrackedSendHistoryRemovalPolicy
{
    public static bool HasPotential(TrackedSendIntent value) =>
        value.CreationIdentity.ProviderKind == MailProviderKind.MicrosoftGraph &&
        GraphTrackedSendPhaseInput.Valid(value.Graph) &&
        value.Graph is { HoldReason: GraphTrackedSendHoldReason.None } graph &&
        (graph.State == GraphTrackedSendPhaseState.SentObserved && value.WatchState == TrackedSendWatchState.Activated ||
         graph.State == GraphTrackedSendPhaseState.SendAccepted && value.WatchState == TrackedSendWatchState.Stopped ||
         graph.State == GraphTrackedSendPhaseState.Prepared && value.WatchState is
             TrackedSendWatchState.Cancelled or TrackedSendWatchState.Stopped);

    internal static bool MatchesQueue(TrackedSendIntent value, QueuedMailOperation actual) =>
        HasPotential(value) && value.Graph is { } graph && actual.Kind == MessageOperationKind.Send &&
        actual.Id == value.OperationId && actual.AccountId == value.CreationIdentity.AccountId &&
        actual.CreationIdentity == value.CreationIdentity && actual.ReplayLeaseExpiresAt is null &&
        (actual.QueueStatus == "completed" && actual.AttemptCount > 0 &&
             graph.ClaimAttemptCount == actual.AttemptCount && graph.State is
                 GraphTrackedSendPhaseState.SendAccepted or GraphTrackedSendPhaseState.SentObserved ||
         actual.QueueStatus == "cancelled" && actual.AttemptCount == 0 &&
             graph.State == GraphTrackedSendPhaseState.Prepared);
}

// Issued only by the live DATA purpose after its exact SQL proof fully retires.
// The retained UI observation is data, not permission; the bound receiver still
// performs the actual operation and confirms every original retirement.
public sealed class TrackedSendHistoryRemovalRequest
{
    internal readonly object OriginalOwner;
    internal readonly IGraphTrackedSendHistoryReceiver OriginalReceiver;
    internal readonly object OriginalDocumentObservation;
    internal readonly Func<Task<bool>> OriginalAdmission;
    internal Task<TrackedSendHistoryRemovalReceipt>? ActualOuterTask;
    private Task<TrackedSendHistoryRemovalCandidate>? actualInnerTask;
    private TrackedSendHistoryRemovalCandidate? actualCandidate;
    public TrackedSendIntent Expected { get; }
    internal TrackedSendHistoryRemovalRequest(object owner, IGraphTrackedSendHistoryReceiver receiver,
        TrackedSendIntent expected, object observation, Func<Task<bool>> admission)
    { OriginalOwner=owner; OriginalReceiver=receiver; Expected=expected;
      OriginalDocumentObservation=observation; OriginalAdmission=admission; }
    internal Task<bool> AdmitAsync() => OriginalAdmission();
    internal void RetainActualInner(Task<TrackedSendHistoryRemovalCandidate> task, object observation)
    {
        if (actualInnerTask is not null || !ReferenceEquals(observation,OriginalDocumentObservation)) throw Held();
        actualInnerTask=task;
    }
    internal TrackedSendHistoryRemovalCandidate RetainCandidate(bool removed)
    {
        if (actualCandidate is not null) throw Held();
        return actualCandidate=new(this,removed);
    }
    internal bool RemovalKnown => actualCandidate?.Removed == true;
    internal bool Matches(TrackedSendHistoryRemovalReceipt receipt) =>
        ReferenceEquals(receipt.Request,this) && ReferenceEquals(receipt.Candidate,actualCandidate) &&
        ReferenceEquals(receipt.Observation,OriginalDocumentObservation) &&
        ReferenceEquals(receipt.Inner,actualInnerTask) &&
        actualInnerTask is { IsCompletedSuccessfully: true } &&
        ReferenceEquals(actualInnerTask.Result,actualCandidate);
    internal static InvalidOperationException Held() => new("The original sending history cleanup is held.");
}
public sealed record TrackedSendHistoryRemovalCandidate(TrackedSendHistoryRemovalRequest OriginalRequest, bool Removed);
public sealed class TrackedSendHistoryRemovalReceipt
{
    internal readonly TrackedSendHistoryRemovalRequest Request;
    internal readonly TrackedSendHistoryRemovalCandidate Candidate;
    internal readonly object Observation;
    internal readonly Task<TrackedSendHistoryRemovalCandidate> Inner;
    internal readonly ProfileOwnedDatabaseLease? Lease;
    internal readonly Task? LeaseRetirement;
    internal readonly IProfileMutationWriter Writer;
    internal TrackedSendHistoryRemovalReceipt(TrackedSendHistoryRemovalRequest request,
        TrackedSendHistoryRemovalCandidate candidate, object observation,
        Task<TrackedSendHistoryRemovalCandidate> inner, ProfileOwnedDatabaseLease? lease,
        Task? leaseRetirement, IProfileMutationWriter writer)
    {
        if (!ReferenceEquals(candidate.OriginalRequest,request) ||
            !ReferenceEquals(request.OriginalDocumentObservation,observation) ||
            !inner.IsCompletedSuccessfully || !ReferenceEquals(inner.Result,candidate) ||
            !writer.Settlement.IsCompleted || writer.RetirementFailures.Count != 0 ||
            (lease is not null && leaseRetirement is not { IsCompletedSuccessfully: true }) ||
            (candidate.Removed && (lease is null || leaseRetirement is null))) throw TrackedSendHistoryRemovalRequest.Held();
        Request=request; Candidate=candidate; Observation=observation; Inner=inner;
        Lease=lease; LeaseRetirement=leaseRetirement; Writer=writer;
    }
}
