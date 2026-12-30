using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Data.Store.Sqlite;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private long blockedSenderPreferenceStatusRevision;

    private bool TrySetBlockedSenderPreferenceStatus(
        string copy,
        out long nextRevision,
        Func<bool>? owns = null,
        long? expectedRevision = null,
        string? expectedPreviousCopy = null,
        long? expectedSettingsRevision = null)
    {
        nextRevision = Interlocked.Read(ref blockedSenderPreferenceStatusRevision);
        if (owns?.Invoke() == false) return false;
        if (expectedRevision is { } expected && expected != nextRevision) return false;
        if (expectedSettingsRevision is { } expectedSettings && expectedSettings != senderSettingsStatusRevision) return false;
        if (expectedPreviousCopy is not null &&
            !string.Equals(SenderPreferenceStatus, expectedPreviousCopy, StringComparison.Ordinal))
            return false;

        var reserved = Interlocked.Increment(ref blockedSenderPreferenceStatusRevision);
        SenderPreferenceStatus = copy;
        nextRevision = reserved;
        return owns?.Invoke() != false &&
               Interlocked.Read(ref blockedSenderPreferenceStatusRevision) == reserved &&
               string.Equals(SenderPreferenceStatus, copy, StringComparison.Ordinal);
    }

    private sealed record BlockedSenderCleanupOutcome(
        int Completed,
        int HeldImapMoves,
        int UnconfirmedMoves,
        bool BacklogRefreshNeedsReview,
        string? ImapHoldMessage);

    [RelayCommand]
    private async Task ApplyBlockedSendersAsync()
    {
        await Task.CompletedTask;
        if (blockedSenderApplyConfirmationInFlight)
        {
            _ = TrySetBlockedSenderPreferenceStatus("Blocked sender cleanup confirmation is still being checked.", out _);
            StatusText = "Blocked sender cleanup confirmation in progress";
            return;
        }

        var blocked = BlockedSenderEmails();
        if (blocked.Count == 0)
        {
            _ = TrySetBlockedSenderPreferenceStatus("No blocked senders to apply.", out _);
            StatusText = "No blocked senders";
            IsBlockedSenderApplyConfirmationOpen = false;
            NotifyMailSafetyChanged();
            return;
        }

        var targets = BlockedSenderCleanupTargets(blocked);
        if (targets.Length == 0)
        {
            _ = TrySetBlockedSenderPreferenceStatus(
                "Blocked senders saved for future mail. No loaded messages from blocked senders are currently visible to move to Junk.",
                out _);
            StatusText = "No blocked sender cleanup targets";
            IsBlockedSenderApplyConfirmationOpen = false;
            NotifyMailSafetyChanged();
            return;
        }

        if (!CanMutateMessages(targets))
        {
            IsBlockedSenderApplyConfirmationOpen = false;
            _ = TrySetBlockedSenderPreferenceStatus(StatusText, out _);
            NotifyMailSafetyChanged();
            return;
        }

        blockedSenderApplyReviewedEmails = blocked.OrderBy(email => email, StringComparer.OrdinalIgnoreCase).ToArray();
        blockedSenderApplyReviewedTargets = CaptureBlockedSenderCleanupTargetIdentities(targets);
        blockedSenderApplyReviewVersion++;
        IsBlockedSenderApplyConfirmationOpen = true;
        _ = TrySetBlockedSenderPreferenceStatus(
            "Review blocked sender cleanup before moving current mail to Junk.",
            out _);
        StatusText = "Blocked sender cleanup preview ready";
        NotifyMailSafetyChanged();
    }

    [RelayCommand]
    private async Task ConfirmApplyBlockedSendersAsync()
    {
        if (!IsBlockedSenderApplyConfirmationOpen)
        {
            _ = TrySetBlockedSenderPreferenceStatus(
                "Review blocked sender cleanup before confirming a current-mail move.",
                out _);
            StatusText = "Blocked sender cleanup review required";
            return;
        }
        if (blockedSenderApplyConfirmationInFlight)
        {
            _ = TrySetBlockedSenderPreferenceStatus(
                "Blocked sender cleanup confirmation is already being checked.",
                out _);
            StatusText = "Blocked sender cleanup confirmation in progress";
            return;
        }

        var blocked = BlockedSenderEmails();
        var targets = BlockedSenderCleanupTargets(blocked);
        if (blocked.Count == 0 || targets.Length == 0)
        {
            IsBlockedSenderApplyConfirmationOpen = false;
            _ = TrySetBlockedSenderPreferenceStatus(
                blocked.Count == 0
                    ? "No blocked senders to apply."
                    : "No loaded messages from blocked senders are currently visible to move to Junk.",
                out _);
            StatusText = "Blocked sender cleanup skipped";
            NotifyMailSafetyChanged();
            return;
        }

        if (!CanMutateMessages(targets))
        {
            IsBlockedSenderApplyConfirmationOpen = false;
            _ = TrySetBlockedSenderPreferenceStatus(StatusText, out _);
            NotifyMailSafetyChanged();
            return;
        }
        if (!IsBlockedSenderCleanupReviewCurrent(blocked, targets))
        {
            InvalidateBlockedSenderCleanupReview();
            return;
        }

        var reviewVersion = blockedSenderApplyReviewVersion;
        blockedSenderApplyConfirmationInFlight = true;
        var cleanupActor = statusPresentationActor;
        ActorResultPublicationHandoff? cleanupHandoff = null;
        if (cleanupActor is { IsHeadless: false } live && live.IsCurrentActor)
        {
            cleanupHandoff = ActorResultPublicationHandoff.ForCurrentLiveActor(live);
        }
        else if (cleanupActor is { IsHeadless: true } headless && headless.IsCurrentActor &&
                 mcpHeadlessHost is { } host && ReferenceEquals(host.Binding, headless))
        {
            cleanupHandoff = ActorResultPublicationHandoff.ForHeadlessHost(host);
        }

        bool OwnsCleanupPublication() =>
            !disposed &&
            !Volatile.Read(ref startupShutdownRequested) &&
            ReferenceEquals(statusPresentationActor, cleanupActor) &&
            (cleanupActor is null || cleanupActor.IsCurrentActor);

        async Task<bool> PublishCleanupOnActorAsync(Action action)
        {
            if (disposed || Volatile.Read(ref startupShutdownRequested) ||
                !ReferenceEquals(statusPresentationActor, cleanupActor))
            {
                return false;
            }
            if (cleanupActor is null || cleanupActor.IsCurrentActor)
            {
                action();
                return true;
            }
            if (cleanupHandoff is null)
            {
                return false;
            }

            StatusActorSubmission submission;
            try
            {
                submission = cleanupHandoff.TrySubmit(() =>
                {
                    if (!disposed && !Volatile.Read(ref startupShutdownRequested) &&
                        ReferenceEquals(statusPresentationActor, cleanupActor))
                    {
                        action();
                    }
                });
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                return false;
            }

            if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
            {
                return false;
            }

            try
            {
                return await submission.Receipt.Settlement == StatusActorTurnOutcome.Completed;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                return false;
            }
        }

        try
        {
            IReadOnlyList<MailFolder> folders;
            try
            {
                folders = await queryService.ListFoldersAsync(null, CancellationToken.None);
            }
            finally
            {
                blockedSenderApplyConfirmationInFlight = false;
            }

            var admitted = false;
            await PublishCleanupOnActorAsync(() =>
            {
                if (!OwnsCleanupPublication())
                {
                    return;
                }

                if (!IsBlockedSenderApplyConfirmationOpen || reviewVersion != blockedSenderApplyReviewVersion)
                {
                    // A cancel or replacement review while folders were loading cannot authorize these captured targets.
                    return;
                }
                var currentBlocked = BlockedSenderEmails();
                var currentTargets = BlockedSenderCleanupTargets(currentBlocked);
                if (!IsBlockedSenderCleanupReviewCurrent(currentBlocked, currentTargets) ||
                    !IsBlockedSenderCleanupReviewCurrent(blocked, targets))
                {
                    InvalidateBlockedSenderCleanupReview();
                    return;
                }
                if (!CanMutateMessages(targets))
                {
                    blockedSenderApplyReviewVersion++;
                    IsBlockedSenderApplyConfirmationOpen = false;
                    _ = TrySetBlockedSenderPreferenceStatus(StatusText, out _, OwnsCleanupPublication);
                    NotifyMailSafetyChanged();
                    return;
                }

                blockedSenderApplyReviewVersion++;
                IsBlockedSenderApplyConfirmationOpen = false;
                blockedSenderApplyReviewedEmails = null;
                blockedSenderApplyReviewedTargets = null;
                NotifyMailSafetyChanged();
                BeginBulkAction("Blocked sender cleanup", targets.Length);
                admitted = true;
            });

            if (!admitted)
            {
                return;
            }

            var completed = 0;
            var heldImapMoves = 0;
            var unconfirmedMoves = 0;
            var backlogRefreshNeedsReview = false;
            string? imapHoldMessage = null;
            foreach (var row in targets)
            {
                var destination = folders.FirstOrDefault(folder =>
                    folder.AccountId == row.AccountId &&
                    folder.Kind == WellKnownFolder.Junk);
                if (destination is null)
                {
                    continue;
                }

                var accountFolders = folders.Where(folder => folder.AccountId == row.AccountId).ToArray();
                try
                {
                    var queued = await MoveRowToFolderAsync(row, destination, accountFolders, "Blocked sender cleanup");
                    completed++;
                    if (queued.BacklogRefreshNeedsReview)
                        backlogRefreshNeedsReview = true;
                    await PublishCleanupOnActorAsync(() =>
                    {
                        try
                        {
                            if (OwnsCleanupPublication())
                                UpdateBulkAction("Blocked sender cleanup", completed, targets.Length);
                        }
                        catch (Exception error) when (error is not OutOfMemoryException)
                        {
                            // Progress callback failure must not discard the acknowledged move.
                        }
                    });
                }
                catch (ImapQueuedMoveNeedsReviewException exception)
                {
                    heldImapMoves++;
                    imapHoldMessage = exception.Message;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    unconfirmedMoves++;
                }
            }

            var outcome = new BlockedSenderCleanupOutcome(
                completed, heldImapMoves, unconfirmedMoves, backlogRefreshNeedsReview, imapHoldMessage);
            var cleanupSummary = outcome.HeldImapMoves > 0
                ? $"Moved {outcome.Completed} loaded message(s) to Junk; {outcome.HeldImapMoves} IMAP move(s) held. {outcome.ImapHoldMessage}"
                : $"Moved {outcome.Completed} loaded message(s) from blocked senders to Junk.";
            if (outcome.UnconfirmedMoves > 0)
                cleanupSummary = $"{cleanupSummary} {outcome.UnconfirmedMoves} move outcome(s) could not be confirmed.";
            if (outcome.BacklogRefreshNeedsReview)
                cleanupSummary = $"{cleanupSummary} Sync backlog needs review.";

            var initialHeadline = outcome.HeldImapMoves > 0 || outcome.UnconfirmedMoves > 0 || outcome.BacklogRefreshNeedsReview
                ? cleanupSummary
                : "Blocked sender cleanup complete";

            var headlinePublished = false;
            var preferenceStatusPublished = false;
            var bulkStatusPublished = false;
            long publishedHeadlineRevision = Interlocked.Read(ref forwardStatusAssignmentVersion);
            long publishedPreferenceStatusRevision = Interlocked.Read(ref blockedSenderPreferenceStatusRevision);
            long publishedSettingsStatusRevision = senderSettingsStatusRevision;
            long publishedBulkStatusRevision = Interlocked.Read(ref bulkActionStatusStorageRevision);
            await PublishCleanupOnActorAsync(() =>
            {
                if (!OwnsCleanupPublication())
                {
                    return;
                }

                try { _ = NotifyMessageUndoChanged(OwnsCleanupPublication); }
                catch (Exception error) when (error is not OutOfMemoryException) { }
                try
                {
                    if (OwnsCleanupPublication())
                        CompleteBulkAction("Blocked sender cleanup", outcome.Completed, targets.Length, undoAvailable: outcome.Completed > 0);
                }
                catch (Exception error) when (error is not OutOfMemoryException) { }

                publishedBulkStatusRevision = Interlocked.Read(ref bulkActionStatusStorageRevision);
                if (OwnsCleanupPublication())
                {
                    try
                    {
                        preferenceStatusPublished = TrySetBlockedSenderPreferenceStatus(
                            cleanupSummary,
                            out publishedPreferenceStatusRevision,
                            OwnsCleanupPublication);
                        publishedSettingsStatusRevision = senderSettingsStatusRevision;
                    }
                    catch (Exception error) when (error is not OutOfMemoryException) { }
                }
                if (outcome.HeldImapMoves > 0 || outcome.UnconfirmedMoves > 0 || outcome.BacklogRefreshNeedsReview)
                {
                    try
                    {
                        if (TrySetOriginalMoveBulkStatus(cleanupSummary, OwnsCleanupPublication))
                        {
                            bulkStatusPublished = true;
                            publishedBulkStatusRevision = Interlocked.Read(ref bulkActionStatusStorageRevision);
                        }
                    }
                    catch (Exception error) when (error is not OutOfMemoryException) { }
                }

                var preHeadlineRevision = Interlocked.Read(ref forwardStatusAssignmentVersion);
                publishedHeadlineRevision = preHeadlineRevision;
                if (OwnsCleanupPublication())
                {
                    try
                    {
                        headlinePublished = SetStatusText(
                            initialHeadline,
                            assignment => assignment == preHeadlineRevision + 1 && OwnsCleanupPublication());
                        if (headlinePublished)
                            publishedHeadlineRevision = Interlocked.Read(ref forwardStatusAssignmentVersion);
                    }
                    catch (Exception error) when (error is not OutOfMemoryException) { }
                }

                try { NotifyMailSafetyChanged(OwnsCleanupPublication); }
                catch (Exception error) when (error is not OutOfMemoryException) { }
            });

            Task<bool>? reloadTask = null;
            await PublishCleanupOnActorAsync(() =>
            {
                if (OwnsCleanupPublication())
                {
                    reloadTask = LoadFoldersAndMessagesAsync(
                        CancellationToken.None, mayPublishHeadline: () => false);
                }
            });

            var refreshVerified = false;
            if (reloadTask is not null)
            {
                try
                {
                    refreshVerified = await reloadTask;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    refreshVerified = false;
                }
            }

            if (!refreshVerified)
            {
                var viewUnconfirmedSummary = $"{cleanupSummary} Refresh mail to confirm the updated view.";
                await PublishCleanupOnActorAsync(() =>
                {
                    if (!OwnsCleanupPublication())
                    {
                        return;
                    }

                    bool OwnsPostRefreshHeadline() =>
                        OwnsCleanupPublication() &&
                        (!headlinePublished ||
                         Interlocked.Read(ref forwardStatusAssignmentVersion) == publishedHeadlineRevision);

                    bool OwnsPostRefreshPreferenceStatus() =>
                        OwnsPostRefreshHeadline() &&
                        (!preferenceStatusPublished ||
                         (Interlocked.Read(ref blockedSenderPreferenceStatusRevision) == publishedPreferenceStatusRevision &&
                          senderSettingsStatusRevision == publishedSettingsStatusRevision &&
                          string.Equals(SenderPreferenceStatus, cleanupSummary, StringComparison.Ordinal)));

                    bool OwnsPostRefreshBulkStatus() =>
                        OwnsPostRefreshHeadline() &&
                        (!bulkStatusPublished ||
                         Interlocked.Read(ref bulkActionStatusStorageRevision) == publishedBulkStatusRevision);

                    try
                    {
                        if (OwnsPostRefreshPreferenceStatus())
                            _ = TrySetBlockedSenderPreferenceStatus(
                                viewUnconfirmedSummary,
                                out _,
                                OwnsPostRefreshPreferenceStatus,
                                expectedRevision: publishedPreferenceStatusRevision,
                                expectedPreviousCopy: preferenceStatusPublished ? cleanupSummary : null,
                                expectedSettingsRevision: publishedSettingsStatusRevision);
                    }
                    catch (Exception error) when (error is not OutOfMemoryException) { }

                    try
                    {
                        _ = TrySetOriginalMoveBulkStatus(viewUnconfirmedSummary, OwnsPostRefreshBulkStatus);
                    }
                    catch (Exception error) when (error is not OutOfMemoryException) { }

                    var refreshHeadlineBaseline = Interlocked.Read(ref forwardStatusAssignmentVersion);
                    try
                    {
                        if (OwnsPostRefreshHeadline())
                        {
                            _ = SetStatusText(
                                viewUnconfirmedSummary,
                                assignment => assignment == refreshHeadlineBaseline + 1 &&
                                              OwnsCleanupPublication() &&
                                              (!headlinePublished || assignment == publishedHeadlineRevision + 1));
                        }
                    }
                    catch (Exception error) when (error is not OutOfMemoryException) { }
                });
            }
        }
        finally
        {
            if (cleanupHandoff is not null)
            {
                await cleanupHandoff.CloseAdmission();
            }
        }
    }

    [RelayCommand]
    private void CancelApplyBlockedSenders()
    {
        if (!IsBlockedSenderApplyConfirmationOpen)
        {
            return;
        }

        blockedSenderApplyReviewVersion++;
        IsBlockedSenderApplyConfirmationOpen = false;
        blockedSenderApplyReviewedEmails = null;
        blockedSenderApplyReviewedTargets = null;
        _ = TrySetBlockedSenderPreferenceStatus(
            "Blocked sender cleanup canceled. Future blocked-sender preferences remain saved.",
            out _);
        StatusText = "Blocked sender cleanup canceled";
        NotifyMailSafetyChanged();
    }

    private HashSet<string> BlockedSenderEmails() =>
        SenderPreferences
            .Where(preference => preference.Kind == nameof(SenderPreferenceKind.Blocked))
            .Select(preference => preference.EmailAddress)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private MessageRowViewModel[] BlockedSenderCleanupTargets(ISet<string> blocked) =>
        blocked.Count == 0
            ? []
            : Messages
                .Where(message => blocked.Contains(SenderPreferenceService.NormalizeEmail(message.Sender)))
                .ToArray();

    private static BlockedSenderCleanupTargetIdentity[] CaptureBlockedSenderCleanupTargetIdentities(
        IEnumerable<MessageRowViewModel> targets) =>
        targets
            .Select(row => new BlockedSenderCleanupTargetIdentity(
                row.AccountId,
                row.Id,
                row.FolderId,
                SenderPreferenceService.NormalizeEmail(row.Sender)))
            .OrderBy(identity => identity.AccountId, StringComparer.Ordinal)
            .ThenBy(identity => identity.MessageId, StringComparer.Ordinal)
            .ThenBy(identity => identity.FolderId, StringComparer.Ordinal)
            .ThenBy(identity => identity.SenderEmail, StringComparer.Ordinal)
            .ToArray();

    private bool IsBlockedSenderCleanupReviewCurrent(ISet<string> blocked, MessageRowViewModel[] targets) =>
        blockedSenderApplyReviewedEmails is not null &&
        blockedSenderApplyReviewedTargets is not null &&
        blocked.OrderBy(email => email, StringComparer.OrdinalIgnoreCase)
            .SequenceEqual(blockedSenderApplyReviewedEmails, StringComparer.OrdinalIgnoreCase) &&
        CaptureBlockedSenderCleanupTargetIdentities(targets)
            .SequenceEqual(blockedSenderApplyReviewedTargets);

    private void InvalidateBlockedSenderCleanupReview()
    {
        blockedSenderApplyReviewVersion++;
        IsBlockedSenderApplyConfirmationOpen = false;
        blockedSenderApplyReviewedEmails = null;
        blockedSenderApplyReviewedTargets = null;
        _ = TrySetBlockedSenderPreferenceStatus(
            "Blocked sender cleanup targets or sender preferences changed. Review the current mail again before confirming.",
            out _);
        StatusText = "Blocked sender cleanup review changed";
        NotifyMailSafetyChanged();
    }
}
