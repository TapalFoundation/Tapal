// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;
using Tapal.Core.Contracts;

namespace Tapal.App.Services;

public sealed partial class MailReminderService : IProviderTrackedSendIntentAdmission
{
    Task<bool> IProviderTrackedSendIntentAdmission.HasOriginalTrackedSendAdmissionAsync(
        QueuedMailOperation operation, CancellationToken token) => HasOriginalTrackedSendAdmissionAsync(operation, token);

    // The original authenticated Doc11 marker/path is held by the caller over
    // this whole observed operation and precedes the first queue INSERT.
    internal Task<bool> PrepareTrackedSendIntentAsync(QueuedMailOperation operation,
        Func<bool> originalCurrent, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(originalCurrent);
        var identity = operation.CreationIdentity;
        if (identity is null) return Task.FromResult(false);
        var witness = TrackedSendOperationPayloads.CaptureWitness(operation, identity.ProviderKind, token);
        var proposed = new TrackedSendIntent(operation.Id, witness.CorrelationId, 1,
            Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"),
            identity, DateTimeOffset.UtcNow, witness.Utf8Length, witness.Sha256,
            TrackedSendWatchState.Prepared, null,
            identity.ProviderKind == MailProviderKind.MicrosoftGraph
                ? new(GraphTrackedSendPhaseState.Prepared, null, null, null, null, null,
                    null, null, null, GraphTrackedSendHoldReason.None)
                : null, SentCheckOrder: 0);
        if (!TrackedSendIntentInput.Valid(proposed)) return Task.FromResult(false);
        return ProfileDocumentMutationOwnership.RunAsync(this, () => WithMailReminderDocumentAsync(async document =>
        {
            var whole = await document.ReadAsync(token);
            if (!originalCurrent()) return false;
            var records = RequireTrackedSendRecords(whole);
            var prior = records.SingleOrDefault(item => item.OperationId == proposed.OperationId);
            if (prior is not null) return SameTrackedRequest(prior, proposed) &&
                (prior.WatchState is TrackedSendWatchState.Prepared or TrackedSendWatchState.Stopped) &&
                (prior.Graph is null || prior.Graph.State == GraphTrackedSendPhaseState.Prepared);
            var watches = RequireReplyWatchRecords(whole);
            if (whole.PendingSentWatches!.Any(item => item.OperationId == proposed.OperationId || item.WatchId == proposed.WatchId) ||
                watches.Any(item => item.Id == proposed.WatchId)) return false;
            if (watches.Count >= MailReplyWatchInput.MaximumWatches)
            { pendingSentCapacityHold |= PendingSentCapacityHold.WatchLimit; return false; }
            var next = records.Append(proposed).ToArray();
            if (!originalCurrent()) return false;
            var written = await document.TryWriteTrackedSendStateAsync(next, token);
            if (written) pendingSentCapacityHold = PendingSentCapacityHold.None;
            else pendingSentCapacityHold |= PendingSentCapacityHold.PendingCapacity;
            return written;
        }, token), token);
    }

    // Missing current marked history is a refusal, never an ordinary untracked
    // Send. This accepts only the original complete outer payload witness.
    internal Task<bool> HasOriginalTrackedSendAdmissionAsync(QueuedMailOperation operation,
        CancellationToken token)
    {
        var identity = operation.CreationIdentity;
        if (identity is null) return Task.FromResult(false);
        var witness = TrackedSendOperationPayloads.CaptureWitness(operation, identity.ProviderKind, token);
        return ProfileDocumentMutationOwnership.RunAsync(this, () => WithMailReminderDocumentAsync(async document =>
        {
            var records = RequireTrackedSendRecords(await document.ReadAsync(token));
            var original = records.SingleOrDefault(item => item.OperationId == operation.Id);
            return original is not null && original.CreationIdentity == identity &&
                original.CorrelationId == witness.CorrelationId && original.MarkerVersion == 1 &&
                original.RequestUtf8Length == witness.Utf8Length && original.RequestSha256 == witness.Sha256 &&
                (original.WatchState is TrackedSendWatchState.Prepared or TrackedSendWatchState.Stopped) &&
                (original.Graph is null ? original.GmailResponseMessageId is null :
                    original.Graph.State == GraphTrackedSendPhaseState.Prepared);
        }, token), token);
    }

