// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Net;
using Tapal.Core.Domain;

namespace Tapal.Providers.Graph;

public sealed partial class GraphHttpMailClient
{
    internal bool CanObserveTrackedSentIdentity => baseUri.Scheme == Uri.UriSchemeHttps && baseUri.IsDefaultPort &&
        string.Equals(baseUri.IdnHost, "graph.microsoft.com", StringComparison.OrdinalIgnoreCase);

    internal Task<GraphTrackedSentReadOutcome> ReadTrackedSentIdentityAsync(string accessToken,
        string originalOperationId, QueueCreationIdentity originalAccount, string immutableId,
        IReadOnlySet<string> actualSentFolders, Action<GraphTrackedSentReadOutcome> retainOriginal,
        CancellationToken token)
    {
        var observation = new GraphTrackedSentReadObservation();
        var outcome = new GraphTrackedSentReadOutcome(originalOperationId, originalAccount, observation);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actual = RunOriginalLookupAsync(observation, outcome, start.Task);
        observation.ActualTask = actual;
        try
        {
            // SAME original flight owns outcome AND actual lower Task before
            // any request, parsing or potentially reentrant cleanup starts.
            retainOriginal(outcome);
            start.TrySetResult();
        }
        catch (Exception error)
        { observation.RecordFirst(error); start.TrySetException(error); }
        return actual; // A failed setup still joins this exact issued Task.

        async Task<GraphTrackedSentReadOutcome> RunOriginalLookupAsync(GraphTrackedSentReadObservation memory,
            GraphTrackedSentReadOutcome retainedOutcome, Task originalStart)
        {
            await originalStart.ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                if (!CanObserveTrackedSentIdentity) { retainedOutcome.RefuseSource(); return retainedOutcome; }
                RequireTrackedUriBase();
                if (!GraphTrackedSendPhaseInput.IsValidImmutableId(immutableId))
                    throw new InvalidDataException("The original tracked draft identity is unavailable.");
                var observed = await ReadOriginalMetadataAsync(memory);
                if (observed is null) return retainedOutcome;
                var exchange = memory.BeginExchange();
                var translation = await TranslateSingleIdCoreAsync(accessToken, immutableId,
                    "restImmutableEntryId", "restId", observeRefusal: true, token, exchange);
                if (translation.Id is not { } rest) return retainedOutcome;
                if (!GraphTrackedSendPhaseInput.IsValidImmutableId(rest) ||
                    observed.ParentFolderId is not { } sent || observed.InternetMessageId is not { } internetMessageId)
                    throw new InvalidDataException("Microsoft Graph returned an invalid tracked Sent association.");
                memory.Candidate = new GraphTrackedSentIdentity(immutableId, rest, sent, internetMessageId);
            }
            catch (Exception error)
            {
                memory.RecordFirst(error);
                if (error is OutOfMemoryException) throw;
                // Actual returned read failures are data only if the SAME
                // resource scopes subsequently confirm retirement. Otherwise
                // this same outcome remains Held and Close cannot suppress it.
            }
            finally { memory.FinishOriginalScopes(); }
            return retainedOutcome;
        }

        async Task<GraphTrackedSentDto?> ReadOriginalMetadataAsync(GraphTrackedSentReadObservation memory)
        {
            var exchange = memory.BeginExchange();
            HttpRequestMessage? request = null;
            HttpResponseMessage? response = null;
            Exception? first = null;
            try
            {
                exchange.RequestFactoryEntered = true;
                request = Request(HttpMethod.Get,
                    $"me/messages/{Uri.EscapeDataString(immutableId)}?$select=id,parentFolderId,internetMessageId,isDraft", accessToken);
                exchange.RecordRequest(request);
                RequireTrackedRequestUri(request);
                request.Headers.TryAddWithoutValidation("Prefer", "IdType=\"ImmutableId\"");
                response = await SendGraphHeadersWithDeadlineAsync(request, GraphSmallBodyDeadline, token, exchange);
                token.ThrowIfCancellationRequested();
                if (!response.IsSuccessStatusCode)
                {
                    if (response.StatusCode != HttpStatusCode.NotFound)
                        memory.RecordFirst(GraphResponseFailure(response, messageRequired: true));
                    return null; // Return occurs only after this original finally.
                }
                await EnsureSuccessAsync(response, token, messageRequired: true);
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new InvalidDataException("Microsoft Graph returned an unexpected tracked Sent observation status.");
                var body = ReadBoundedGraphJsonAsync(response, JsonTypeInfo<GraphTrackedSentDto>(),
                    MaxGraphIdentityResponseBytes, token, caseInsensitiveRootProperties: true,
                    retainParsed: parsed => memory.ParsedMetadata = parsed, trackedObservation: exchange);
                exchange.BodyTask = body;
                var observed = await body;
                if (observed.Id != immutableId || observed.IsDraft != false ||
                    !GraphTrackedSendPhaseInput.IsValidImmutableId(observed.ParentFolderId) ||
                    observed.ParentFolderId is not { } folder || !actualSentFolders.Contains(folder) ||
                    string.IsNullOrWhiteSpace(observed.InternetMessageId) || observed.InternetMessageId.Length > 4096)
                    throw new InvalidDataException("Microsoft Graph has not attested the tracked message in Sent.");
                return observed;
            }
            catch (Exception error)
            { first = error; exchange.RecordEffectiveFailure(error); throw; }
            finally { RetireTrackedResponseAndRequest(response, request, exchange, first); }
        }
    }

    private sealed record GraphTrackedSentDto(string? Id, string? ParentFolderId,
        string? InternetMessageId, bool? IsDraft);
}
