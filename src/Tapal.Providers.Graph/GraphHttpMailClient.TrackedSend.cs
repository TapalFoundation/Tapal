// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Net;
using System.Runtime.ExceptionServices;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.Shared;

namespace Tapal.Providers.Graph;

public sealed partial class GraphHttpMailClient
{
    public async Task<GraphDraftCreateResponse> CreateTrackedDraftAsync(
        GraphAccountSettings settings, string accessToken, GraphDraftRequest draft,
        ClaimedGraphDraftCapture capture, CancellationToken cancellationToken)
    {
        await capture.OriginalStart.ConfigureAwait(false);
        RequireTrackedUriBase();
        HttpRequestMessage? request = null;
        HttpResponseMessage? response = null;
        Exception? first = null;
        var observation = new GraphTrackedTransportObservation(capture);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            request = Request(HttpMethod.Post, "me/messages", accessToken,
                CaptureOutgoingMessage(draft, cancellationToken));
            RequireTrackedRequestUri(request);
            request.Headers.TryAddWithoutValidation("Prefer", "IdType=\"ImmutableId\"");
            response = await SendGraphHeadersWithDeadlineAsync(request, GraphSmallBodyDeadline,
                cancellationToken, observation).ConfigureAwait(false);
            await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.Created)
                throw new InvalidDataException("Microsoft Graph returned an unexpected tracked draft status.");
            var body = ReadBoundedGraphJsonAsync(response, JsonTypeInfo<GraphDraftCreateResponse>(),
                GraphTrackedSendCaptureLimits.MaximumResponseWireBytes, cancellationToken,
                caseInsensitiveRootProperties: true, retainParsed: capture.RecordParsedResponse,
                trackedObservation: observation);
            capture.RecordActualBodyTask(body);
            var actual = await body.ConfigureAwait(false);
            // Retention was inside the same reader, before buffer zeroing and
            // stream cleanup. Validation is deliberately later and adds no ID.
            if (actual.IsDraft != true || !GraphTrackedSendPhaseInput.IsValidImmutableId(actual.Id))
                throw new InvalidDataException("Microsoft Graph returned an invalid tracked draft identity.");
            return actual;
        }
        catch (Exception error)
        { first = error; capture.RecordEffectiveFailure(error); throw; }
        finally { RetireTrackedResponseAndRequest(response, request, observation, first); }
    }

    public async Task<GraphTrackedSendResponse> SendTrackedDraftAsync(
        GraphAccountSettings settings, string accessToken, string immutableId,
        ClaimedGraphSendCapture capture, CancellationToken cancellationToken)
    {
        await capture.OriginalStart.ConfigureAwait(false);
        RequireTrackedUriBase();
        if (!GraphTrackedSendPhaseInput.IsValidImmutableId(immutableId))
            throw new InvalidDataException("The original tracked draft identity is unavailable.");
        HttpRequestMessage? request = null;
        HttpResponseMessage? response = null;
        Exception? first = null;
        var observation = new GraphTrackedTransportObservation(capture);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            request = Request(HttpMethod.Post,
                $"me/messages/{Uri.EscapeDataString(immutableId)}/send", accessToken);
            RequireTrackedRequestUri(request);
            request.Headers.TryAddWithoutValidation("Prefer", "IdType=\"ImmutableId\"");
            response = await SendGraphHeadersWithDeadlineAsync(request, GraphSmallBodyDeadline,
                cancellationToken, observation).ConfigureAwait(false);
            await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.Accepted || observation.Accepted is not { } accepted)
                throw new InvalidDataException("Microsoft Graph returned an unexpected tracked Send status.");
            return accepted; // SAME earliest admitted202 object, never a delivery claim.
        }
        catch (Exception error)
        { first = error; capture.RecordEffectiveFailure(error); throw; }
        finally { RetireTrackedResponseAndRequest(response, request, observation, first); }
    }

    private void RequireTrackedUriBase()
    {
        if (baseUri.AbsoluteUri.Length > GraphTrackedSendCaptureLimits.MaximumEscapedBaseUriCharacters)
            throw new InvalidDataException("The configured Graph tracked-send API root is too long.");
    }
    private static void RequireTrackedRequestUri(HttpRequestMessage request)
    {
        if (request.RequestUri is not { IsAbsoluteUri: true } uri ||
            uri.AbsoluteUri.Length > GraphTrackedSendCaptureLimits.MaximumDerivedUriCharacters)
            throw new InvalidDataException("The tracked-send request URI exceeds its retained limit.");
    }

    private sealed class GraphTrackedTransportObservation(ClaimedGraphTransportCapture capture)
        : IGraphResponseObservation
    {
        internal GraphTrackedSendResponse? Accepted { get; private set; }
        public void RecordTransportEntry(HttpRequestMessage actual) => capture.RecordTransportEntry(actual);
        public void RecordActualHeadersTask(Task<HttpResponseMessage> actual) => capture.RecordActualHeadersTask(actual);
        public void RecordResponseHeaders(HttpResponseMessage actual) => capture.RecordResponseHeaders(actual, (int)actual.StatusCode);
        public void RecordAdmittedResponseHeaders(HttpResponseMessage actual)
        {
            capture.RecordAdmittedResponseHeaders(actual, (int)actual.StatusCode);
            if (capture is ClaimedGraphSendCapture send && actual.StatusCode == HttpStatusCode.Accepted)
            {
                var accepted = new GraphTrackedSendResponse(DateTimeOffset.UtcNow);
                Accepted = accepted;
                send.RecordAcceptedResponse(accepted);
            }
        }
        public void RecordBodyFailure(Exception error) => capture.RecordBodyFailure(error);
        public void RecordEffectiveFailure(Exception error) => capture.RecordEffectiveFailure(error);
        public void RecordActualResponseStream(Stream actual) => capture.RecordActualResponseStream(actual);
        public void RecordRetirementFailure(Exception error) => capture.RecordRetirementFailure(error);
    }

    private static void RetireTrackedResponseAndRequest(HttpResponseMessage? response,
        HttpRequestMessage? request, IGraphResponseObservation observation, Exception? first)
    {
        Exception? retirement = null;
        var read = observation as GraphTrackedSentExchange;
        try
        {
            // A raw response already retired by the original lower failure
            // path must not be disposed a second time by this read adapter.
            if (read?.ResponseRetired != true) response?.Dispose();
            if (read is not null && response is not null) read.ResponseRetired = true;
        }
        catch (Exception error) { observation.RecordRetirementFailure(error); retirement = error; }
        try
        {
            request?.Dispose();
            if (read is not null && request is not null) read.RequestRetired = true;
        }
        catch (Exception error) { observation.RecordRetirementFailure(error); retirement ??= error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        if (retirement is not null)
        { observation.RecordEffectiveFailure(retirement); ExceptionDispatchInfo.Capture(retirement).Throw(); }
    }
}
