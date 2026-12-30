// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public sealed partial class MailReminderService
{
    private static IReadOnlyList<MailReplyWatchSendRequest> ProjectSendRequests(MailReminderDocument whole) =>
        Array.AsReadOnly(RequirePendingSentRecords(whole).Select(MailReplyWatchSendRequest.From)
            .Concat(RequireTrackedSendRecords(whole).Select(MailReplyWatchSendRequest.From))
            .OrderBy(item => item.RequestedAtUtc).ThenBy(item => item.OperationId, StringComparer.Ordinal).ToArray());

    internal Task<PendingSentStopResult> StopPendingSentWatchAsync(MailReplyWatchSendRequest expected,
        Func<bool> current, MailReplyWatchMutationObservation observation, CancellationToken token)
    {
        if (expected.Legacy is { } legacy) return StopPendingSentWatchAsync(legacy, current, observation, token);
        var tracked = expected.Tracked ?? throw new InvalidDataException("The original tracking request is absent.");
        return ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this, () => WithMailReminderDocumentAsync(async document =>
        {
            if (!current()) return PendingSentStopResult.Changed;
            var records = RequireTrackedSendRecords(await document.ReadAsync(token));
            if (!current()) return PendingSentStopResult.Changed;
            var actual = records.SingleOrDefault(item => item.OperationId == tracked.OperationId);
            if (actual is not null && SameTrackedRequest(actual, tracked) &&
                actual.WatchId == tracked.WatchId && actual.WatchState == TrackedSendWatchState.Activated)
                return PendingSentStopResult.WatchAlreadyActive;
            // An in-flight provider phase may advance independently. Only the
            // original optional choice is withdrawn; carry its CURRENT phase.
            if (actual is null || !SameTrackedRequest(actual, tracked) || actual.WatchId != tracked.WatchId ||
                actual.WatchRevision != tracked.WatchRevision || actual.WatchState is not
                    (TrackedSendWatchState.Prepared or TrackedSendWatchState.ManualReview))
                return PendingSentStopResult.Changed;
            var stopped = actual with { WatchRevision = Guid.NewGuid().ToString("N"), WatchState = TrackedSendWatchState.Stopped };
            if (!current()) return PendingSentStopResult.Changed;
            var written = await document.TryWriteTrackedSendStateAsync(records.Select(item =>
                item.OperationId == actual.OperationId ? stopped : item).ToArray(), token,
                MailReplyWatchPublicationPurpose.PendingSentState);
            if (!written) pendingSentCapacityHold |= PendingSentCapacityHold.PendingCapacity;
            return written ? PendingSentStopResult.Stopped : PendingSentStopResult.CapacityHeld;
        }, token, observation), token, observation.ProfileSettlement);
    }

    internal Task<bool> RemoveTerminalPendingSentWatchAsync(MailReplyWatchSendRequest expected,
        Func<Task<bool>> current, MailReplyWatchMutationObservation observation, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (expected.Legacy is { } legacy) return RemoveTerminalPendingSentWatchAsync(legacy, current, observation, token);
        var tracked = expected.Tracked ?? throw new InvalidDataException("The original tracking request is absent.");
        if (tracked.CreationIdentity.ProviderKind == MailProviderKind.MicrosoftGraph)
            throw new InvalidOperationException("Sending history needs its original account exclusion.");
        return ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this, () => WithMailReminderDocumentAsync(async document =>
        {
            if (!await AdmitOriginalAsync(current, observation) || !expected.CanRemoveHistory) return false;
            var records = RequireTrackedSendRecords(await document.ReadAsync(token));
            if (!await AdmitOriginalAsync(current, observation) || !records.Any(item => item == tracked)) return false;
            // Original inactive Doc11 proof is held by the existing caller
            // through this entire conditional publication and retirement.
            var next = records.Where(item => item.OperationId != tracked.OperationId).ToArray();
            if (!await AdmitOriginalAsync(current, observation)) return false;
            var written = await document.TryWriteTrackedSendStateAsync(next, token,
                MailReplyWatchPublicationPurpose.PendingSentState);
            if (!written) pendingSentCapacityHold |= PendingSentCapacityHold.PendingCapacity;
            return written;
        }, token, observation), token, observation.ProfileSettlement);
    }
    private Task<TrackedSendHistoryRemovalCandidate> RemoveDataHistoryAsync(
        TrackedSendHistoryRemovalRequest request,MailReplyWatchMutationObservation observation,CancellationToken token) =>
        ProfileDocumentMutationOwnership.RunObservedAsync(this,()=>WithMailReminderDocumentAsync(async document=>
        {
            if (!await AdmitOriginalAsync(request.AdmitAsync,observation)) return request.RetainCandidate(false);
            var whole=await document.ReadAsync(token);
            if (!await AdmitOriginalAsync(request.AdmitAsync,observation)) return request.RetainCandidate(false);
            var records=RequireTrackedSendRecords(whole);
            if (!records.Any(item=>item==request.Expected)) return request.RetainCandidate(false);
            if (!await AdmitOriginalAsync(request.AdmitAsync,observation)) return request.RetainCandidate(false);
            var next=records.Where(item=>item.OperationId!=request.Expected.OperationId).ToArray();
            var written=await document.TryWriteTrackedSendStateAsync(next,token,
                MailReplyWatchPublicationPurpose.PendingSentState);
            if (!written) pendingSentCapacityHold |= PendingSentCapacityHold.PendingCapacity;
            // Same original request retains the actual result before later
            // document/profile retirement or UI reporting can fail.
            return request.RetainCandidate(written);
        },token,observation),token,observation.ProfileSettlement);

    internal Task<bool> AdvancePendingSentCursorAsync(MailReplyWatchSendRequest expected, CancellationToken token)
    {
        if (expected.Legacy is { } legacy) return AdvancePendingSentCursorAsync(legacy, token);
        var tracked = expected.Tracked ?? throw new InvalidDataException("The original tracking request is absent.");
        return ProfileDocumentMutationOwnership.RunAsync(this, () => WithMailReminderDocumentAsync(async document =>
        {
            var whole = await document.ReadAsync(token);
            var records = RequireTrackedSendRecords(whole);
            if (!records.Any(item => item == tracked)) return false;
            if (whole.PendingSentLastVisitedOperationId == tracked.OperationId) return true;
            var written = await document.TryWriteTrackedSendStateAsync(records, token,
                MailReplyWatchPublicationPurpose.PendingSentState, tracked.OperationId);
            if (!written) pendingSentCapacityHold |= PendingSentCapacityHold.PendingCapacity;
            return written;
        }, token), token);
    }

    internal Task<bool> MarkPendingSentManualReviewAsync(MailReplyWatchSendRequest expected, CancellationToken token)
    {
        if (expected.Legacy is { } legacy) return MarkPendingSentManualReviewAsync(legacy, token);
        var tracked = expected.Tracked ?? throw new InvalidDataException("The original tracking request is absent.");
        return ProfileDocumentMutationOwnership.RunAsync(this, () => WithMailReminderDocumentAsync(async document =>
        {
            var records = RequireTrackedSendRecords(await document.ReadAsync(token));
            if (tracked.WatchState != TrackedSendWatchState.Prepared || !records.Any(item => item == tracked)) return false;
            var held = tracked with { WatchRevision = Guid.NewGuid().ToString("N"), WatchState = TrackedSendWatchState.ManualReview };
            return await document.TryWriteTrackedSendStateAsync(records.Select(item =>
                item.OperationId == tracked.OperationId ? held : item).ToArray(), token,
                MailReplyWatchPublicationPurpose.PendingSentState);
        }, token), token);
    }

    internal Task<TrackedSendIntent?> TakeNextGraphSentCheckAsync(QueueCreationIdentity originalAccount,
        IReadOnlySet<string> excluded, Func<Task<bool>> originalCurrent,
        MailReplyWatchMutationObservation observation, CancellationToken token)
    {
        if (excluded.Count > 8) throw new ArgumentException("The Sent check budget is invalid.");
        var omitted = excluded.ToHashSet(StringComparer.Ordinal);
        return ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this,
            () => WithMailReminderDocumentAsync<TrackedSendIntent?>(async document =>
            {
                if (!await AdmitOriginalAsync(originalCurrent, observation)) return null;
                var records = RequireTrackedSendRecords(await document.ReadAsync(token));
                if (!await AdmitOriginalAsync(originalCurrent, observation)) return null;
                var selected = records.Where(item => item.CreationIdentity == originalAccount &&
                    item.Graph?.State == GraphTrackedSendPhaseState.SendAccepted &&
                    item.WatchState == TrackedSendWatchState.Prepared && !omitted.Contains(item.OperationId))
                    .OrderBy(item => item.SentCheckOrder).ThenBy(item => item.OperationId, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (selected is null) return null;
                var highest = records.Max(item => item.SentCheckOrder);
                if (highest >= TrackedSendIntent.MaximumSentCheckOrder)
                { pendingSentCapacityHold |= PendingSentCapacityHold.PendingCapacity; return null; }
                var visited = selected with { SentCheckOrder = checked(highest + 1) };
                if (!await AdmitOriginalAsync(originalCurrent, observation)) return null;
                var written = await document.TryWriteTrackedSendStateAsync(records.Select(item =>
                    item.OperationId == selected.OperationId ? visited : item).ToArray(), token,
                    MailReplyWatchPublicationPurpose.PendingSentState);
                if (!written)
                { pendingSentCapacityHold |= PendingSentCapacityHold.PendingCapacity; return null; }
                return visited; // Returned only after the actual observed operation retires.
            }, token, observation), token, observation.ProfileSettlement);
    }

}
