// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private GraphHistoryBinding? graphHistoryBinding;
    private sealed record GraphHistoryBinding(ProfileMutationDomain Domain,
        IProfileMutationParticipant Participant, object DocumentOwner, IGraphTrackedSendHistoryReceiver Receiver);

    // Original selected-profile construction only; not a nominal observer or a
    // runtime replacement. The configured document registry is checked by the
    // actual receiver factory and every receiver operation as well.
    public void BindGraphTrackedSendHistory(ProfileMutationDomain domain,
        IProfileMutationParticipant documentParticipant, object documentOwner,
        IGraphTrackedSendHistoryReceiver receiver)
    {
        ArgumentNullException.ThrowIfNull(receiver);
        domain.RequireOwnParticipant(ProfileMutationParticipant ?? throw CompletionHeld(), this);
        domain.RequireOwnParticipant(documentParticipant, documentOwner);
        if (!ReferenceEquals(receiver.ActualDocumentOwner, documentOwner)) throw CompletionHeld();
        lock (sourceSnapshotGate)
        lock (selectedInitializationFlightGate)
        lock (completionGate)
        {
            if (graphHistoryBinding is not null || initializedBacking || completionClosing ||
                sourceStoreClosing || selectedInitializationClosing) throw CompletionHeld();
            graphHistoryBinding = new(domain, documentParticipant, documentOwner, receiver);
        }
    }

    private ClaimedGraphTrackedSendPhase RetainGraphTrackedSendPhase(CompletionFlight owner)
    {
        RequireCompletion(owner);
        var claim = owner.Claim ?? throw CompletionHeld();
        var payload = TrackedSendOperationPayloads.CaptureWitness(claim, MailProviderKind.MicrosoftGraph);
        lock (sourceSnapshotGate)
        lock (selectedInitializationFlightGate)
        lock (completionGate)
        {
            if (sourceStoreClosing || selectedInitializationClosing || completionClosing ||
                !owner.ProviderStarted || owner.ActualProvider is not { IsCompleted: false } ||
                graphHistoryBinding is not { } binding) throw CompletionHeld();
            if (owner.GraphPhase is { } prior)
            {
                if (prior.Payload != payload) throw CompletionHeld();
                return prior;
            }
            var extra = GraphTrackedSendCaptureLimits.AdditionalPhaseCreditBytes;
            if (extra > MaximumCompletionPayloadCredit - completionPayloadCredit) throw CompletionHeld();
            var phase = new CompletionGraphPhase(owner, binding, payload);
            owner.Credit = checked(owner.Credit + extra);
            completionPayloadCredit = checked(completionPayloadCredit + extra);
            owner.GraphPhase = phase; // Before any receiver/provider callback.
            return phase;
        }
    }

    private sealed class CompletionGraphPhase(CompletionFlight owner, GraphHistoryBinding binding,
        TrackedSendPayloadWitness payload) : ClaimedGraphTrackedSendPhase
    {
        private readonly CompletionFlight originalOwner = owner;
        private readonly GraphTrackedSendHistoryTransition?[] transitions = new GraphTrackedSendHistoryTransition?[6];
        private readonly GraphTrackedSendHistoryReceipt?[] receipts = new GraphTrackedSendHistoryReceipt?[6];
        private Task<TrackedSendIntent?>? actualRead;
        private Task<GraphDraftCreateResponse>? actualCreate;
        private Task<GraphTrackedSendResponse>? actualSend;
        private GraphTransportMemory? create, send;
        private TrackedSendIntent? lastKnownHistory;
        private Exception? phaseFailure;
        private bool receiverUncertain;
        public override TrackedSendPayloadWitness Payload => payload;
        public override string OriginalLeaseOwner => originalOwner.LeaseOwner;
        public override TrackedSendIntent? LastKnownHistory => lastKnownHistory;
        public override GraphDraftCreateResponse? ObservedDraft => create?.Parsed;
        public override GraphTrackedSendResponse? ObservedSend => send?.Accepted;

        internal bool RequiresCustody
        {
            get
            {
                lock (originalOwner.Store.completionGate)
                    return receiverUncertain || create?.RetirementFailure is not null || send?.RetirementFailure is not null ||
                        create?.Conflict == true || send?.Conflict == true ||
                        create?.Entered == true && receipts[(int)GraphTrackedSendTransitionPurpose.KnownDraftCustody] is null ||
                        receipts[(int)GraphTrackedSendTransitionPurpose.CreateEntry] is not null &&
                            create?.Entered != true && !CreateNotEnteredRecorded ||
                        receipts[(int)GraphTrackedSendTransitionPurpose.SendEntry] is not null &&
                            send?.Entered != true && !SendNotEnteredRecorded ||
                        send?.Entered == true && send.AdmittedStatus != 202;
            }
        }
        private bool CreateNotEnteredRecorded => lastKnownHistory?.Graph?.State == GraphTrackedSendPhaseState.CreateNotEntered;
        private bool SendNotEnteredRecorded => lastKnownHistory?.Graph?.State == GraphTrackedSendPhaseState.SendNotEntered;
        internal ClaimedGraphTrackedSendSummary Snapshot => new(create?.Entered == true,
            create?.Parsed is not null, receipts[(int)GraphTrackedSendTransitionPurpose.KnownDraftCustody] is not null,
            send?.Entered == true, send?.AdmittedStatus == 202, RequiresCustody, phaseFailure);

        private void RequireOrigin() => originalOwner.Store.RequireCompletionOrigin(originalOwner);
        private void Record(Exception error)
        {
            lock (originalOwner.Store.completionGate) { phaseFailure ??= error; originalOwner.Record(error); }
        }

        public override async Task<TrackedSendIntent?> ReadOriginalAsync(CancellationToken token)
        {
            RequireOrigin();
            if (actualRead is not null) return await actualRead.ConfigureAwait(false);
            try
            {
                var actual = binding.Receiver.ReadOriginalAsync(originalOwner.Claim ?? throw CompletionHeld(), payload, token);
                actualRead = actual;
                lastKnownHistory = await actual.ConfigureAwait(false);
                return lastKnownHistory;
            }
            catch (Exception error) { Record(error); throw; }
        }

        public override async Task<GraphTrackedSendHistoryReceipt> PublishTransitionAsync(
            TrackedSendIntent expected, TrackedSendIntent? proposed,
            GraphTrackedSendTransitionPurpose purpose, CancellationToken token)
        {
            RequireOrigin();
            if (!Enum.IsDefined(purpose) || !GraphTrackedSendTransitionInput.Valid(expected, proposed, purpose) ||
                expected.OperationId != originalOwner.Claim?.Id || expected.CreationIdentity != originalOwner.Claim?.CreationIdentity ||
                expected.CorrelationId != payload.CorrelationId || expected.RequestUtf8Length != payload.Utf8Length ||
                expected.RequestSha256 != payload.Sha256) throw CompletionHeld();
            if (purpose == GraphTrackedSendTransitionPurpose.KnownDraftCustody &&
                (create is not { AdmittedStatus: 201, Parsed: { IsDraft: true } parsed } ||
                 !GraphTrackedSendPhaseInput.IsValidImmutableId(parsed.Id) ||
                 !ReferenceEquals(parsed.Id, proposed?.Graph?.ImmutableId))) throw CompletionHeld();
            if (purpose == GraphTrackedSendTransitionPurpose.SendEntry &&
                receipts[(int)GraphTrackedSendTransitionPurpose.KnownDraftCustody] is null) throw CompletionHeld();
            if (purpose == GraphTrackedSendTransitionPurpose.SendOutcome &&
                proposed?.Graph?.State == GraphTrackedSendPhaseState.SendAccepted && send?.AdmittedStatus != 202)
                throw CompletionHeld();
            if (purpose == GraphTrackedSendTransitionPurpose.ConfirmedNotEntered &&
                !(proposed?.Graph?.State == GraphTrackedSendPhaseState.CreateNotEntered && CanConfirmCreateNotEntered ||
                  proposed?.Graph?.State == GraphTrackedSendPhaseState.SendNotEntered && CanConfirmSendNotEntered))
                throw CompletionHeld();
            var slot = (int)purpose;
            if (transitions[slot] is { } prior)
            {
                if (prior.Expected != expected || prior.Proposed != proposed || prior.ActualOuterTask is null) throw CompletionHeld();
                return await prior.ActualOuterTask.ConfigureAwait(false);
            }
            var request = new GraphTrackedSendHistoryTransition(this, binding.Receiver,
                originalOwner.Claim ?? throw CompletionHeld(), payload, purpose, expected, proposed);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            transitions[slot] = request; receiverUncertain = true;
            try
            {
                // The actual receiver awaits this first, including when all
                // its lower I/O operations happen to complete synchronously.
                var outer = binding.Receiver.PublishTransitionAsync(request, start.Task, token);
                request.ActualOuterTask = outer;
                start.TrySetResult();
                var receipt = await outer.ConfigureAwait(false);
                if (receipt is null || !ReferenceEquals(receipt.Transition, request) ||
                    !ReferenceEquals(receipt.Candidate.OriginalTransition, request) ||
                    !ReferenceEquals(receipt.InnerTask, request.ActualInnerTask)) throw CompletionHeld();
                if (receipt.Candidate.Outcome == GraphTrackedSendPublicationOutcome.Written)
                {
                    if (receipt.Candidate.Observed is not { } observed || proposed is null ||
                        !GraphTrackedSendTransitionInput.SameCritical(observed, proposed)) throw CompletionHeld();
                    lastKnownHistory = observed;
                    receipts[slot] = receipt;
                }
                else
                {
                    // Refusing this attempt is not proof that an older remote
                    // phase never entered. Only absent history or this exact
                    // still-Prepared row is a definitive no-effect refusal.
                    if (purpose is not (GraphTrackedSendTransitionPurpose.CreateEntry or
                        GraphTrackedSendTransitionPurpose.RefusedBeforeCriticalPublication) ||
                        expected.Graph?.State != GraphTrackedSendPhaseState.Prepared ||
                        create is not null || send is not null ||
                        receipts[(int)GraphTrackedSendTransitionPurpose.CreateEntry] is not null ||
                        receipt.Candidate.Observed is { } observed &&
                            (!GraphTrackedSendTransitionInput.SameCritical(observed, expected) ||
                             observed.Graph?.State != GraphTrackedSendPhaseState.Prepared))
                        throw CompletionHeld();
                }
                receiverUncertain = false;
                return receipt;
            }
            catch (Exception error) { start.TrySetException(error); Record(error); throw; }
        }

        public override Task<GraphDraftCreateResponse> RunCreateAsync(
            Func<ClaimedGraphDraftCapture, Task<GraphDraftCreateResponse>> producer)
        {
            RequireOrigin();
            if (receipts[(int)GraphTrackedSendTransitionPurpose.CreateEntry] is null || create is not null)
                throw CompletionHeld();
            create = new(this, isSend: false);
            return RunCreateCoreAsync(producer, create);
        }
        private async Task<GraphDraftCreateResponse> RunCreateCoreAsync(
            Func<ClaimedGraphDraftCapture, Task<GraphDraftCreateResponse>> producer, GraphTransportMemory memory)
        {
            try
            {
                await RenewBeforeTransportAsync().ConfigureAwait(false);
                var actual = producer(new ClaimedGraphDraftCapture(memory));
                actualCreate = actual;
                originalOwner.Store.RequireCompletion(originalOwner);
                memory.Start.TrySetResult();
                var returned = await actual.ConfigureAwait(false);
                memory.RecordParsedResponse(returned);
                if (memory.Conflict || memory.AdmittedStatus != 201 || !ReferenceEquals(memory.Parsed, returned)) throw CompletionHeld();
                return returned;
            }
            catch (Exception error)
            {
                memory.Start.TrySetException(error);
                if (actualCreate is { } actual) try { await actual.ConfigureAwait(false); } catch (Exception lower) { memory.RecordBodyFailure(lower); }
                Record(error); throw;
            }
        }
        public override Task<GraphTrackedSendResponse> RunSendAsync(
            Func<ClaimedGraphSendCapture, Task<GraphTrackedSendResponse>> producer)
        {
            RequireOrigin();
            if (receipts[(int)GraphTrackedSendTransitionPurpose.SendEntry] is null || send is not null) throw CompletionHeld();
            send = new(this, isSend: true);
            return RunSendCoreAsync(producer, send);
        }
        private async Task<GraphTrackedSendResponse> RunSendCoreAsync(
            Func<ClaimedGraphSendCapture, Task<GraphTrackedSendResponse>> producer, GraphTransportMemory memory)
        {
            try
            {
                await RenewBeforeTransportAsync().ConfigureAwait(false);
                var actual = producer(new ClaimedGraphSendCapture(memory));
                actualSend = actual;
                originalOwner.Store.RequireCompletion(originalOwner);
                memory.Start.TrySetResult();
                var returned = await actual.ConfigureAwait(false);
                memory.RecordAcceptedResponse(returned);
                if (memory.Conflict || memory.AdmittedStatus != 202 || !ReferenceEquals(memory.Accepted, returned)) throw CompletionHeld();
                return returned;
            }
            catch (Exception error)
            {
                memory.Start.TrySetException(error);
                if (actualSend is { } actual) try { await actual.ConfigureAwait(false); } catch (Exception lower) { memory.RecordBodyFailure(lower); }
                Record(error); throw;
            }
        }
        private async Task RenewBeforeTransportAsync()
        {
            originalOwner.Store.RequireCompletion(originalOwner);
            if (originalOwner.ActualProvider is not { IsCompleted: false }) throw CompletionHeld();
            var now = DateTimeOffset.UtcNow;
            if (!await originalOwner.Context.RenewAsync(now, now + originalOwner.Options.Duration).ConfigureAwait(false))
                throw new OperationReplayLeaseLostException(originalOwner.Claim?.Id ?? "");
        }

        public override bool CanConfirmCreateNotEntered => originalOwner.ActualProvider is { IsCompleted: true } &&
            receipts[(int)GraphTrackedSendTransitionPurpose.CreateEntry] is not null && create?.Entered != true &&
            (actualCreate is null || actualCreate.IsCompleted);
        public override bool CanConfirmSendNotEntered => originalOwner.ActualProvider is { IsCompleted: true } &&
            receipts[(int)GraphTrackedSendTransitionPurpose.SendEntry] is not null && send?.Entered != true &&
            (actualSend is null || actualSend.IsCompleted);

        private sealed class GraphTransportMemory(CompletionGraphPhase phase, bool isSend) : IClaimedGraphTransportMemory
        {
            internal readonly TaskCompletionSource Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal bool Entered, Conflict;
            internal object? Request, Response, Stream;
            internal Task? HeadersTask, BodyTask;
            internal int? RawStatus, AdmittedStatus;
            internal GraphDraftCreateResponse? Parsed, ConflictingParsed;
            internal GraphTrackedSendResponse? Accepted, ConflictingAccepted;
            internal Exception? BodyFailure, EffectiveFailure, RetirementFailure;
            public Task OriginalStart => Start.Task;
            private object Gate => phase.originalOwner.Store.completionGate;
            private void Contradiction()
            { Conflict = true; phase.Record(CompletionHeld()); }
            public void RecordTransportEntry(object request)
            { lock (Gate) { if (Entered && !ReferenceEquals(Request, request)) Contradiction(); Request ??= request; Entered = true; } }
            public void RecordActualHeadersTask(Task task)
            { lock (Gate) { if (HeadersTask is not null && !ReferenceEquals(HeadersTask, task)) Contradiction(); HeadersTask ??= task; } }
            public void RecordResponseHeaders(object response, int status)
            { lock (Gate) { if (Response is not null && (!ReferenceEquals(Response, response) || RawStatus != status)) Contradiction(); Response ??= response; RawStatus ??= status; } }
            public void RecordAdmittedResponseHeaders(object response, int status)
            {
                lock (Gate)
                {
                    if (!ReferenceEquals(Response, response) || RawStatus != status) { Contradiction(); return; }
                    AdmittedStatus = status;
                    // Exact admitted lower202 is known before any optional
                    // deadline/body/response cleanup can fail afterwards.
                    if (isSend && status == 202 && phase.originalOwner.ProviderStarted &&
                        phase.originalOwner.ActualProvider is { IsCompleted: false })
                        phase.originalOwner.Observation = ClaimedProviderObservation.Acknowledged;
                }
            }
            public void RecordActualBodyTask(Task task)
            { lock (Gate) { if (BodyTask is not null && !ReferenceEquals(BodyTask, task)) Contradiction(); BodyTask ??= task; } }
            public void RecordActualResponseStream(object stream)
            { lock (Gate) { if (Stream is not null && !ReferenceEquals(Stream, stream)) Contradiction(); Stream ??= stream; } }
            public void RecordBodyFailure(Exception error) { lock (Gate) BodyFailure ??= error; }
            public void RecordEffectiveFailure(Exception error)
            {
                lock (Gate)
                {
                    EffectiveFailure ??= error; phase.Record(EffectiveFailure);
                    if (RetirementFailure is not null) phase.originalOwner.RecordRetirement(RetirementFailure);
                }
            }
            public void RecordRetirementFailure(Exception error)
            {
                lock (Gate)
                {
                    RetirementFailure ??= error;
                    // A lower cleanup can be observed before the header/body
                    // boundary maps its original failure. Do not let that
                    // secondary exception win FIRST in the meantime.
                    if (EffectiveFailure is not null)
                    { phase.Record(EffectiveFailure); phase.originalOwner.RecordRetirement(error); }
                }
            }
            public void RecordParsedResponse(GraphDraftCreateResponse actual)
            {
                lock (Gate)
                {
                    if (isSend) { Contradiction(); return; }
                    if (Parsed is null) Parsed = actual;
                    else if (!ReferenceEquals(Parsed, actual)) { ConflictingParsed ??= actual; Contradiction(); }
                    if (actual.Id?.Length > GraphTrackedSendCaptureLimits.MaximumResponseWireBytes) Contradiction();
                }
            }
            public void RecordAcceptedResponse(GraphTrackedSendResponse actual)
            {
                lock (Gate)
                {
                    if (!isSend || AdmittedStatus != 202) { Contradiction(); return; }
                    if (Accepted is null) Accepted = actual;
                    else if (!ReferenceEquals(Accepted, actual)) { ConflictingAccepted ??= actual; Contradiction(); }
                }
            }
        }
    }
}
