// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public sealed partial class MailReminderService
{
    // Only original Bootstrap installs this exact receiver in its same-profile
    // mail store. Constructing or retaining this object alone grants no effect.
    public IGraphTrackedSendHistoryReceiver CreateGraphTrackedSendHistoryReceiver(
        ProfileMutationDomain domain, IProfileMutationParticipant participant)
    {
        ProfileDocumentMutationOwnership.RequireExactBinding(domain, this, participant);
        return new GraphTrackedReceiver(this, domain, participant);
    }

    private sealed class GraphTrackedReceiver(MailReminderService owner,
        ProfileMutationDomain domain, IProfileMutationParticipant participant) : IGraphTrackedSendHistoryReceiver
    {
        public object ActualDocumentOwner => owner;

        public Task<TrackedSendIntent?> ReadOriginalAsync(QueuedMailOperation operation,
            TrackedSendPayloadWitness payload, CancellationToken token)
        {
            RequireBinding();
            return ProfileDocumentMutationOwnership.RunAsync(owner,
                () => owner.WithMailReminderDocumentAsync<TrackedSendIntent?>(async document =>
                {
                    var records = RequireTrackedSendRecords(await document.ReadAsync(token));
                    var found = records.SingleOrDefault(item => item.OperationId == operation.Id);
                    return MatchesRequest(found, operation, payload) ? found : null;
                }, token), token);
        }

        public async Task<GraphTrackedSendHistoryReceipt> PublishTransitionAsync(
            GraphTrackedSendHistoryTransition transition, Task originalReceiverStart,
            CancellationToken token)
        {
            // This must precede every configured binding/read/write callback.
            // The donor retains the ACTUAL outer Task before releasing this.
            await originalReceiverStart.ConfigureAwait(false);
            RequireBinding();
            if (!ReferenceEquals(transition.OriginalReceiver, this) ||
                !MatchesRequest(transition.Expected, transition.Operation, transition.Payload) ||
                !GraphTrackedSendTransitionInput.Valid(transition.Expected, transition.Proposed, transition.Purpose))
                throw GraphTrackedSendHistoryTransition.Held();
            var observation = new MailReplyWatchMutationObservation();
            transition.RetainDocumentObservation(observation); // Before synchronous lower production can start.
            var inner = ProfileDocumentMutationOwnership.RunObservedAsync(owner,
                () => owner.WithMailReminderDocumentAsync<GraphTrackedSendPublicationCandidate>(async document =>
                {
                    var whole = await document.ReadAsync(token);
                    var records = RequireTrackedSendRecords(whole);
                    var current = records.SingleOrDefault(item => item.OperationId == transition.Operation.Id);
                    if (!MatchesRequest(current, transition.Operation, transition.Payload) || current is null ||
                        !GraphTrackedSendTransitionInput.SameCritical(current, transition.Expected))
                    {
                        if (transition.Purpose == GraphTrackedSendTransitionPurpose.CreateEntry)
                            return new(transition, GraphTrackedSendPublicationOutcome.RefusedBeforeCriticalPublication, current);
                        throw GraphTrackedSendHistoryTransition.Held();
                    }
                    if (transition.Purpose == GraphTrackedSendTransitionPurpose.RefusedBeforeCriticalPublication)
                        return new(transition, GraphTrackedSendPublicationOutcome.RefusedBeforeCriticalPublication, current);
                    var proposed = transition.Proposed ?? throw GraphTrackedSendHistoryTransition.Held();
                    // An optional Stop has its own exact original revision. It
                    // cannot erase or replace this critical provider phase.
                    var submitted = proposed with { WatchRevision = current.WatchRevision, WatchState = current.WatchState,
                        SentCheckOrder = current.SentCheckOrder };
                    var next = records.Select(item => item.OperationId == current.OperationId ? submitted : item).ToArray();
                    var written = await document.TryWriteTrackedSendStateAsync(next, token,
                        MailReplyWatchPublicationPurpose.TrackedSendCriticalPhase);
                    if (!written)
                    {
                        if (transition.Purpose == GraphTrackedSendTransitionPurpose.CreateEntry)
                            return new(transition, GraphTrackedSendPublicationOutcome.RefusedBeforeCriticalPublication, current);
                        throw new MailReplyWatchProgressCapacityException();
                    }
                    return new(transition, GraphTrackedSendPublicationOutcome.Written, submitted);
                }, token, observation), token, observation.ProfileSettlement);
            observation.FullTask = inner;
            transition.RetainActualInnerTask(inner, observation);
            var candidate = await inner.ConfigureAwait(false);
            // A faulted inner operation is never laundered into a clean
            // refusal. Original body/FIRST/retirement failure stays held.
            if (!ReferenceEquals(observation.Result, candidate) || !observation.BodyReturned ||
                observation.BodyFailure is not null || observation.ReportingFailure is not null ||
                observation.RetirementFailure is not null || !observation.RetirementReturned ||
                !observation.ProfileSettlement.ManagedWriterRetirementConfirmed ||
                observation.ProfileSettlement.ActualWriter is not { } writer)
                throw GraphTrackedSendHistoryTransition.Held();
            if (candidate.Outcome == GraphTrackedSendPublicationOutcome.Written)
            {
                if (candidate.Observed is null || observation.IssuedLease is null ||
                    !observation.Publications.Any(publication =>
                        publication.Purpose == MailReplyWatchPublicationPurpose.TrackedSendCriticalPhase &&
                        publication.WriteEntered && publication.WriteReturned &&
                        publication.ReadbackEntered && publication.ReadbackReturned &&
                        publication.WriteTask is { IsCompletedSuccessfully: true } &&
                        publication.ReadbackTask is { IsCompletedSuccessfully: true }))
                    throw GraphTrackedSendHistoryTransition.Held();
            }
            else if (observation.Publications.Any(publication =>
                publication.Purpose == MailReplyWatchPublicationPurpose.TrackedSendCriticalPhase && publication.WriteEntered))
                throw GraphTrackedSendHistoryTransition.Held();
            return new GraphTrackedSendHistoryReceipt(transition, candidate, observation, inner,
                observation.IssuedLease, observation.RetirementTask, writer);
        }

        public async Task<TrackedSendHistoryRemovalReceipt> RemoveTerminalHistoryAsync(
            TrackedSendHistoryRemovalRequest request,Task originalReceiverStart,CancellationToken token)
        {
            await originalReceiverStart.ConfigureAwait(false);
            RequireBinding();
            if (!ReferenceEquals(request.OriginalReceiver,this) ||
                !TrackedSendIntentInput.Valid(request.Expected) ||
                !TrackedSendHistoryRemovalPolicy.HasPotential(request.Expected) ||
                request.OriginalDocumentObservation is not MailReplyWatchMutationObservation observation)
                throw TrackedSendHistoryRemovalRequest.Held();
            var inner=owner.RemoveDataHistoryAsync(request,observation,token);
            observation.FullTask=inner;
            request.RetainActualInner(inner,observation);
            var candidate=await inner.ConfigureAwait(false);
            if (!ReferenceEquals(observation.Result,candidate) || !observation.BodyReturned ||
                observation.BodyFailure is not null || observation.ReportingFailure is not null ||
                observation.RetirementFailure is not null ||
                (observation.IssuedLease is not null && !observation.RetirementReturned) ||
                (observation.LeaseAcquisitionEntered && observation.IssuedLease is null) ||
                !observation.ProfileSettlement.ManagedWriterRetirementConfirmed ||
                observation.ProfileSettlement.ActualWriter is not { } writer)
                throw TrackedSendHistoryRemovalRequest.Held();
            if (candidate.Removed && (observation.IssuedLease is null ||
                !observation.Publications.Any(publication=>
                    publication.Purpose==MailReplyWatchPublicationPurpose.PendingSentState &&
                    publication.WriteEntered && publication.WriteReturned && publication.ReadbackEntered &&
                    publication.ReadbackReturned && publication.WriteTask is {IsCompletedSuccessfully:true} &&
                    publication.ReadbackTask is {IsCompletedSuccessfully:true})))
                throw TrackedSendHistoryRemovalRequest.Held();
            if (!candidate.Removed && observation.Publications.Any(publication=>
                publication.Purpose==MailReplyWatchPublicationPurpose.PendingSentState && publication.WriteEntered))
                throw TrackedSendHistoryRemovalRequest.Held();
            return new(request,candidate,observation,inner,observation.IssuedLease,
                observation.RetirementTask,writer);
        }

        private void RequireBinding() => ProfileDocumentMutationOwnership.RequireExactBinding(domain, owner, participant);

        private static bool MatchesRequest(TrackedSendIntent? value, QueuedMailOperation operation,
            TrackedSendPayloadWitness payload) => value is not null && TrackedSendIntentInput.Valid(value) &&
            operation.Kind == MessageOperationKind.Send && value.OperationId == operation.Id &&
            value.CreationIdentity == operation.CreationIdentity &&
            value.CreationIdentity.ProviderKind == MailProviderKind.MicrosoftGraph &&
            payload.ProviderKind == MailProviderKind.MicrosoftGraph && value.CorrelationId == payload.CorrelationId &&
            value.RequestUtf8Length == payload.Utf8Length && value.RequestSha256 == payload.Sha256;
    }
}
