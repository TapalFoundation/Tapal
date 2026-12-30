// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using CommunityToolkit.Mvvm.ComponentModel;
using Tapal.App.Services;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    [ObservableProperty]
    private bool trackRepliesAfterSend;
    private long trackRepliesIntentRevision;
    public string TrackRepliesAfterSendLabel => ShellLocalization["mail.awaiting.send-opt-in"].Text;
    public string TrackRepliesAfterSendHelp => ShellLocalization["mail.awaiting.send-opt-in.help"].Text;

    partial void OnTrackRepliesAfterSendChanged(bool value)
    {
        Interlocked.Increment(ref trackRepliesIntentRevision);
        InvalidateComposerSendReview();
    }

    // A confirmed lower cancellation remains confirmed if optional local
    // tracking retirement fails. The retained pending record then stays
    // visible for review; it cannot create or retry a Send.
    private Task<bool> SettlePendingSentAfterKnownCancellationAsync(
        string operationId, QueueCreationIdentity identity) =>
        SettlePendingSentAfterKnownCancellationCoreAsync(operationId, identity.AccountId, identity);

    // The captured marker is tracking-choice DATA, not a new cancellation or
    // document-retirement grant. A missing SQL row cannot erase schema5 opt-in.
    private async Task<bool> SettlePendingSentAfterKnownCancellationAsync(
        ComposerRecoverySnapshot? capturedOrigin)
    {
        try
        {
            if (capturedOrigin is null ||
                (capturedOrigin.PreparedSend ?? capturedOrigin.PreparedScheduledSend?.Operation) is not { } original ||
                original.CreationIdentity is not { } identity) return false;
            ComposerRecoveryCodec.ValidateOperation(original, CancellationToken.None);
            ComposerRecoveryCodec.ValidateTrackingRepresentation(capturedOrigin, CancellationToken.None);
            var marked = QueuedOutboundPayloadAdmission.Admit(original, CancellationToken.None) ==
                QueuedOutboundPayloadShape.TrackedSend;
            if (marked && capturedOrigin.SchemaVersion < 5) return false;
            var originalMarkedChoice = capturedOrigin.SchemaVersion >= 5 &&
                (capturedOrigin.TrackRepliesForPreparedSend || marked);
            return await SettlePendingSentAfterKnownCancellationCoreAsync(original.Id,
                original.AccountId, identity, originalMarkedChoice);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { _ = error; return false; }
    }

    private async Task<bool> SettlePendingSentAfterKnownCancellationAsync(
        string operationId, string accountId)
    {
        try
        {
            // A summary has no creation identity. Re-read the exact cancelled
            // held row before using its immutable original identity to retire
            // an optional pending request.
            var exact = await localStore.GetPreparedSendAsync(operationId, CancellationToken.None);
            if (exact?.Id != operationId || exact.AccountId != accountId ||
                exact.Kind != MessageOperationKind.Send || exact.QueueStatus != "cancelled") return false;
            if (QueuedOutboundPayloadAdmission.Admit(exact, CancellationToken.None) == QueuedOutboundPayloadShape.TrackedSend)
                return await mailReminderService.MarkKnownCancelledTrackedSendIntentAsync(exact, CancellationToken.None);
            if (exact.CreationIdentity is { } identity)
                return await SettlePendingSentAfterKnownCancellationCoreAsync(operationId, accountId, identity);
            var records = await mailReminderService.ListPendingSentWatchesAsync(CancellationToken.None);
            return !records.Any(item => item.OperationId == operationId);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { _ = error; return false; }
    }

    private async Task<bool> SettlePendingSentAfterKnownCancellationCoreAsync(
        string operationId, string accountId, QueueCreationIdentity identity,
        bool originalMarkedChoice = false)
    {
        try
        {
            // New marked requests carry a durable whole-payload choice. Only
            // the exact lower cancelled prepared row can retire that choice;
            // a missing legacy optional receipt must not stand in for it.
            var exact = await localStore.GetPreparedSendAsync(operationId, CancellationToken.None);
            if (exact is not null && QueuedOutboundPayloadAdmission.Admit(exact, CancellationToken.None) ==
                QueuedOutboundPayloadShape.TrackedSend)
            {
                if (exact.Id != operationId || exact.AccountId != accountId ||
                    exact.CreationIdentity != identity || exact.QueueStatus != "cancelled") return false;
                return await mailReminderService.MarkKnownCancelledTrackedSendIntentAsync(exact, CancellationToken.None);
            }
            // No full new marked history may be reported retired from a
            // missing/unreceived/mismatched queue row. The original Send may
            // already be known cancelled; its tracking request needs review.
            if (originalMarkedChoice) return false;
            var records = await mailReminderService.ListPendingSentWatchesAsync(CancellationToken.None);
            var matching = records.SingleOrDefault(item => item.OperationId == operationId);
            if (matching?.Tracked is not null) return false;
            // Ordinary sends have no opt-in receipt. An exact prepared receipt
            // requires a real retirement; any conflicting later state remains
            // visible for review after the lower cancellation.
            if (matching is null) return true;
            if (matching.CreationIdentity.AccountId != accountId ||
                matching.CreationIdentity != identity) return false;
            if (matching.State is MailReplyWatchPendingSentState.Cancelled or
                MailReplyWatchPendingSentState.Stopped)
                return true;
            if (matching.State != MailReplyWatchPendingSentState.Prepared) return false;
            return await mailReminderService.MarkKnownCancelledPendingSentWatchAsync(
                operationId, matching.CreationIdentity, CancellationToken.None);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _ = error;
            return false;
        }
    }
}
