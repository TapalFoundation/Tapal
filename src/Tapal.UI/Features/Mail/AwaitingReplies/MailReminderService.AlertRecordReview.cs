// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.App.Services;

internal enum MailReplyWatchAlertRecordState
{
    Changed,
    NoLinkedIntent,
    NoRetainedRecord,
    RequestAccepted,
    RequestRejected,
    Indeterminate,
    Held
}

internal sealed record MailReplyWatchAlertRecordReview(
    MailReplyWatch Watch, MailReplyWatchAlertRecordState State);

public sealed partial class MailReminderService
{
    // Explicit local-history review only. An older Doc24 read may migrate under
    // its existing profile owner; no notification is sent and no receipt is
    // created or retired. The live automatic receiver never calls this method.
    internal async Task<MailReplyWatchAlertRecordReview> ReviewReplyWatchAlertRecordAsync(
        MailReplyWatch observed, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(observed);
        var receipts = notificationReceipts;
        if (receipts is null)
            return new(observed, MailReplyWatchAlertRecordState.Held);

        // Match the native handoff and history-removal order: Mail route,
        // then the exact Doc24 owner, then the existing receipt owner. A failed
        // route acquisition or retirement remains on the original action Full;
        // its selected status becomes Held without hiding physical cleanup debt.
        var route = await ReminderSchedulerProcessLease.AcquireAsync(
            configDirectory, ReminderScheduleRoute.Mail, token);
        Exception? readFailure = null;
        try
        {
            return await ReadReplyWatchAlertRecordUnderRouteAsync(observed, receipts, token);
        }
        catch (Exception error)
        {
            readFailure = error;
            throw;
        }
        finally
        {
            try { await route.DisposeAsync(); }
            catch (Exception retirementFailure)
            {
                if (readFailure is not null)
                    throw new AggregateException(
                        "Reply-alert record review and Mail-route retirement both failed.",
                        readFailure, retirementFailure);
                throw;
            }
        }
    }

    private async Task<MailReplyWatchAlertRecordReview> ReadReplyWatchAlertRecordUnderRouteAsync(
        MailReplyWatch observed, NotificationReceiptStore receipts, CancellationToken token)
    {
        var overview = await ReadReplyWatchOverviewAsync(token);
        var watches = overview.Watches.Where(watch => watch.Id == observed.Id).Take(2).ToArray();
        if (watches.Length != 1 ||
            !MailReplyWatchInput.SequenceMatches(watches, [observed]) ||
            watches[0].State != MailReplyWatchState.ReplyObserved)
            return new(observed, MailReplyWatchAlertRecordState.Changed);

        var progress = overview.Progress.Where(item => item.WatchId == observed.Id).Take(2).ToArray();
        if (progress.Length > 1) return new(observed, MailReplyWatchAlertRecordState.Held);
        if (progress.Length == 0 || progress[0].PositiveAlertIntent is null)
            return new(observed, MailReplyWatchAlertRecordState.NoLinkedIntent);
        if (progress[0].PendingReply is not { Applied: true } ||
            !MailReplyWatchProgressInput.Valid(progress[0], watches[0]))
            return new(observed, MailReplyWatchAlertRecordState.Held);

        var key = progress[0].PositiveAlertIntent!.EventKey;
        var identifier = NotificationReceiptStore.ReplyWatchIdentifier(key);
        var fingerprint = NotificationReceiptStore.ReplyWatchEventFingerprint(key);
        var snapshot = await receipts.ReadReplyWatchRecordSnapshotAsync(token);
        if (!snapshot.Present)
            return new(observed, MailReplyWatchAlertRecordState.Held);

        var matching = snapshot.Receipts.Where(receipt =>
            string.Equals(receipt.ScheduleIdentifier, identifier, StringComparison.Ordinal) ||
            string.Equals(receipt.Route, NotificationReceiptStore.ReplyWatchRoute,
                StringComparison.Ordinal) &&
            string.Equals(receipt.EventFingerprint, fingerprint,
                StringComparison.Ordinal)).ToArray();
        if (matching.Length == 0)
            return new(observed, MailReplyWatchAlertRecordState.NoRetainedRecord);
        if (matching.Any(receipt =>
            receipt.Category != NotificationPolicyCategory.FollowUp ||
            !string.Equals(receipt.Route, NotificationReceiptStore.ReplyWatchRoute,
                StringComparison.Ordinal) ||
            !string.Equals(receipt.ScheduleIdentifier, identifier,
                StringComparison.Ordinal) ||
            !string.Equals(receipt.ScheduleGeneration, observed.Version,
                StringComparison.Ordinal) ||
            !string.Equals(receipt.EventFingerprint, fingerprint,
                StringComparison.Ordinal) || receipt.IsUserInitiated ||
            !(receipt.Status == NotificationReceiptStatus.Delivered &&
                  receipt.ReasonCode == NotificationReceiptReasonCode.SavedPolicy ||
              receipt.Status == NotificationReceiptStatus.DeliveryFailed &&
                  receipt.ReasonCode == NotificationReceiptReasonCode.NativeRejected ||
              receipt.Status == NotificationReceiptStatus.Uncertain &&
                  receipt.ReasonCode == NotificationReceiptReasonCode.NativeDisplayUncertain)))
            return new(observed, MailReplyWatchAlertRecordState.Held);

        var accepted = matching.Any(receipt => receipt.Status == NotificationReceiptStatus.Delivered);
        var rejected = matching.Any(receipt => receipt.Status == NotificationReceiptStatus.DeliveryFailed);
        if (accepted && rejected)
            return new(observed, MailReplyWatchAlertRecordState.Held);
        return new(observed, accepted ? MailReplyWatchAlertRecordState.RequestAccepted :
            rejected ? MailReplyWatchAlertRecordState.RequestRejected :
                MailReplyWatchAlertRecordState.Indeterminate);
    }
}
