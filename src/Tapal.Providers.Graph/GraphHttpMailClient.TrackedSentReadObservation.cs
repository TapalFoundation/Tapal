// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Innvt.Framework.Core.Transport;
using Tapal.Core.Domain;

namespace Tapal.Providers.Graph;

public sealed partial class GraphHttpMailClient
{
    // Same existing Graph header/stream owners serve effect and read-only
    // observations. This is a field observation contract, not a cleanup runner.
    private interface IGraphResponseObservation : IObservedHttpResponseObservation
    {
        void RecordEffectiveFailure(Exception error);
        void RecordActualResponseStream(Stream stream);
    }

    private sealed class GraphTrackedSentReadObservation : IGraphTrackedSentReadFacts
    {
        private readonly List<GraphTrackedSentExchange> exchanges = new(2);
        public Task<GraphTrackedSentReadOutcome>? ActualTask { get; internal set; }
        public GraphTrackedSentReadRetirement Retirement { get; private set; } = GraphTrackedSentReadRetirement.Pending;
        public GraphTrackedSentIdentity? Candidate { get; internal set; }
        public int? HttpStatus { get; internal set; }
        public Exception? FirstFailure { get; private set; }
        public Exception? RetirementFailure { get; private set; }
        internal GraphTrackedSentDto? ParsedMetadata;
        internal GraphIdentityTranslationResult? ParsedTranslation;
        internal void RecordFirst(Exception error) => FirstFailure ??= error;
        internal void RecordRetirement(Exception error) { RetirementFailure ??= error; }
        internal GraphTrackedSentExchange BeginExchange()
        {
            if (exchanges.Count == 2 || exchanges.Any(item => !item.IsFullyRetired))
                throw new InvalidOperationException("The original Sent lookup scope has not retired.");
            var actual = new GraphTrackedSentExchange(this);
            exchanges.Add(actual);
            return actual;
        }
        internal void FinishOriginalScopes()
        {
            // This confirms resource scopes, not this method's own still-live
            // Task. Only the caller can observe the actual Task's full return.
            Retirement = RetirementFailure is null && exchanges.All(item => item.IsFullyRetired)
                ? GraphTrackedSentReadRetirement.Retired : GraphTrackedSentReadRetirement.Held;
        }
    }

    private sealed class GraphTrackedSentExchange(GraphTrackedSentReadObservation owner) : IGraphResponseObservation
    {
        internal bool RequestFactoryEntered, RequestReceived, RequestRetired;
        internal bool HeaderCallEntered, HeaderReturned, HeaderFailureReturned;
        internal bool StreamCallEntered, StreamRetirementReturned, ResponseRetired, IdentityDocumentRetired;
        internal HttpRequestMessage? Request;
        internal HttpResponseMessage? Response;
        internal Stream? Stream;
        internal object? IdentityDocument;
        internal Task<HttpResponseMessage>? HeadersTask, AdmissionTask;
        internal Task? BodyTask, StreamTask, StreamRetirementTask;
        internal Exception? FirstFailure, RetirementFailure;
        internal bool IsFullyRetired => RetirementFailure is null &&
            (!RequestFactoryEntered || RequestReceived && RequestRetired) &&
            (!HeaderCallEntered || HeadersTask is { IsCompleted: true } headers &&
                (!headers.IsCompletedSuccessfully || Response is not null) &&
                AdmissionTask is { IsCompleted: true } && (HeaderReturned || HeaderFailureReturned)) &&
            (Response is null || ResponseRetired) &&
            (BodyTask is null || BodyTask.IsCompleted) &&
            (!StreamCallEntered || StreamTask is { IsCompleted: true } streamProduction &&
                (!streamProduction.IsCompletedSuccessfully || Stream is not null)) &&
            (Stream is null || StreamRetirementReturned && StreamRetirementTask is { IsCompletedSuccessfully: true }) &&
            (IdentityDocument is null || IdentityDocumentRetired);
        internal void RecordParsedTranslation(GraphIdentityTranslationResult actual) => owner.ParsedTranslation = actual;
        internal void RecordRequest(HttpRequestMessage actual)
        { Request = actual; RequestReceived = true; }
        public void RecordTransportEntry(HttpRequestMessage actual)
        {
            if (!ReferenceEquals(Request, actual))
                throw new InvalidOperationException("The original Sent lookup request changed.");
            HeaderCallEntered = true;
        }
        public void RecordActualHeadersTask(Task<HttpResponseMessage> actual) => HeadersTask = actual;
        public void RecordResponseHeaders(HttpResponseMessage actual)
        { Response = actual; owner.HttpStatus = (int)actual.StatusCode; }
        public void RecordAdmittedResponseHeaders(HttpResponseMessage actual)
        {
            if (!ReferenceEquals(Response, actual))
                throw new InvalidOperationException("The original Sent lookup response changed.");
        }
        public void RecordBodyFailure(Exception error) { FirstFailure ??= error; }
        public void RecordEffectiveFailure(Exception error)
        {
            // The shared admission owner can have captured raw body E1 and
            // then failed response retirement E2 before returning Aggregate.
            // Keep that SAME original E1 as FIRST, while actual task/cleanup
            // retain the aggregate graph. A clean mapped timeout remains the
            // effective failure when no secondary retirement failed.
            var effective = FirstFailure is { } original && RetirementFailure is not null
                ? original : error;
            FirstFailure ??= error;
            owner.RecordFirst(effective);
        }
        public void RecordRetirementFailure(Exception error)
        { RetirementFailure ??= error; owner.RecordRetirement(error); }
        public void RecordActualResponseStream(Stream actual) => Stream = actual;
        internal void RecordHeaderFailureScopeReturned()
        {
            HeaderFailureReturned = true;
            // The SAME lower admission task has returned after its own catch
            // disposed an unreturned raw response. Any failure was observed by
            // this field-only original sink before the deadline scope returns.
            if (RetirementFailure is null && Response is not null) ResponseRetired = true;
        }
    }
}
