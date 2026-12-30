// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public sealed partial class MailReminderService : IProviderGmailSendResponseObserver
{
    internal enum PendingSentStopResult { Stopped, Changed, WatchAlreadyActive, CapacityHeld }
    [Flags]
    private enum PendingSentCapacityHold { None = 0, WatchLimit = 1, PendingCapacity = 2 }
    private volatile PendingSentCapacityHold pendingSentCapacityHold;
    private bool pendingSentAdmissionHeld => pendingSentCapacityHold != PendingSentCapacityHold.None;
    internal sealed record PendingSentWorkSnapshot(
        IReadOnlyList<MailReplyWatchSendRequest> Records, string? LastVisitedOperationId);

    Task IProviderGmailSendResponseObserver.ObserveGmailSendResponseAsync(QueuedMailOperation operation,
        string providerMessageId, CancellationToken token) =>
        ObserveGmailSendResponseAsync(operation, providerMessageId, token);

    // ReadAsync validates current documents and normalizes supported legacy state.
    // Missing records here are an invariant failure, never an empty history.
    private static IReadOnlyList<MailReplyWatchPendingSent> RequirePendingSentRecords(
        MailReminderDocument document) => document.PendingSentWatches ??
        throw new InvalidDataException(
            "The normalized pending sent-watch document has no pending collection. Existing data was retained.");

    // The caller holds the authenticated original Doc11 marker and its path
    // through this full Doc24 admission, before the original queue INSERT.
    // A failed or uncertain document write holds that Send for review.
    internal Task<bool> PreparePendingSentWatchAsync(string operationId,
        QueueCreationIdentity creationIdentity, Func<bool> originalCurrent, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(originalCurrent);
        var proposed = new MailReplyWatchPendingSent(operationId, Guid.NewGuid().ToString("N"),
            Guid.NewGuid().ToString("N"), creationIdentity, DateTimeOffset.UtcNow,
            MailReplyWatchPendingSentState.Prepared, null);
        if (!MailReplyWatchPendingSentInput.Valid(proposed)) return Task.FromResult(false);
        return ProfileDocumentMutationOwnership.RunAsync(this, () => WithMailReminderDocumentAsync(async document =>
        {
            var whole = await document.ReadAsync(token);
            if (!originalCurrent()) return false;
            var pendingSentWatches = RequirePendingSentRecords(whole);
            var prior = pendingSentWatches.SingleOrDefault(item => item.OperationId == operationId);
            if (prior is not null) return prior.CreationIdentity == creationIdentity &&
                prior.State is (MailReplyWatchPendingSentState.Prepared or MailReplyWatchPendingSentState.Stopped);
            if (whole.ReplyWatches!.Any(item => item.Id == proposed.WatchId)) return false;
            if (whole.ReplyWatches!.Count >= MailReplyWatchInput.MaximumWatches)
            { pendingSentCapacityHold |= PendingSentCapacityHold.WatchLimit; return false; }
            // Every receipt is a same-operation no-reenrollment witness while
            // the original marker can still admit a first Send queue effect.
            // Terminal history leaves only through explicit removal under an
            // independently held inactive original Doc11 marker.
            var pending = pendingSentWatches.Append(proposed).ToArray();
            if (!originalCurrent()) return false;
            var written = pending.Length <= MailReplyWatchPendingSentInput.MaximumRecords &&
                await document.TryWritePendingSentStateAsync(pending, token);
            if (written) pendingSentCapacityHold = PendingSentCapacityHold.None;
            else pendingSentCapacityHold |= PendingSentCapacityHold.PendingCapacity;
            return written;
        }, token), token);
    }

    // The caller must be the actual Gmail provider response path. This records
    // a response candidate, never a Sent message or successful reply watch.
    internal Task<bool> ObserveGmailSendResponseAsync(QueuedMailOperation operation,
        string providerMessageId, CancellationToken token)
    {
        if (operation.Kind != MessageOperationKind.Send || operation.CreationIdentity is not { } identity ||
            identity.ProviderKind != MailProviderKind.Gmail ||
            !MailReplyWatchInput.Text(providerMessageId, 4096)) return Task.FromResult(false);
        if (QueuedOutboundPayloadAdmission.Admit(operation, token) == QueuedOutboundPayloadShape.TrackedSend)
            return ObserveTrackedGmailSendResponseAsync(operation, providerMessageId, token);
        return ProfileDocumentMutationOwnership.RunAsync(this, () => WithMailReminderDocumentAsync(async document =>
        {
            var whole = await document.ReadAsync(token);
            var pendingSentWatches = RequirePendingSentRecords(whole);
            var actual = pendingSentWatches.SingleOrDefault(item => item.OperationId == operation.Id &&
                item.CreationIdentity == identity);
            if (actual is null) return false; // No explicit opt-in for this original send.
            if (actual.State == MailReplyWatchPendingSentState.ResponseObserved &&
                actual.GmailResponseMessageId == providerMessageId) return true;
            if (actual.State != MailReplyWatchPendingSentState.Prepared) return false;
            var next = actual with { Version = Guid.NewGuid().ToString("N"),
                State = MailReplyWatchPendingSentState.ResponseObserved,
                GmailResponseMessageId = providerMessageId };
            var pending = pendingSentWatches.Select(item => item.OperationId == actual.OperationId ? next : item).ToArray();
            var written = await document.TryWritePendingSentStateAsync(pending, token);
            return written;
        }, token), token);
    }

    // A user may withdraw only optional tracking while the original scheduled
    // Send is still between preparation and its first queue INSERT. Both
    // states preserve that exact original admission; neither is Sent proof.
    internal Task<bool> HasOriginalPendingSentAdmissionAsync(string operationId,
        QueueCreationIdentity creationIdentity, CancellationToken token) =>
        ProfileDocumentMutationOwnership.RunAsync(this, () => WithMailReminderDocumentAsync(async document =>
        {
            var whole = await document.ReadAsync(token);
            return whole.PendingSentWatches!.Any(item => item.OperationId == operationId &&
                item.CreationIdentity == creationIdentity &&
                item.State is MailReplyWatchPendingSentState.Prepared or
                    MailReplyWatchPendingSentState.Stopped);
        }, token), token);

    internal Task<IReadOnlyList<MailReplyWatchSendRequest>> ListPendingSentWatchesAsync(CancellationToken token)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => WithMailReminderDocumentAsync(async document =>
            ProjectSendRequests(await document.ReadAsync(token)), token), token);

    internal Task<PendingSentWorkSnapshot> ReadPendingSentWorkSnapshotAsync(CancellationToken token)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => WithMailReminderDocumentAsync(async document =>
        {
            var whole = await document.ReadAsync(token);
            return new PendingSentWorkSnapshot(ProjectSendRequests(whole),
                whole.PendingSentLastVisitedOperationId);
        }, token), token);

    internal Task<bool> AdvancePendingSentCursorAsync(MailReplyWatchPendingSent expected,
        CancellationToken token)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => WithMailReminderDocumentAsync(async document =>
        {
            var whole = await document.ReadAsync(token);
            var pendingSentWatches = RequirePendingSentRecords(whole);
            if (!pendingSentWatches.Any(item => item.OperationId == expected.OperationId &&
                item.Version == expected.Version && item == expected)) return false;
            if (whole.PendingSentLastVisitedOperationId == expected.OperationId) return true;
            var written = await document.TryWritePendingSentStateAsync(pendingSentWatches,
                expected.OperationId, token);
            if (!written) pendingSentCapacityHold |= PendingSentCapacityHold.PendingCapacity;
            return written;
        }, token), token);

    // Only a known exact cancelled queue row may call this. A partially entered
    // or uncertain Send must keep its pending record for explicit review.
    internal Task<bool> MarkKnownCancelledPendingSentWatchAsync(string operationId,
        QueueCreationIdentity creationIdentity, CancellationToken token) =>
        ProfileDocumentMutationOwnership.RunAsync(this, () => WithMailReminderDocumentAsync(async document =>
        {
            var whole = await document.ReadAsync(token);
            var pendingSentWatches = RequirePendingSentRecords(whole);
            var actual = pendingSentWatches.SingleOrDefault(item => item.OperationId == operationId &&
                item.CreationIdentity == creationIdentity && item.State == MailReplyWatchPendingSentState.Prepared);
            if (actual is null) return false;
            var next = actual with { Version = Guid.NewGuid().ToString("N"), State = MailReplyWatchPendingSentState.Cancelled };
            var pending = pendingSentWatches.Select(item => item.OperationId == operationId ? next : item).ToArray();
            var written = await document.TryWritePendingSentStateAsync(pending, token);
            return written;
        }, token), token);

    internal Task<bool> MarkPendingSentManualReviewAsync(MailReplyWatchPendingSent expected,
        CancellationToken token) =>
        ProfileDocumentMutationOwnership.RunAsync(this, () => WithMailReminderDocumentAsync(async document =>
        {
            var whole = await document.ReadAsync(token);
            var pendingSentWatches = RequirePendingSentRecords(whole);
            var actual = pendingSentWatches.SingleOrDefault(item =>
                item.OperationId == expected.OperationId && item.Version == expected.Version &&
                item == expected && item.State == MailReplyWatchPendingSentState.ResponseObserved);
            if (actual is null) return false;
            var changed = actual with { Version = Guid.NewGuid().ToString("N"),
                State = MailReplyWatchPendingSentState.ManualReview };
            var pending = pendingSentWatches.Select(item =>
                item.OperationId == actual.OperationId ? changed : item).ToArray();
            var written = await document.TryWritePendingSentStateAsync(pending, token);
            return written;
        }, token), token);

    // Local tracking withdrawal never touches the queue or Gmail. The exact
    // full-row/version CAS is serialized with provider response and activation
    // by the same Doc24 gate. Keep a response candidate when one exists.
    internal Task<PendingSentStopResult> StopPendingSentWatchAsync(
        MailReplyWatchPendingSent expected, Func<bool> current,
        MailReplyWatchMutationObservation observation, CancellationToken token) =>
        ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this, () => WithMailReminderDocumentAsync(async document =>
        {
            ArgumentNullException.ThrowIfNull(current);
            if (!current() || !MailReplyWatchPendingSentInput.Valid(expected) ||
                expected.State is not (MailReplyWatchPendingSentState.Prepared or
                    MailReplyWatchPendingSentState.ResponseObserved or
                    MailReplyWatchPendingSentState.ManualReview))
                return PendingSentStopResult.Changed;
            var whole = await document.ReadAsync(token);
            if (!current()) return PendingSentStopResult.Changed;
            var pendingSentWatches = RequirePendingSentRecords(whole);
            var actual = pendingSentWatches.SingleOrDefault(item =>
                item.OperationId == expected.OperationId);
            if (actual?.State == MailReplyWatchPendingSentState.Activated &&
                actual.CreationIdentity == expected.CreationIdentity && actual.WatchId == expected.WatchId)
                return PendingSentStopResult.WatchAlreadyActive;
            if (actual is null || actual.Version != expected.Version || actual != expected)
                return PendingSentStopResult.Changed;
            var stopped = actual with { Version = Guid.NewGuid().ToString("N"),
                State = MailReplyWatchPendingSentState.Stopped };
            var pending = pendingSentWatches.Select(item =>
                item.OperationId == actual.OperationId ? stopped : item).ToArray();
            if (!current()) return PendingSentStopResult.Changed;
            var written = await document.TryWritePendingSentStateAsync(pending, token);
            if (!written) pendingSentCapacityHold |= PendingSentCapacityHold.PendingCapacity;
            return written ? PendingSentStopResult.Stopped : PendingSentStopResult.CapacityHeld;
        }, token, observation), token, observation.ProfileSettlement);

    // Called only while the original Doc11 path/lifecycle owner has proved the
    // exact original Send marker inactive and retains that proof through this
    // entire Doc24 mutation. Deletion is explicit; no receipt is pruned.
    // An Activated receipt's separate reply watch/progress is preserved.
    internal Task<bool> RemoveTerminalPendingSentWatchAsync(
        MailReplyWatchPendingSent expected, Func<Task<bool>> current,
        MailReplyWatchMutationObservation observation, CancellationToken token) =>
        ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this, () => WithMailReminderDocumentAsync(async document =>
        {
            ArgumentNullException.ThrowIfNull(current);
            if (!await AdmitOriginalAsync(current, observation) || !MailReplyWatchPendingSentInput.Valid(expected) ||
                expected.State is not (MailReplyWatchPendingSentState.Stopped or
                    MailReplyWatchPendingSentState.Activated or
                    MailReplyWatchPendingSentState.Cancelled)) return false;
            var whole = await document.ReadAsync(token);
            if (!await AdmitOriginalAsync(current, observation)) return false;
            var pendingSentWatches = RequirePendingSentRecords(whole);
            var actual = pendingSentWatches.SingleOrDefault(item =>
                item.OperationId == expected.OperationId);
            if (actual is null || actual.Version != expected.Version || actual != expected) return false;
            var retained = pendingSentWatches.Where(item =>
                item.OperationId != expected.OperationId).ToArray();
            if (!await AdmitOriginalAsync(current, observation)) return false;
            var written = await document.TryWritePendingSentStateAsync(retained, token);
            if (!written) pendingSentCapacityHold |= PendingSentCapacityHold.PendingCapacity;
            return written;
        }, token, observation), token, observation.ProfileSettlement);

    // The caller supplies a current queue-completion + unique complete local
    // Sent/raw admission, and must retain it across every await below. The
    // actual watch and activation state commit in ONE authenticated document.
    internal Task<MailReplyWatchWriteResult> ActivateObservedSentWatchAsync(
        MailReplyWatchPendingSent observed, MailReplyWatchSource source,
        string accountName, string subject, IMailSourceLifetimeVerificationService verifier,
        Func<Task<bool>> originalAdmission, MailReplyWatchMutationObservation observation,
        CancellationToken token) =>
        ActivateObservedSentWatchAsync(MailReplyWatchSendRequest.From(observed), source, accountName, subject,
            verifier, originalAdmission, observation, token);

    internal Task<MailReplyWatchWriteResult> ActivateObservedSentWatchAsync(
        MailReplyWatchSendRequest observed, MailReplyWatchSource source,
        string accountName, string subject, IMailSourceLifetimeVerificationService verifier,
        Func<Task<bool>> originalAdmission, MailReplyWatchMutationObservation observation,
        CancellationToken token) =>
        ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this, () => WithMailReminderDocumentAsync(async document =>
        {
            if (observed.State != MailReplyWatchPendingSentState.ResponseObserved ||
                !MailReplyWatchInput.Source(source) ||
                source.Claim.AccountId != observed.CreationIdentity.AccountId ||
                source.Claim.AccountIncarnationId != observed.CreationIdentity.AccountIncarnationId ||
                !await AdmitOriginalAsync(originalAdmission, observation)) return new MailReplyWatchWriteResult(false, null);
            var whole = await document.ReadAsync(token);
            var pendingSentWatches = RequirePendingSentRecords(whole);
            var actual = ProjectSendRequests(whole).SingleOrDefault(item => item.OperationId == observed.OperationId &&
                item.Version == observed.Version && item == observed);
            if (actual is null) return new(false, null);
            if (whole.ReplyWatches!.Count >= MailReplyWatchInput.MaximumWatches)
            { pendingSentCapacityHold |= PendingSentCapacityHold.WatchLimit; return new(false, null) { CapacityHeld = true }; }
            if (
                whole.ReplyWatches.Any(item => item.Id == actual.WatchId ||
                    item.State == MailReplyWatchState.Waiting && item.Source.Claim == source.Claim))
                return new(false, null);
            var verified = await verifier.VerifyMailSourceLifetimeAsync(source.Claim, token);
            if (verified.Status != MailSourceLifetimeVerificationStatus.Verified ||
                !await AdmitOriginalAsync(originalAdmission, observation)) return new(false, null);
            var now = DateTimeOffset.UtcNow;
            var watch = new MailReplyWatch(actual.WatchId, Guid.NewGuid().ToString("N"),
                MailReplyWatchMode.ReplyArrival, MailReplyWatchState.Waiting, null,
                now, now, accountName, subject, source, null);
            if (!MailReplyWatchInput.Valid(watch)) return new(false, null);
            var watches = whole.ReplyWatches.Append(watch).ToArray();
            var pending = pendingSentWatches;
            var tracked = RequireTrackedSendRecords(whole);
            if (actual.Legacy is { } legacy)
                pending = pendingSentWatches.Select(item => item.OperationId == legacy.OperationId
                    ? legacy with { Version = Guid.NewGuid().ToString("N"), State = MailReplyWatchPendingSentState.Activated }
                    : item).ToArray();
            else if (actual.Tracked is { } original)
            {
                var activated = original with { WatchRevision = Guid.NewGuid().ToString("N"), WatchState = TrackedSendWatchState.Activated };
                if (original.Graph is { State: GraphTrackedSendPhaseState.SendAccepted } graph)
                    activated = activated with { CriticalRevision = Guid.NewGuid().ToString("N"),
                        Graph = graph with { State = GraphTrackedSendPhaseState.SentObserved } };
                tracked = tracked.Select(item => item.OperationId == original.OperationId ? activated : item).ToArray();
            }
            else return new(false, null);
            if (!await AdmitOriginalAsync(originalAdmission, observation)) return new(false, null);
            if (!await document.TryWriteReplyWatchStateWithPendingAsync(watches, pending, token, tracked))
            {
                pendingSentCapacityHold |= PendingSentCapacityHold.PendingCapacity;
                return new(false, null) { CapacityHeld = true };
            }
            return new(true, watch);
        }, token, observation), token, observation.ProfileSettlement);
}