    // A known local cancelled row can withdraw the optional watch; it never
    // erases a critical draft/send result or claims provider cancellation.
    internal Task<bool> MarkKnownCancelledTrackedSendIntentAsync(QueuedMailOperation cancelled,
        CancellationToken token)
    {
        if (cancelled.QueueStatus != "cancelled" || cancelled.CreationIdentity is not { } identity)
            return Task.FromResult(false);
        var witness = TrackedSendOperationPayloads.CaptureWitness(cancelled, identity.ProviderKind, token);
        return ProfileDocumentMutationOwnership.RunAsync(this, () => WithMailReminderDocumentAsync(async document =>
        {
            var whole = await document.ReadAsync(token);
            var records = RequireTrackedSendRecords(whole);
            var original = records.SingleOrDefault(item => item.OperationId == cancelled.Id);
            if (original is null || original.CreationIdentity != identity ||
                original.CorrelationId != witness.CorrelationId ||
                original.RequestUtf8Length != witness.Utf8Length || original.RequestSha256 != witness.Sha256)
                return false;
            if (original.WatchState is TrackedSendWatchState.Cancelled or TrackedSendWatchState.Stopped) return true;
            if (original.WatchState != TrackedSendWatchState.Prepared) return false;
            var changed = original with { WatchRevision = Guid.NewGuid().ToString("N"), WatchState = TrackedSendWatchState.Cancelled };
            return await document.TryWriteTrackedSendStateAsync(records.Select(item =>
                item.OperationId == original.OperationId ? changed : item).ToArray(), token);
        }, token), token);
    }

    private Task<bool> ObserveTrackedGmailSendResponseAsync(QueuedMailOperation operation,
        string responseId, CancellationToken token)
    {
        var witness = TrackedSendOperationPayloads.CaptureWitness(operation, MailProviderKind.Gmail, token);
        return ProfileDocumentMutationOwnership.RunAsync(this, () => WithMailReminderDocumentAsync(async document =>
        {
            var records = RequireTrackedSendRecords(await document.ReadAsync(token));
            var original = records.SingleOrDefault(item => item.OperationId == operation.Id);
            if (original is null || original.Graph is not null || original.CreationIdentity != operation.CreationIdentity ||
                original.CorrelationId != witness.CorrelationId || original.RequestUtf8Length != witness.Utf8Length ||
                original.RequestSha256 != witness.Sha256) return false;
            if (original.GmailResponseMessageId == responseId) return true;
            if (original.GmailResponseMessageId is not null || original.WatchState is not
                (TrackedSendWatchState.Prepared or TrackedSendWatchState.Stopped)) return false;
            var candidate = original with { CriticalRevision = Guid.NewGuid().ToString("N"), GmailResponseMessageId = responseId };
            // Preserve a concurrent optional Stop. A response candidate never
            // revokes it or claims a unique complete local Sent source.
            return await document.TryWriteTrackedSendStateAsync(records.Select(item =>
                item.OperationId == original.OperationId ? candidate : item).ToArray(), token);
        }, token), token);
    }

    private static bool SameTrackedRequest(TrackedSendIntent actual, TrackedSendIntent expected) =>
        actual.OperationId == expected.OperationId && actual.CorrelationId == expected.CorrelationId &&
        actual.MarkerVersion == expected.MarkerVersion && actual.CreationIdentity == expected.CreationIdentity &&
        actual.RequestUtf8Length == expected.RequestUtf8Length && actual.RequestSha256 == expected.RequestSha256;

    private static IReadOnlyList<TrackedSendIntent> RequireTrackedSendRecords(MailReminderDocument whole) =>
        whole.TrackedSendIntents ?? throw new InvalidDataException(
            "The normalized tracked-send collection is absent. Existing history was retained.");
}
