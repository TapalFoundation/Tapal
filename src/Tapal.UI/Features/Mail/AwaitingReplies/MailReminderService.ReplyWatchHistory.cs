// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.App.Services;

internal enum MailReplyWatchHistoryRemovalResult { Removed, Changed, UnresolvedReplyCheck, RouteUnavailable }

public sealed partial class MailReminderService
{
    // Ordinary history removal cannot discard an unresolved reply-write receipt.
    internal Task<MailReplyWatchHistoryRemovalResult> RemoveTerminalReplyWatchAsync(MailReplyWatch observed,
        Func<bool> current, MailReplyWatchMutationObservation observation,
        CancellationToken token) =>
        RemoveTerminalReplyWatchCoreAsync(observed, null, current, observation, token);

    // This separate informed choice discards only the exact terminal watch and
    // its observed local uncertainty. It does not settle or replay the earlier
    // reply write, verify delivery, or establish that no reply arrived.
    internal Task<MailReplyWatchHistoryRemovalResult> RemoveTerminalReplyWatchWithUnresolvedReplyAsync(
        MailReplyWatch observed, MailReplyWatchProgress observedProgress, Func<bool> current,
        MailReplyWatchMutationObservation observation, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(observedProgress);
        return RemoveTerminalReplyWatchCoreAsync(observed, observedProgress, current, observation, token);
    }

    private async Task<MailReplyWatchHistoryRemovalResult> RemoveTerminalReplyWatchCoreAsync(
        MailReplyWatch observed, MailReplyWatchProgress? observedProgress, Func<bool> current,
        MailReplyWatchMutationObservation observation, CancellationToken token)
    {
        // The native Mail route is taken before any new profile/document writer.
        // A positive alert holds this same route through its device result, so
        // deleting the watch cannot overtake an already admitted native entry.
        ReminderSchedulerProcessLease? acquired = null;
        if (notificationReceipts is not null)
        {
            try
            {
                acquired = await ReminderSchedulerProcessLease.AcquireAsync(
                    configDirectory, ReminderScheduleRoute.Mail, token);
            }
            catch (Exception error) when (error is TimeoutException or UnauthorizedAccessException or
                PlatformNotSupportedException or System.Security.SecurityException ||
                error is OperationCanceledException && token.IsCancellationRequested)
            {
                // No document writer or native effect was entered by this action.
                return MailReplyWatchHistoryRemovalResult.RouteUnavailable;
            }
        }
        await using var route = acquired;
        string? exactAlertEvent = null;
        var result = await ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this,
            () => WithMailReminderDocumentAsync(async document =>
            {
                if (!current() || !MailReplyWatchInput.Valid(observed) ||
                    observed.State == MailReplyWatchState.Waiting)
                    return MailReplyWatchHistoryRemovalResult.Changed;
                if (observedProgress is not null &&
                    (observedProgress.PendingReply is not { Applied: false } ||
                     !MailReplyWatchProgressInput.Valid(observedProgress, observed)))
                    return MailReplyWatchHistoryRemovalResult.Changed;
                var whole = await document.ReadAsync(token);
                if (!current()) return MailReplyWatchHistoryRemovalResult.Changed;
                var replyWatches = RequireReplyWatchRecords(whole);
                var matches = replyWatches.Where(watch =>
                    watch.Id == observed.Id && watch.Version == observed.Version).Take(2).ToArray();
                if (matches.Length != 1 || matches[0].State == MailReplyWatchState.Waiting ||
                    !MailReplyWatchInput.SequenceMatches(matches, [observed]))
                    return MailReplyWatchHistoryRemovalResult.Changed;
                var replyProgress = RequireReplyWatchProgressRecords(whole);
                if (observedProgress is not null)
                {
                    var progressMatches = replyProgress.Where(progress =>
                        progress.WatchId == observed.Id).Take(2).ToArray();
                    // Cancel/Complete may have changed the terminal watch version
                    // while its unapplied receipt still names the original one.
                    // Compare the entire captured receipt instead of rebasing it.
                    if (progressMatches.Length != 1 || progressMatches[0] != observedProgress)
                        return MailReplyWatchHistoryRemovalResult.Changed;
                }
                else if (replyProgress.Any(progress => progress.WatchId == observed.Id &&
                    progress.PendingReply is { Applied: false }))
                    return MailReplyWatchHistoryRemovalResult.UnresolvedReplyCheck;
                var retainedWatches = replyWatches.Where(watch => watch.Id != observed.Id).ToArray();
                var retainedProgress = replyProgress.Where(progress =>
                    progress.WatchId != observed.Id).ToArray();
                exactAlertEvent = replyProgress.SingleOrDefault(progress =>
                    progress.WatchId == observed.Id)?.PositiveAlertIntent?.EventKey;
                if (!current()) return MailReplyWatchHistoryRemovalResult.Changed;
                // One existing whole-document publication preserves reminders,
                // pending Sent receipts and both fair cursors. Exact readback
                // and original lease/retirement determine this removal's result.
                await document.WriteReplyWatchStateAsync(retainedWatches, retainedProgress,
                    whole.ReplyWatchLastVisitedId!, token,
                    MailReplyWatchPublicationPurpose.ReplyWatches);
                return MailReplyWatchHistoryRemovalResult.Removed;
            }, token, observation), token, observation.ProfileSettlement);
        // The original watch deletion and its full document retirement returned
        // before the matching protected native-attempt receipts may be removed.
        if (result == MailReplyWatchHistoryRemovalResult.Removed && exactAlertEvent is not null &&
            notificationReceipts is not null &&
            !await notificationReceipts.RetireReplyWatchAttemptAsync(
                exactAlertEvent, observed.Version, token))
            throw new InvalidOperationException("Reply-watch history was removed, but its native attempt receipt remains held.");
        return result;
    }
}
