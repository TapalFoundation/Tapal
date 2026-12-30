using System.Security.Cryptography;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Effect truth is retained outside the Files row/view receipt. A route
    // change, failed post-sync read, or later action cannot turn an admitted
    // provider/queued effect into an alleged no-op. The coordinator also owns
    // the account's durable sync-health timeline.
    internal sealed record FilesOriginalSyncEffectReceipt(
        long AdmissionRevision, string AccountId,
        string AccountIncarnationId, string MessageId,
        string MessageLocalIncarnationToken, string AttachmentId,
        string AttachmentRowIncarnationToken, DateTimeOffset AdmittedAtUtc,
        DateTimeOffset? SettledAtUtc, OriginalAccountSyncResult? Result);

    private readonly object filesOriginalSyncEffectsGate = new();
    private readonly List<FilesOriginalSyncEffectReceipt> filesOriginalSyncEffects = new();
    private long filesOriginalSyncEffectAdmissionRevision;

    internal IReadOnlyList<FilesOriginalSyncEffectReceipt>
        CaptureFilesOriginalSyncEffectReceipts()
    {
        lock (filesOriginalSyncEffectsGate)
            return filesOriginalSyncEffects.ToArray();
    }

    private long RecordFilesOriginalSyncAdmission(FilesSurfaceRowTicket ticket)
    {
        var revision = Interlocked.Increment(ref filesOriginalSyncEffectAdmissionRevision);
        var item = ticket.Item;
        var receipt = new FilesOriginalSyncEffectReceipt(revision,
            item.AccountId, item.AccountIncarnationId!, item.MessageId,
            item.SourceMessageLocalIncarnationToken!, item.Attachment.Id,
            item.AttachmentRowIncarnationToken!, DateTimeOffset.UtcNow,
            null, null);
        lock (filesOriginalSyncEffectsGate)
        {
            // Row work admits at most eight in-flight operations. Retain all
            // unsettled receipts and the latest settled history without an
            // unbounded VM lifetime list.
            while (filesOriginalSyncEffects.Count >= 64)
            {
                var oldestSettled = filesOriginalSyncEffects.FindIndex(
                    static observed => observed.Result is not null);
                if (oldestSettled < 0)
                    throw new InvalidOperationException(
                        "Too many unconfirmed original-account sync effects.");
                filesOriginalSyncEffects.RemoveAt(oldestSettled);
            }
            filesOriginalSyncEffects.Add(receipt);
        }
        return revision;
    }

    private void RecordFilesOriginalSyncResult(
        long admissionRevision, OriginalAccountSyncResult result)
    {
        lock (filesOriginalSyncEffectsGate)
        {
            var index = filesOriginalSyncEffects.FindIndex(
                observed => observed.AdmissionRevision == admissionRevision);
            if (index < 0)
                throw new InvalidOperationException(
                    "The admitted original-account sync effect was not retained.");
            filesOriginalSyncEffects[index] = filesOriginalSyncEffects[index] with
            {
                SettledAtUtc = DateTimeOffset.UtcNow,
                Result = result
            };
        }
    }

    private sealed record ArmedFilesRecovery(
        FilesSurfaceRowTicket Ticket, OriginalAccountSyncClaim Claim,
        long RowIntent, long GlobalIntent);

    private ArmedFilesRecovery? filesArmedRecovery;
    private long filesRecoveryIntent;
    private int filesRecoverySynchronousTransitionDepth;

    private async Task HandleFilesRecoveryAsync(
        AttachmentMemoryItemViewModel row, AttachmentViewModel attachment)
    {
        // A synchronous observer of the first-click disclosure or button label
        // cannot provide the independent second user activation.
        if (filesRecoverySynchronousTransitionDepth != 0 ||
            statusPresentationActor is not { IsCurrentActor: true } ||
            CaptureFilesSurfaceRowTicket(row) is not { } current ||
            !ReferenceEquals(row.AttachmentActions, attachment)) return;

        var prior = filesArmedRecovery;
        var confirming = prior is not null &&
            prior.GlobalIntent == Volatile.Read(ref filesRecoveryIntent) &&
            ReferenceEquals(prior.Ticket.Row, row) &&
            ReferenceEquals(prior.Ticket.Item, current.Item) &&
            row.OwnsRecoverAction(prior.RowIntent) &&
            OwnsFilesSurfaceRowTicket(prior.Ticket) &&
            attachment.IsRecoveryConfirmationArmed;
        var headline = CaptureFilesActionHeadline();
        var globalIntent = Interlocked.Increment(ref filesRecoveryIntent);
        var rowIntent = row.ReserveRecoverAction();
        bool OwnsAction() => globalIntent == Volatile.Read(ref filesRecoveryIntent) &&
            row.OwnsRecoverAction(rowIntent);

        // Invalidating the prior arm is synchronous. If a different visible row
        // starts recovery, its button cannot leave the old row saying Confirm.
        filesRecoverySynchronousTransitionDepth++;
        try
        {
            filesArmedRecovery = null;
            if (prior is not null && !confirming)
            {
                var cleared = prior.Ticket.Row.AttachmentActions
                    .TrySetRecoveryConfirmationOwned(false, static () => true);
                if (cleared.NotificationFault is not null &&
                    OwnsFilesSurfaceRowTicket(prior.Ticket))
                {
                    HoldFilesRowPresentationAfterFault(prior.Ticket);
                    return;
                }
            }
            if (!confirming && attachment.IsRecoveryConfirmationArmed)
            {
                var clearedCurrent = attachment.TrySetRecoveryConfirmationOwned(
                    false, () => OwnsAction() && OwnsFilesSurfaceRowTicket(current));
                if (!clearedCurrent.Confirmed)
                {
                    if (clearedCurrent.NotificationFault is not null &&
                        OwnsFilesSurfaceRowTicket(current))
                        HoldFilesRowPresentationAfterFault(current);
                    return;
                }
            }
            if (confirming)
            {
                var disarmed = attachment.TrySetRecoveryConfirmationOwned(false,
                    () => OwnsAction() && OwnsFilesSurfaceRowTicket(current));
                if (!disarmed.Confirmed)
                {
                    if (disarmed.NotificationFault is not null &&
                        OwnsFilesSurfaceRowTicket(current))
                        HoldFilesRowPresentationAfterFault(current);
                    return;
                }
            }
        }
        finally { filesRecoverySynchronousTransitionDepth--; }

        if (confirming)
            await RunConfirmedFilesRecoveryAsync(
                current, prior!.Claim, row, attachment, OwnsAction, headline);
        else
            await PrepareFilesRecoveryConfirmationAsync(
                row, attachment, OwnsAction, rowIntent, globalIntent, headline);
    }

    private async Task PrepareFilesRecoveryConfirmationAsync(
        AttachmentMemoryItemViewModel row, AttachmentViewModel attachment,
        Func<bool> ownsAction, long rowIntent, long globalIntent,
        FilesActionHeadlineTicket headline)
    {
        var (ticket, registration) = await VerifyFilesRowActionAsync(
            row, attachment, ownsAction);
        if (ticket is null || registration is null) return;
        using (registration)
        {
            var closeToken = filesRowActionWork.CloseToken;
            var local = await ReadVerifiedFilesBytesAsync(ticket, closeToken);
            if (local.Bytes is not null) CryptographicOperations.ZeroMemory(local.Bytes);
            if (!ownsAction()) return;
            if (local.Outcome == FilesBytesOutcome.Blocked)
            {
                await PublishBlockedFilesRecoveryAsync(ticket, row, attachment,
                    local.Safety.CurrentInspectionDetail, ownsAction, headline,
                    "The original attachment is blocked by content safety inspection. No provider sync was started.");
                return;
            }
            if (local.Outcome == FilesBytesOutcome.Held)
            {
                _ = await ReportFilesRowContentHoldAsync(ticket, attachment,
                    "recover", ownsAction, headline);
                return;
            }
            if (local.Outcome == FilesBytesOutcome.Allowed)
            {
                _ = await PublishFilesRecoveryCopyAsync(ticket, attachment,
                    ownsAction, headline,
                    "The original attachment is already available locally and passed content inspection. Preview or save it now.",
                    "Attachment already available");
                return;
            }

            if (syncCoordinator is not BackgroundSyncCoordinator originalSync)
            {
                _ = await PublishFilesRecoveryCopyAsync(ticket, attachment,
                    ownsAction, headline,
                    "The original-account sync capability is unavailable here. No provider work was started.",
                    "Account sync unavailable");
                return;
            }

            OriginalAccountSyncClaim? claim;
            try
            {
                // The first user action captures the original account lifetime
                // before any confirmation is presented. The claim is retained
                // unchanged for the second action and rechecked at writer lease.
                claim = await originalSync.CaptureOriginalAccountSyncClaimAsync(
                    ticket.Item.AccountId, ticket.Item.AccountIncarnationId!, closeToken);
            }
            catch (OperationCanceledException) when (closeToken.IsCancellationRequested)
            { return; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Files recovery claim held: {error.GetType().Name}");
                claim = null;
            }
            if (!ownsAction()) return;
            if (claim is null ||
                !await VerifyCurrentFilesSourceAsync(ticket, closeToken))
            {
                _ = await PublishFilesRecoveryCopyAsync(ticket, attachment,
                    ownsAction, headline,
                    "The original account, its configuration, or this attachment source could not be confirmed. No provider work was started. Refresh Files and review the account before retrying.",
                    "Original account needs review");
                return;
            }

            _ = await PublishFilesRowActionAdmissionAsync(ticket, closeToken,
                () =>
                {
                    bool Owns() => ownsAction() && OwnsFilesSurfaceRowTicket(ticket);
                    if (!Owns()) return;
                    filesRecoverySynchronousTransitionDepth++;
                    try
                    {
                        const string disclosure =
                            "Content is missing. Confirm to start a full sync of this original account. It may replay queued provider actions; it is not an attachment-only or read-only download.";
                        var status = attachment.TrySetPreviewStatusOwned(disclosure, Owns);
                        if (status.NotificationFault is { } statusFault) throw statusFault;
                        if (!status.Confirmed || !Owns()) return;
                        var armed = attachment.TrySetRecoveryConfirmationOwned(true, Owns);
                        if (armed.NotificationFault is { } armFault) throw armFault;
                        if (!armed.Confirmed || !Owns()) return;
                        filesArmedRecovery = new ArmedFilesRecovery(
                            ticket, claim, rowIntent, globalIntent);
                        if (Owns() && TrySetFilesActionFeedback(
                                headline, disclosure, Owns) && Owns())
                            TrySetFilesActionHeadline(headline,
                                "Full account sync confirmation required", Owns);
                    }
                    finally { filesRecoverySynchronousTransitionDepth--; }
                }, ownsAction: ownsAction);
        }
    }

    private async Task RunConfirmedFilesRecoveryAsync(
        FilesSurfaceRowTicket originalTicket, OriginalAccountSyncClaim claim,
        AttachmentMemoryItemViewModel row, AttachmentViewModel attachment,
        Func<bool> ownsAction, FilesActionHeadlineTicket headline)
    {
        var (ticket, registration) = await VerifyFilesRowActionAsync(
            row, attachment, ownsAction);
        if (ticket is null || registration is null) return;
        using (registration)
        {
            var closeToken = filesRowActionWork.CloseToken;
            bool OwnsOriginalIntent() => ownsAction() &&
                ReferenceEquals(ticket.Row, originalTicket.Row) &&
                ReferenceEquals(ticket.Item, originalTicket.Item) &&
                ticket.SurfaceEpoch == originalTicket.SurfaceEpoch &&
                ticket.RowCollectionRevision == originalTicket.RowCollectionRevision &&
                ticket.VisibleGeneration == originalTicket.VisibleGeneration &&
                Equals(ticket.Window, originalTicket.Window) &&
                string.Equals(claim.AccountId, ticket.Item.AccountId,
                    StringComparison.Ordinal) &&
                string.Equals(claim.AccountIncarnationId,
                    ticket.Item.AccountIncarnationId, StringComparison.Ordinal);
            bool OwnsOriginalOnActor() => OwnsOriginalIntent() &&
                OwnsFilesSurfaceRowTicket(originalTicket);
            if (!OwnsOriginalIntent()) return;
            var local = await ReadVerifiedFilesBytesAsync(ticket, closeToken);
            if (local.Bytes is not null) CryptographicOperations.ZeroMemory(local.Bytes);
            if (!OwnsOriginalIntent()) return;
            if (local.Outcome == FilesBytesOutcome.Blocked)
            {
                await PublishBlockedFilesRecoveryAsync(originalTicket, row, attachment,
                    local.Safety.CurrentInspectionDetail, OwnsOriginalIntent, headline,
                    "The original attachment is blocked by content safety inspection. No provider sync was started.");
                return;
            }
            if (local.Outcome == FilesBytesOutcome.Held)
            {
                _ = await ReportFilesRowContentHoldAsync(originalTicket, attachment,
                    "recover", OwnsOriginalIntent, headline,
                    local.Safety.State == FilesUnsafeContentBlockLedger.Decision.HeldSaturated,
                    originalTicket.Item.Attachment);
                return;
            }
            if (local.Outcome == FilesBytesOutcome.Allowed)
            {
                _ = await PublishFilesRecoveryCopyAsync(originalTicket, attachment,
                    OwnsOriginalIntent, headline,
                    "The original attachment became available locally before sync. No provider work was started; preview or save it now.",
                    "Attachment already available");
                return;
            }
            if (syncCoordinator is not BackgroundSyncCoordinator originalSync)
            {
                _ = await PublishFilesRecoveryCopyAsync(originalTicket, attachment,
                    OwnsOriginalIntent, headline,
                    "The original-account sync capability is unavailable. No provider work was started.",
                    "Account sync unavailable");
                return;
            }

            // This actor receipt is the logical effect start. Subsequent view
            // supersession does not erase the user's explicit authorization or
            // the provider/queued effects; the coordinator rechecks the exact
            // account claim under the writer lease before provider work.
            var admitted = false;
            var recoveryStart = default(FilesUnsafeContentBlockLedger.RecoveryStartReceipt);
            var accepted = await PublishFilesRowActionAdmissionAsync(originalTicket,
                closeToken, () =>
                {
                    if (!OwnsOriginalOnActor()) return;
                    recoveryStart = filesUnsafeContentBlockLedger.TryAdmitRecoveryStart(originalTicket.Item.Attachment);
                    admitted = recoveryStart.IsAdmitted;
                },
                beforeSubmission: () => VerifyCurrentFilesSourceAsync(originalTicket, closeToken),
                ownsAction: OwnsOriginalIntent);
            if (!accepted || !admitted)
            {
                if (accepted)
                {
                    if (recoveryStart.State == FilesUnsafeContentBlockLedger.Decision.Blocked)
                    {
                        await PublishBlockedFilesRecoveryAsync(originalTicket, row, attachment,
                            recoveryStart.CurrentInspectionDetail, OwnsOriginalIntent, headline,
                            "The original attachment is blocked by content safety inspection. No provider sync was started.");
                    }
                    else
                    {
                        _ = await ReportFilesRowContentHoldAsync(originalTicket, attachment,
                            "recover", OwnsOriginalIntent, headline,
                            recoveryStart.State == FilesUnsafeContentBlockLedger.Decision.HeldSaturated,
                            originalTicket.Item.Attachment);
                    }
                }
                return;
            }

            var effectRevision = RecordFilesOriginalSyncAdmission(originalTicket);

            OriginalAccountSyncResult result;
            try { result = await originalSync.SyncOriginalAccountAsync(claim, closeToken); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // The accepted capability normally returns a typed result,
                // including unknown-after-start. This guard must not claim a
                // failed request was never sent if an unexpected fault escapes.
                System.Diagnostics.Debug.WriteLine(
                    $"Files original-account sync result unknown: {error.GetType().Name}");
                result = new OriginalAccountSyncResult(
                    OriginalAccountSyncOutcome.OutcomeUnknownAfterEffectAdmission,
                    null, true, true,
                    "The full account sync outcome needs review; provider work or queued replay may have started.");
            }
            // This callback-free receipt is committed before any post-effect
            // source query, byte read, Files view notification, or cancellation.
            RecordFilesOriginalSyncResult(effectRevision, result);

            // A sync-health result is not proof that the original attachment
            // was recovered. Reverify its full row/source lifetime and inspect
            // the exact local bytes before saying that content is available.
            var sourceVerified = await VerifyCurrentFilesSourceAsync(originalTicket, closeToken);
            FilesBytesRead after = default;
            if (sourceVerified)
            {
                after = await ReadVerifiedFilesBytesAsync(originalTicket, closeToken);
                // The read/inspection itself is not an attachment-row lifetime
                // lease. Observe the original row again after its bytes arrive.
                sourceVerified = await VerifyCurrentFilesSourceAsync(originalTicket, closeToken);
            }
            if (after.Bytes is not null) CryptographicOperations.ZeroMemory(after.Bytes);
            if (!OwnsOriginalIntent()) return;

            var (detail, title) = DescribeFilesRecoveryResult(result,
                sourceVerified, after.Outcome);
            if (sourceVerified && after.Outcome == FilesBytesOutcome.Blocked)
            {
                await PublishBlockedFilesRecoveryAsync(originalTicket, row, attachment,
                    after.Safety.CurrentInspectionDetail, OwnsOriginalIntent, headline,
                    detail);
                return;
            }
            _ = await PublishFilesRecoveryCopyAsync(originalTicket, attachment,
                OwnsOriginalIntent, headline, detail, title);
        }
    }

    private static (string Detail, string Title) DescribeFilesRecoveryResult(
        OriginalAccountSyncResult result, bool sourceVerified,
        FilesBytesOutcome content)
    {
        var effect = result.Outcome switch
        {
            OriginalAccountSyncOutcome.SettledAfterEffectAdmission =>
                "Full account sync returned a health result. It may also have replayed queued provider actions.",
            OriginalAccountSyncOutcome.OutcomeUnknownAfterEffectAdmission =>
                "The full account sync outcome is uncertain; provider work or queued actions may have started. Review account health before retrying.",
            _ => "No provider work started for this original-account claim. " + result.Detail
        };
        if (!sourceVerified)
            return (effect + " The original attachment source changed or could not be reverified. Refresh Files before using it.",
                "Original attachment needs review");
        return content switch
        {
            FilesBytesOutcome.Allowed =>
                (effect + " The original attachment is now available locally and passed content inspection. Refresh Files to update its row, or preview or save it here.",
                    "Original attachment available"),
            FilesBytesOutcome.Missing =>
                (effect + " The original attachment is still missing locally. Review account health, then refresh Files.",
                    "Original attachment still missing"),
            FilesBytesOutcome.Blocked =>
                (effect + " The original attachment was blocked by content safety inspection. It cannot be previewed, saved, or opened.",
                    "Original attachment blocked"),
            _ =>
                (effect + " The original attachment content could not be confirmed. Review account health and refresh Files.",
                    "Original attachment needs review")
        };
    }

    private Task<bool> PublishFilesRecoveryCopyAsync(
        FilesSurfaceRowTicket ticket, AttachmentViewModel attachment,
        Func<bool> ownsAction, FilesActionHeadlineTicket headline,
        string detail, string title) =>
        PublishFilesRowActionAdmissionAsync(ticket, CancellationToken.None,
            () =>
            {
                bool Owns() => ownsAction() && OwnsFilesSurfaceRowTicket(ticket);
                if (!Owns()) return;
                var status = attachment.TrySetPreviewStatusOwned(detail, Owns);
                if (status.NotificationFault is { } fault) throw fault;
                if (!status.Confirmed || !Owns() ||
                    !TrySetFilesActionFeedback(headline, detail, Owns) || !Owns()) return;
                TrySetFilesActionHeadline(headline, title, Owns);
            }, ownsAction: ownsAction);

    private Task<bool> PublishBlockedFilesRecoveryAsync(
        FilesSurfaceRowTicket ticket, AttachmentMemoryItemViewModel row,
        AttachmentViewModel attachment, string? reason, Func<bool> ownsAction,
        FilesActionHeadlineTicket headline, string effectDetail) =>
        PublishFilesRowActionAdmissionAsync(ticket, CancellationToken.None,
            () =>
            {
                bool Owns() => ownsAction() && OwnsFilesSurfaceRowTicket(ticket);
                if (!Owns()) return;
                var blockReason = !string.IsNullOrWhiteSpace(reason)
                    ? reason
                    : "Unsafe content was detected.";
                attachment.BlockUnsafeContent(blockReason, Owns);
                if (!Owns()) return;
                PropagateFilesUnsafeBlockToVisibleRows(
                    ticket, ticket.Item.Attachment, blockReason, saturated: false, Owns);
                if (!Owns()) return;
                var status = attachment.TrySetPreviewStatusOwned(effectDetail, Owns);
                if (status.NotificationFault is { } fault) throw fault;
                if (!status.Confirmed || !Owns() ||
                    !TrySetFilesActionFeedback(headline, effectDetail, Owns) || !Owns())
                    return;
                TrySetFilesActionHeadline(headline,
                    "Attachment recovery blocked", Owns);
            }, ownsAction: ownsAction);
}
