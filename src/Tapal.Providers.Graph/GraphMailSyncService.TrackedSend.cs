// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.Providers.Graph;

public sealed partial class GraphMailSyncService
{
    private static bool IsTrackedGraphSend(QueuedMailOperation operation, CancellationToken token = default) =>
        operation.Kind == MessageOperationKind.Send &&
        QueuedOutboundPayloadAdmission.Inspect(operation, token).Shape == QueuedOutboundPayloadShape.TrackedSend;

    private async Task ReplayTrackedGraphSendAsync(GraphAccountSettings settings, string accessToken,
        QueuedMailOperation operation, CancellationToken token)
    {
        // An unconfigured store, caller fake or ordinary Mail.Send-only client
        // cannot silently degrade an explicitly marked request into sendMail.
        if (store is not IClaimedProviderCompletionStore { RequiresOwnedClaimedCompletion: true } ||
            client is not GraphHttpMailClient trackedClient) throw new GraphTrackedSendHeldException();
        var phase = OperationReplayCompletionFlight.RetainGraphTrackedSendPhase(store, operation);
        var original = await phase.ReadOriginalAsync(token).ConfigureAwait(false);
        if (original is not { Graph.State: GraphTrackedSendPhaseState.Prepared } ||
            original.WatchState is not (TrackedSendWatchState.Prepared or TrackedSendWatchState.Stopped))
            throw new GraphTrackedSendHeldException();
        // This is explicit observed scope provenance for THIS exact token,
        // independent of requested scopes or an opaque JWT's contents.
        await RequireTrackedGraphScopesAsync(settings, accessToken, token).ConfigureAwait(false);
        SendMailRequest? decoded = null;
        try
        {
            decoded = TrackedSendOperationPayloads.Deserialize(operation, MailProviderKind.MicrosoftGraph, token).Request;
            var draft = ToGraphDraftRequest(decoded) with
            { ClientOperationId = ProviderOperationIdentity.FromQueueOperation(operation.Id) };
            var createPhase = new GraphTrackedSendPhase(GraphTrackedSendPhaseState.CreateMayHaveStarted,
                Guid.NewGuid().ToString("N"), null, null, null, null, operation.AttemptCount,
                operation.LastAttemptAt, phase.OriginalLeaseOwner, GraphTrackedSendHoldReason.None);
            var enteringCreate = original with { CriticalRevision = Guid.NewGuid().ToString("N"), Graph = createPhase };
            _ = await phase.PublishTransitionAsync(original, enteringCreate,
                GraphTrackedSendTransitionPurpose.CreateEntry, token).ConfigureAwait(false);
            var current = RequireHistory(phase, GraphTrackedSendPhaseState.CreateMayHaveStarted);
            GraphDraftCreateResponse created;
            try
            {
                await RequireGraphReplayCreationIdentityAsync(settings, accessToken, operation, token).ConfigureAwait(false);
                await RequireTrackedGraphScopesAsync(settings, accessToken, token).ConfigureAwait(false);
                created = await phase.RunCreateAsync(capture =>
                    trackedClient.CreateTrackedDraftAsync(settings, accessToken, draft, capture, token)).ConfigureAwait(false);
            }
            catch (Exception first)
            {
                // A known narrow201 object survives body/response cleanup.
                // Transfer it if possible, but do not Send after a failed
                // encompassing Create task or launder its original failure.
                OperationReplayCompletionFlight.RecordFailure(first);
                if (phase.ObservedDraft is { IsDraft: true } observed &&
                    GraphTrackedSendPhaseInput.IsValidImmutableId(observed.Id))
                {
                    try { await TransferKnownDraftAsync(phase, current, observed, CancellationToken.None); }
                    catch (Exception secondary) { OperationReplayCompletionFlight.RecordFailure(secondary); }
                }
                throw;
            }
            await TransferKnownDraftAsync(phase, current, created, token).ConfigureAwait(false);
            current = RequireHistory(phase, GraphTrackedSendPhaseState.DraftCreated);
            await RequireGraphReplayCreationIdentityAsync(settings, accessToken, operation, token).ConfigureAwait(false);
            await RequireTrackedGraphScopesAsync(settings, accessToken, token).ConfigureAwait(false);
            var beforeSend = current.Graph ?? throw new GraphTrackedSendHeldException();
            var enteringSend = current with { CriticalRevision = Guid.NewGuid().ToString("N"), Graph = beforeSend with
            { State = GraphTrackedSendPhaseState.SendMayHaveStarted, SendGeneration = Guid.NewGuid().ToString("N") } };
            _ = await phase.PublishTransitionAsync(current, enteringSend,
                GraphTrackedSendTransitionPurpose.SendEntry, token).ConfigureAwait(false);
            current = RequireHistory(phase, GraphTrackedSendPhaseState.SendMayHaveStarted);
            var immutableId = current.Graph?.ImmutableId ?? throw new GraphTrackedSendHeldException();
            Exception? sendFailure = null;
            try
            {
                // Both document work and identity/scope observations await;
                // the actual phase also renews the exact physical SQL claim
                // immediately before releasing its retained transport task.
                await RequireGraphReplayCreationIdentityAsync(settings, accessToken, operation, token).ConfigureAwait(false);
                await RequireTrackedGraphScopesAsync(settings, accessToken, token).ConfigureAwait(false);
                _ = await phase.RunSendAsync(capture =>
                    trackedClient.SendTrackedDraftAsync(settings, accessToken, immutableId, capture, token)).ConfigureAwait(false);
            }
            catch (Exception first) { sendFailure = first; OperationReplayCompletionFlight.RecordFailure(first); }
            if (phase.ObservedSend is { } accepted)
            {
                var sendPhase = current.Graph ?? throw new GraphTrackedSendHeldException();
                var acknowledged = current with { CriticalRevision = Guid.NewGuid().ToString("N"), Graph = sendPhase with
                { State = GraphTrackedSendPhaseState.SendAccepted, SendAcceptedAtUtc = accepted.AcceptedAtUtc } };
                _ = await phase.PublishTransitionAsync(current, acknowledged,
                    GraphTrackedSendTransitionPurpose.SendOutcome, CancellationToken.None).ConfigureAwait(false);
                // Exact admitted202 was captured before later cancellation or
                // cleanup. Original queue completion may record that truth;
                // any actual retirement debt remains in the SAME flight.
                return;
            }
            if (sendFailure is not null) ExceptionDispatchInfo.Capture(sendFailure).Throw();
            throw new GraphTrackedSendHeldException();
        }
        finally
        {
            if (decoded is not null)
                foreach (var attachment in decoded.Attachments)
                    if (attachment?.Content is { } bytes) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static async Task TransferKnownDraftAsync(ClaimedGraphTrackedSendPhase phase,
        TrackedSendIntent expected, GraphDraftCreateResponse created, CancellationToken token)
    {
        var prior = expected.Graph ?? throw new GraphTrackedSendHeldException();
        if (created.IsDraft != true || !GraphTrackedSendPhaseInput.IsValidImmutableId(created.Id))
            throw new GraphTrackedSendHeldException();
        var proposed = expected with { CriticalRevision = Guid.NewGuid().ToString("N"), Graph = prior with
        { State = GraphTrackedSendPhaseState.DraftCreated, ImmutableId = created.Id, DraftObservedAtUtc = DateTimeOffset.UtcNow } };
        _ = await phase.PublishTransitionAsync(expected, proposed,
            GraphTrackedSendTransitionPurpose.KnownDraftCustody, token).ConfigureAwait(false);
    }

    private async Task RequireTrackedGraphScopesAsync(GraphAccountSettings settings, string accessToken,
        CancellationToken token)
    {
        if (!await HasTrackedGraphScopesAsync(settings, accessToken, translation: false, token).ConfigureAwait(false))
            throw new GraphTrackedSendHeldException();
    }

    private async Task<bool> HasTrackedGraphScopesAsync(GraphAccountSettings settings, string accessToken,
        bool translation, CancellationToken token)
    {
        if (oauthAccessTokenProvider is not IOAuthAccessTokenScopeObserver observer) return false;
        var actual = await observer.ObserveAccessTokenScopesAsync(
            "microsoft-graph", settings.CredentialSecretName, accessToken, token).ConfigureAwait(false);
        return actual.IsProviderReportedForExactToken && Has("Mail.ReadWrite") &&
            (translation ? Has("User.Read") : Has("Mail.Send"));
        bool Has(string scope) => actual.ReportedScopes.Contains(scope, StringComparer.Ordinal) ||
            actual.ReportedScopes.Contains("https://graph.microsoft.com/" + scope, StringComparer.Ordinal);
    }

    private static TrackedSendIntent RequireHistory(ClaimedGraphTrackedSendPhase phase,
        GraphTrackedSendPhaseState state) => phase.LastKnownHistory is { Graph: { } graph } value && graph.State == state
            ? value : throw new GraphTrackedSendHeldException();

    private static async Task ConfirmTrackedGraphNotEnteredAsync(ClaimedGraphTrackedSendPhase phase,
        CancellationToken token)
    {
        if (phase.LastKnownHistory is not { Graph: { } graph } current) return;
        var target = graph.State switch
        {
            GraphTrackedSendPhaseState.CreateMayHaveStarted when phase.CanConfirmCreateNotEntered => GraphTrackedSendPhaseState.CreateNotEntered,
            GraphTrackedSendPhaseState.SendMayHaveStarted when phase.CanConfirmSendNotEntered => GraphTrackedSendPhaseState.SendNotEntered,
            _ => graph.State
        };
        if (target == graph.State) return;
        var proposed = current with { CriticalRevision = Guid.NewGuid().ToString("N"), Graph = graph with
        { State = target, HoldReason = GraphTrackedSendHoldReason.None } };
        _ = await phase.PublishTransitionAsync(current, proposed,
            GraphTrackedSendTransitionPurpose.ConfirmedNotEntered, token).ConfigureAwait(false);
    }

    private sealed class GraphTrackedSendHeldException(Exception? inner = null) : InvalidOperationException(
        "Reply tracking is held. Review this outgoing email before trying again.", inner);
}
