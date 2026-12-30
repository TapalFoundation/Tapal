using System.Security.Cryptography;
using System.Text;
using Avalonia.Media.Imaging;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Blob;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private ActorResultPublicationHandoff? filesRowActionPublication;
    private readonly JoinedLocalReadWork filesRowActionWork = new();
    private readonly SemaphoreSlim filesRowActionPublicationSlot = new(1, 1);

    private sealed class FilesActionHeadlineTicket(long expected, long feedbackExpected)
    {
        internal long Expected = expected;
        internal long FeedbackExpected = feedbackExpected;
    }

    private FilesActionHeadlineTicket CaptureFilesActionHeadline() =>
        new(Interlocked.Read(ref forwardStatusAssignmentVersion),
            Interlocked.Read(ref filesFeedbackIntent));

    private bool TrySetFilesActionFeedback(
        FilesActionHeadlineTicket presentation, string value, Func<bool> owns)
    {
        var expected = presentation.FeedbackExpected;
        if (!TrySetAttachmentMemoryFeedbackOwned(value, owns, expected)) return false;
        presentation.FeedbackExpected = unchecked(expected + 1);
        return owns();
    }

    private bool TrySetFilesActionHeadline(
        FilesActionHeadlineTicket headline, string value, Func<bool> owns)
    {
        var expected = headline.Expected;
        if (!owns() || !SetStatusText(value,
                proposed => proposed == unchecked(expected + 1) && owns())) return false;
        headline.Expected = unchecked(expected + 1);
        return owns();
    }

    private async Task<bool> PublishFilesRowActionAdmissionAsync(
        FilesSurfaceRowTicket ticket, CancellationToken cancellationToken,
        Action? currentActorSteps = null,
        Func<Task<bool>>? beforeSubmission = null,
        Func<bool>? ownsAction = null)
    {
        var publication = filesRowActionPublication;
        if (publication is null || filesPageAdmissionClosed) return false;
        try
        {
            await filesRowActionPublicationSlot.WaitAsync(cancellationToken);
            try
            {
                if (filesPageAdmissionClosed || ownsAction?.Invoke() == false) return false;
                if (beforeSubmission is not null &&
                    !await beforeSubmission().ConfigureAwait(false)) return false;
                if (filesPageAdmissionClosed || cancellationToken.IsCancellationRequested ||
                    ownsAction?.Invoke() == false)
                    return false;
                var committed = false;
                var claimed = false;
                var submission = await Task.Run(() => publication.TrySubmit(() =>
                {
                    claimed = true;
                    committed = OwnsFilesSurfaceRowTicket(ticket) &&
                        !filesPageAdmissionClosed && ownsAction?.Invoke() != false;
                    if (committed)
                    {
                        try { currentActorSteps?.Invoke(); }
                        catch (Exception error) when (error is not OutOfMemoryException)
                        {
                            if (OwnsFilesSurfaceRowTicket(ticket) &&
                                ownsAction?.Invoke() != false)
                            {
                                try
                                {
                                    HoldFilesPageBeforeRead(
                                        Volatile.Read(ref filesPageSnapshot).Attempt,
                                        FilesPagePhase.RetryRequired,
                                        "A Files action changed, but its view could not be confirmed. Refresh Files before retrying.");
                                }
                                catch (Exception holdError) when (holdError is not OutOfMemoryException)
                                {
                                    System.Diagnostics.Debug.WriteLine(
                                        $"Files action hold notification failed: {holdError.GetType().Name}");
                                }
                            }
                            throw;
                        }
                        committed = OwnsFilesSurfaceRowTicket(ticket) &&
                            !filesPageAdmissionClosed && ownsAction?.Invoke() != false;
                    }
                }, cancellationToken));
                if (submission.Admission != StatusActorAdmission.Accepted ||
                    submission.Receipt is null) return false;
                return await submission.Receipt.Settlement == StatusActorTurnOutcome.Completed &&
                    claimed && committed;
            }
            finally { filesRowActionPublicationSlot.Release(); }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { return false; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Files row action actor admission held: {error.GetType().Name}");
            return false;
        }
    }

    private async Task<(FilesSurfaceRowTicket? Ticket,
        JoinedLocalReadWork.Registration? Registration)> VerifyFilesRowActionAsync(
        AttachmentMemoryItemViewModel row, AttachmentViewModel attachment,
        Func<bool>? ownsAction = null)
    {
        if (statusPresentationActor is { IsCurrentActor: false } ||
            ownsAction?.Invoke() == false ||
            !ReferenceEquals(row.AttachmentActions, attachment) ||
            CaptureFilesSurfaceRowTicket(row) is not { } ticket ||
            string.IsNullOrWhiteSpace(ticket.Item.AccountIncarnationId) ||
            string.IsNullOrWhiteSpace(ticket.Item.SourceMessageLocalIncarnationToken) ||
            string.IsNullOrWhiteSpace(ticket.Item.AttachmentRowIncarnationToken) ||
            attachmentMemoryService is not IAttachmentSourceVerificationService verifier)
            return (null, null);
        var registration = filesRowActionWork.TryRegister(out _);
        if (registration is null) return (null, null);
        var closeToken = filesRowActionWork.CloseToken;
        try
        {
            var observed = await verifier.VerifyAttachmentSourceAsync(
                ticket.Item, closeToken);
            if (observed.Status != AttachmentSourceVerificationStatus.Verified ||
                ownsAction?.Invoke() == false ||
                !await PublishFilesRowActionAdmissionAsync(
                    ticket, closeToken, ownsAction: ownsAction))
            {
                registration.Dispose();
                return (null, null);
            }
            return (ticket, registration);
        }
        catch (OperationCanceledException) when (closeToken.IsCancellationRequested)
        {
            registration.Dispose();
            return (null, null);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Files row source verification held: {error.GetType().Name}");
            registration.Dispose();
            return (null, null);
        }
    }

    private enum FilesBytesOutcome { Allowed, Missing, Blocked, Held }

    private readonly record struct FilesBytesRead(
        FilesBytesOutcome Outcome, byte[]? Bytes,
        FilesUnsafeContentBlockLedger.Observation Safety);

    private async Task<FilesBytesRead> ReadVerifiedFilesBytesAsync(
        FilesSurfaceRowTicket ticket, CancellationToken cancellationToken,
        int maximumBytes = AccountBoundMailExportLimits.MaximumArtifactBytes)
    {
        byte[]? bytes = null;
        try
        {
            var source = ticket.Item;
            var accountIncarnation = source.AccountIncarnationId;
            var messageIncarnation = source.SourceMessageLocalIncarnationToken;
            var attachmentIncarnation = source.AttachmentRowIncarnationToken;
            if (accountIncarnation is null || string.IsNullOrWhiteSpace(accountIncarnation) ||
                messageIncarnation is null || string.IsNullOrWhiteSpace(messageIncarnation) ||
                attachmentIncarnation is null || string.IsNullOrWhiteSpace(attachmentIncarnation))
                return new(FilesBytesOutcome.Held, null, default);
            var knownSafety = filesUnsafeContentBlockLedger.Observe(ticket.Item.Attachment);
            if (knownSafety.State != FilesUnsafeContentBlockLedger.Decision.NoKnownBlock)
                return new(
                    knownSafety.State == FilesUnsafeContentBlockLedger.Decision.Blocked
                        ? FilesBytesOutcome.Blocked : FilesBytesOutcome.Held,
                    null, knownSafety);
            // The same storage snapshot must match the row, account and
            // message incarnations before reading bytes. A legacy/unsupported
            // store or a missing exact source is held, never retried by ID.
            var originalAttachment = source.Attachment with
            {
                AttachmentRowIncarnationToken = attachmentIncarnation
            };
            bytes = await localStore.ReadAttachmentBytesForOriginalMessageAsync(
                originalAttachment, source.MessageId, source.AccountId,
                accountIncarnation, messageIncarnation,
                maximumBytes, cancellationToken);
            if (bytes is null)
            {
                if (localStore is IAttachmentSourceVerificationService verifier)
                {
                    var verifiedSource = source with { Attachment = originalAttachment };
                    var verification = await verifier.VerifyAttachmentSourceAsync(
                        verifiedSource, cancellationToken);
                    if (verification.Status == AttachmentSourceVerificationStatus.Verified)
                        return new(FilesBytesOutcome.Missing, null, default);
                }
                return new(FilesBytesOutcome.Held, null, default);
            }
            cancellationToken.ThrowIfCancellationRequested();
            var safety = filesUnsafeContentBlockLedger.InspectVerifiedBytes(
                ticket.Item.Attachment, bytes);
            if (safety.State != FilesUnsafeContentBlockLedger.Decision.VerifiedAllowed)
                return new(safety.State == FilesUnsafeContentBlockLedger.Decision.Blocked
                    ? FilesBytesOutcome.Blocked : FilesBytesOutcome.Held,
                    null, safety);
            var transferred = bytes;
            bytes = null;
            return new(FilesBytesOutcome.Allowed, transferred, safety);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { return new(FilesBytesOutcome.Held, null, default); }
        catch (MessageContentUnavailableException)
        { return new(FilesBytesOutcome.Held, null, default); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Files content read held: {error.GetType().Name}");
            return new(FilesBytesOutcome.Held, null, default);
        }
        finally
        {
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private async Task<bool> VerifyCurrentFilesSourceAsync(
        FilesSurfaceRowTicket ticket, CancellationToken cancellationToken)
    {
        if (attachmentMemoryService is not IAttachmentSourceVerificationService verifier)
            return false;
        try
        {
            return (await verifier.VerifyAttachmentSourceAsync(
                ticket.Item, cancellationToken)).Status ==
                AttachmentSourceVerificationStatus.Verified;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { return false; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Files source changed before effect: {error.GetType().Name}");
            return false;
        }
    }

    private const long MaximumRetainedAttachmentPreviewBytes = 32L * 1024 * 1024;

    internal bool TryAdmitAttachmentPreviewBitmapBudget(
        AttachmentViewModel target, Bitmap incoming, Func<bool> owns)
    {
        if (!owns()) return false;
        long incomingBytes;
        try
        {
            incomingBytes = checked((long)incoming.PixelSize.Width * incoming.PixelSize.Height * 4L);
        }
        catch (OverflowException)
        {
            return false;
        }
        if (incomingBytes <= 0 || incomingBytes > MaximumRetainedAttachmentPreviewBytes)
            return false;

        var candidates = new List<(AttachmentViewModel Attachment, long Bytes)>();
        var seen = new HashSet<AttachmentViewModel>(ReferenceEqualityComparer.Instance) { target };
        void Collect(AttachmentViewModel candidate)
        {
            if (!seen.Add(candidate) || candidate.PreviewImage is not { } existing) return;
            long bytes;
            try { bytes = checked((long)existing.PixelSize.Width * existing.PixelSize.Height * 4L); }
            catch (OverflowException) { bytes = MaximumRetainedAttachmentPreviewBytes; }
            candidates.Add((candidate, Math.Max(0, bytes)));
        }
        foreach (var row in attachmentMemoryItems) Collect(row.AttachmentActions);
        foreach (var readerAttachment in SelectedMessageDetail.Attachments) Collect(readerAttachment);

        var retainedBytes = incomingBytes;
        foreach (var (_, bytes) in candidates) retainedBytes += bytes;

        foreach (var (other, bytes) in candidates)
        {
            if (retainedBytes <= MaximumRetainedAttachmentPreviewBytes) break;
            if (!owns()) return false;
            var fallback = string.IsNullOrWhiteSpace(other.PreviewText)
                ? $"{other.Name}{Environment.NewLine}{other.ContentType}{Environment.NewLine}{other.SizeLabel}"
                : other.PreviewText;
            var evicted = other.TryPublishPreviewOwned(
                null, fallback,
                "Preview cleared to stay within the 32 MiB attachment preview memory budget.",
                owns);
            if (!evicted.Confirmed || !owns()) return false;
            retainedBytes -= bytes;
        }
        return retainedBytes <= MaximumRetainedAttachmentPreviewBytes && owns();
    }

    private void PropagateFilesUnsafeBlockToVisibleRows(
        FilesSurfaceRowTicket originTicket, AttachmentMetadata blockedMetadata,
        string? reason, bool saturated, Func<bool> owns)
    {
        if (!owns() || !OwnsFilesSurfaceRowTicket(originTicket)) return;
        static bool SameContentIdentity(AttachmentMetadata left, AttachmentMetadata right) =>
            left.SizeBytes == right.SizeBytes &&
            !string.IsNullOrWhiteSpace(left.ContentHash) &&
            !string.IsNullOrWhiteSpace(right.ContentHash) &&
            string.Equals(left.ContentHash.Trim(), right.ContentHash.Trim(), StringComparison.OrdinalIgnoreCase);

        if (filesArmedOpenTicket is { } armedOpen &&
            (saturated || SameContentIdentity(armedOpen.Item.Attachment, blockedMetadata)))
        {
            filesArmedOpenTicket = null;
            _ = armedOpen.Row.AttachmentActions.TrySetOpenConfirmationOwned(false, owns);
            if (!owns()) return;
        }
        if (filesArmedRecovery is { } armedRecovery &&
            (saturated || SameContentIdentity(armedRecovery.Ticket.Item.Attachment, blockedMetadata)))
        {
            filesArmedRecovery = null;
            _ = armedRecovery.Ticket.Row.AttachmentActions.TrySetRecoveryConfirmationOwned(false, owns);
            if (!owns()) return;
        }

        var normalizedReason = string.IsNullOrWhiteSpace(reason)
            ? "Unsafe content was detected."
            : reason.Trim();
        foreach (var visibleRow in attachmentMemoryItems.ToArray())
        {
            if (!owns() || !OwnsFilesSurfaceRowTicket(originTicket)) return;
            var isMatchingContent = SameContentIdentity(visibleRow.Item.Attachment, blockedMetadata);
            if (!isMatchingContent && !saturated) continue;
            if (isMatchingContent && !saturated && !visibleRow.AttachmentActions.IsContentBlocked)
            {
                visibleRow.AttachmentActions.BlockUnsafeContent(normalizedReason, owns);
                if (!owns() || !OwnsFilesSurfaceRowTicket(originTicket)) return;
            }
            visibleRow.NotifyActionEligibilityChanged(owns);
        }
    }

    private Task<bool> ReportFilesRowContentHoldAsync(
        FilesSurfaceRowTicket ticket, AttachmentViewModel attachment,
        string operation, Func<bool> ownsAction,
        FilesActionHeadlineTicket headline, bool ledgerSaturated = false,
        AttachmentMetadata? targetMetadata = null) =>
        PublishFilesRowActionAdmissionAsync(ticket, CancellationToken.None,
            () =>
            {
                bool Owns() => OwnsFilesSurfaceRowTicket(ticket) &&
                    ownsAction();
                if (!Owns()) return;
                if (ledgerSaturated)
                {
                    PropagateFilesUnsafeBlockToVisibleRows(
                        ticket, targetMetadata ?? ticket.Item.Attachment,
                        reason: null, saturated: true, Owns);
                    if (!Owns()) return;
                }
                const string detail =
                    "The attachment or its source could not be verified. Refresh Files before retrying.";
                if (operation == "save")
                {
                    var status = attachment.TrySetSaveStatusOwned(detail, Owns);
                    if (status.NotificationFault is { } fault) throw fault;
                    if (!status.Confirmed) return;
                }
                else if (operation == "open")
                {
                    var status = attachment.TrySetOpenStatusOwned(detail, Owns);
                    if (status.NotificationFault is { } fault) throw fault;
                    if (!status.Confirmed) return;
                }
                else
                {
                    var status = attachment.TrySetPreviewStatusOwned(detail, Owns);
                    if (status.NotificationFault is { } fault) throw fault;
                    if (!status.Confirmed) return;
                }
                if (!Owns()) return;
                if (!Owns() ||
                    !TrySetFilesActionFeedback(headline, detail, Owns)) return;
                if (Owns())
                    TrySetFilesActionHeadline(headline, "Files content needs review", Owns);
            }, ownsAction: ownsAction);

    private bool TryPublishFilesActionStatus(
        FilesSurfaceRowTicket ticket, Func<bool> ownsAction,
        AttachmentViewModel attachment, bool isOpen, string detail,
        string feedback, string headlineText,
        FilesActionHeadlineTicket headline)
    {
        bool Owns() => OwnsFilesSurfaceRowTicket(ticket) && ownsAction();
        if (!Owns()) return false;
        var result = isOpen
            ? attachment.TrySetOpenStatusOwned(detail, Owns)
            : attachment.TrySetSaveStatusOwned(detail, Owns);
        if (result.NotificationFault is { } fault) throw fault;
        if (!result.Confirmed || !Owns() ||
            !TrySetFilesActionFeedback(headline, feedback, Owns) || !Owns())
            return false;
        return TrySetFilesActionHeadline(headline, headlineText, Owns) && Owns();
    }

    private FilesUnsafeContentBlockLedger.InspectedEffectStartReceipt
        TryAdmitFilesInspectedEffect(
            FilesSurfaceRowTicket ticket, FilesBytesRead read, byte[] bytes) =>
        filesUnsafeContentBlockLedger.TryAdmitInspectedEffect(
            ticket.Item.Attachment, bytes, read.Safety);

    private bool TryPublishFilesComposerFeedback(
        FilesSurfaceRowTicket ticket, Func<bool> ownsAction,
        string detail, string headlineText,
        FilesActionHeadlineTicket headline)
    {
        bool Owns() => OwnsFilesSurfaceRowTicket(ticket) && ownsAction();
        return Owns() && TrySetFilesActionFeedback(headline, detail, Owns) &&
            Owns() && TrySetFilesActionHeadline(headline, headlineText, Owns) && Owns();
    }

    private async Task SaveFilesAttachmentAsync(
        AttachmentMemoryItemViewModel row, AttachmentViewModel attachment)
    {
        var headline = CaptureFilesActionHeadline();
        var actionIntent = row.ReserveSaveAction();
        bool OwnsAction() => row.OwnsSaveAction(actionIntent);
        var (ticket, registration) = await VerifyFilesRowActionAsync(
            row, attachment, OwnsAction);
        if (ticket is null || registration is null) return;
        using (registration)
        {
            var closeToken = filesRowActionWork.CloseToken;
            var read = await ReadVerifiedFilesBytesAsync(ticket, closeToken);
            var bytes = read.Bytes;
            var exportAttempted = false;
            var exportCommitted = false;
            var effectAdmission = default(FilesUnsafeContentBlockLedger.InspectedEffectStartReceipt);
            string? exportedName = null;
            try
            {
                if (read.Outcome == FilesBytesOutcome.Blocked)
                {
                    _ = await PublishFilesRowActionAdmissionAsync(ticket,
                        CancellationToken.None, () =>
                        {
                            bool Owns() => OwnsAction() && OwnsFilesSurfaceRowTicket(ticket);
                            var blockReason = !string.IsNullOrWhiteSpace(read.Safety.CurrentInspectionDetail)
                                ? read.Safety.CurrentInspectionDetail
                                : "Unsafe content was detected.";
                            attachment.BlockUnsafeContent(blockReason, Owns);
                            if (!Owns()) return;
                            PropagateFilesUnsafeBlockToVisibleRows(
                                ticket, ticket.Item.Attachment, blockReason, saturated: false, Owns);
                            if (!Owns() || !TrySetFilesActionFeedback(headline,
                                    "This file is blocked by the attachment safety policy.", Owns)) return;
                            if (!Owns() || !TrySetFilesActionHeadline(
                                    headline, "Attachment save blocked", Owns)) return;
                            if (Owns()) AddAudit("TAPAL", "Attachment save blocked", "One attachment");
                        }, ownsAction: OwnsAction);
                    return;
                }
                if (read.Outcome != FilesBytesOutcome.Allowed || bytes is null ||
                    !await PublishFilesRowActionAdmissionAsync(ticket, closeToken,
                        () => effectAdmission = TryAdmitFilesInspectedEffect(ticket, read, bytes),
                        beforeSubmission: () =>
                            VerifyCurrentFilesSourceAsync(ticket, closeToken),
                        ownsAction: OwnsAction) || !effectAdmission.IsAdmitted)
                {
                    if (effectAdmission.State == FilesUnsafeContentBlockLedger.Decision.Blocked)
                    {
                        var observed = filesUnsafeContentBlockLedger.Observe(ticket.Item.Attachment);
                        _ = await PublishFilesRowActionAdmissionAsync(ticket, CancellationToken.None, () =>
                        {
                            bool Owns() => OwnsAction() && OwnsFilesSurfaceRowTicket(ticket);
                            var blockReason = observed.CurrentInspectionDetail ?? "Unsafe content was detected.";
                            attachment.BlockUnsafeContent(blockReason, Owns);
                            if (!Owns()) return;
                            PropagateFilesUnsafeBlockToVisibleRows(
                                ticket, ticket.Item.Attachment, blockReason, saturated: false, Owns);
                            _ = TrySetFilesActionFeedback(headline,
                                "This file is blocked by the attachment safety policy.", Owns);
                        }, ownsAction: OwnsAction);
                        return;
                    }
                    _ = await ReportFilesRowContentHoldAsync(ticket, attachment,
                        "save", OwnsAction, headline,
                        read.Safety.State == FilesUnsafeContentBlockLedger.Decision.HeldSaturated ||
                        effectAdmission.State == FilesUnsafeContentBlockLedger.Decision.HeldSaturated,
                        ticket.Item.Attachment);
                    return;
                }

                // The exact row/content/effect was authorized on the Files
                // actor. A later route change suppresses UI feedback, but it
                // cannot convert an already-started local export into a retry.
                exportAttempted = true;
                var directory = Path.Combine(platformServices.Paths.DataDirectory,
                    "exports", "attachments");
                Directory.CreateDirectory(directory);
                var fileName = AttachmentBlobStore.SafeFileName(attachment.Name);
                var path = UniqueExportPath(directory, fileName);
                await OwnerOnlyFileWriter.WriteAllBytesAtomicCreateNewAsync(
                    path, bytes, CancellationToken.None);
                // The filesystem effect is now acknowledged independently of
                // any later Files view or status callback.
                exportCommitted = true;
                exportedName = Path.GetFileName(path);
                _ = await PublishFilesRowActionAdmissionAsync(ticket,
                    CancellationToken.None, () =>
                    {
                        if (TryPublishFilesActionStatus(ticket, OwnsAction, attachment,
                                false, $"Saved locally as {exportedName}.",
                                "The reviewed attachment was saved locally.",
                                $"Saved attachment {exportedName}", headline) && OwnsAction())
                            AddAudit("User", "Attachment saved", "One attachment");
                    }, ownsAction: OwnsAction);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Files export {(exportCommitted ? "presentation" : "effect")} held: {error.GetType().Name}");
                _ = await PublishFilesRowActionAdmissionAsync(ticket,
                    CancellationToken.None, () =>
                    {
                        var detail = exportCommitted
                            ? $"Saved locally as {exportedName}; the status view needs review."
                            : exportAttempted
                                ? "The local export did not complete. Review Files before retrying."
                                : "The Files action could not be confirmed. Review Files before retrying.";
                        var headlineText = exportCommitted
                            ? "Attachment saved; status view needs review"
                            : exportAttempted
                                ? "Attachment export needs review"
                                : "Files action needs review";
                        _ = TryPublishFilesActionStatus(ticket, OwnsAction, attachment,
                            false, detail, detail, headlineText, headline);
                    }, ownsAction: OwnsAction);
            }
            finally
            {
                if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            }
        }
    }

    private async Task PreviewFilesAttachmentAsync(
        AttachmentMemoryItemViewModel row, AttachmentViewModel attachment)
    {
        var headline = CaptureFilesActionHeadline();
        var actionIntent = row.ReservePreviewAction();
        bool OwnsAction() => row.OwnsPreviewAction(actionIntent);
        var (ticket, registration) = await VerifyFilesRowActionAsync(
            row, attachment, OwnsAction);
        if (ticket is null || registration is null) return;
        using (registration)
        {
            var closeToken = filesRowActionWork.CloseToken;
            var read = await ReadVerifiedFilesBytesAsync(ticket, closeToken);
            var bytes = read.Bytes;
            try
            {
                if (read.Outcome == FilesBytesOutcome.Held)
                {
                    _ = await ReportFilesRowContentHoldAsync(ticket, attachment,
                        "preview", OwnsAction, headline,
                        read.Safety.State == FilesUnsafeContentBlockLedger.Decision.HeldSaturated,
                        ticket.Item.Attachment);
                    return;
                }
                if (read.Outcome == FilesBytesOutcome.Blocked)
                {
                    _ = await PublishFilesRowActionAdmissionAsync(ticket, closeToken,
                        () =>
                        {
                            bool Owns() => OwnsAction() && OwnsFilesSurfaceRowTicket(ticket);
                            var blockReason = !string.IsNullOrWhiteSpace(read.Safety.CurrentInspectionDetail)
                                ? read.Safety.CurrentInspectionDetail
                                : "Unsafe content was detected.";
                            attachment.BlockUnsafeContent(blockReason, Owns);
                            if (!Owns()) return;
                            PropagateFilesUnsafeBlockToVisibleRows(
                                ticket, ticket.Item.Attachment, blockReason, saturated: false, Owns);
                            if (Owns()) TrySetFilesActionHeadline(
                                headline, "Attachment preview blocked", Owns);
                        }, ownsAction: OwnsAction);
                    return;
                }
                var previewPublished = await PublishFilesRowActionAdmissionAsync(ticket, closeToken,
                    () => PublishVerifiedFilesPreview(ticket, attachment, read,
                        OwnsAction, headline),
                    beforeSubmission: () =>
                        VerifyCurrentFilesSourceAsync(ticket, closeToken),
                    ownsAction: OwnsAction);
                if (!previewPublished)
                    _ = await ReportFilesRowContentHoldAsync(ticket, attachment,
                        "preview", OwnsAction, headline);
            }
            finally
            {
                if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            }
        }
    }

    private void PublishVerifiedFilesPreview(
        FilesSurfaceRowTicket ticket, AttachmentViewModel attachment, FilesBytesRead read,
        Func<bool> ownsAction, FilesActionHeadlineTicket headline)
    {
        bool Owns() => OwnsFilesSurfaceRowTicket(ticket) && ownsAction();
        if (!Owns()) return;
        var bytes = read.Bytes;
        if (bytes is not null)
        {
            var effectAdmission = TryAdmitFilesInspectedEffect(ticket, read, bytes);
            if (!effectAdmission.IsAdmitted)
            {
                if (effectAdmission.State == FilesUnsafeContentBlockLedger.Decision.Blocked)
                {
                    var observed = filesUnsafeContentBlockLedger.Observe(ticket.Item.Attachment);
                    var blockReason = observed.CurrentInspectionDetail ?? "Unsafe content was detected.";
                    attachment.BlockUnsafeContent(blockReason, Owns);
                    if (!Owns()) return;
                    PropagateFilesUnsafeBlockToVisibleRows(
                        ticket, ticket.Item.Attachment, blockReason, saturated: false, Owns);
                    return;
                }
                if (effectAdmission.State == FilesUnsafeContentBlockLedger.Decision.HeldSaturated)
                {
                    PropagateFilesUnsafeBlockToVisibleRows(
                        ticket, ticket.Item.Attachment, reason: null, saturated: true, Owns);
                    if (!Owns()) return;
                }
                const string held = "The inspected preview can no longer be admitted. Refresh Files before retrying.";
                var status = attachment.TrySetPreviewStatusOwned(held, Owns);
                if (status.NotificationFault is { } fault) throw fault;
                if (status.Confirmed && Owns() &&
                    TrySetFilesActionFeedback(headline, held, Owns) && Owns())
                    TrySetFilesActionHeadline(headline,
                        "Attachment preview needs review", Owns);
                return;
            }
        }
        Bitmap? image = null;
        string text;
        string detail;
        if (bytes is null)
        {
            text = string.Empty;
            detail = "Attachment content is missing. Use account sync controls, then refresh Files to check the original attachment.";
        }
        else if (IsTextPreviewAttachment(attachment))
        {
            const int maximumPreviewBytes = 4_096;
            text = Encoding.UTF8.GetString(bytes.AsSpan(
                0, Math.Min(bytes.Length, maximumPreviewBytes)));
            if (text.Length > 2_000 || bytes.Length > maximumPreviewBytes)
                text = text[..Math.Min(text.Length, 2_000)] +
                    Environment.NewLine + "[Preview truncated]";
            detail = $"Preview loaded for {attachment.Name}.";
        }
        else
        {
            text = $"{attachment.Name}{Environment.NewLine}{attachment.ContentType}" +
                $"{Environment.NewLine}{attachment.SizeLabel}";
            detail = "Binary preview is limited to metadata; save locally to inspect after confirmation.";
            if (IsImagePreviewAttachment(attachment))
            {
                try
                {
                    image = BoundedImagePreview.TryDecode(bytes);
                    if (image is not null)
                    {
                        text = string.Empty;
                        detail = $"Image preview loaded for {attachment.Name}.";
                    }
                    else detail = "Image preview exceeds the display budget or could not be decoded; file metadata is shown instead.";
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"Files image preview unavailable: {error.GetType().Name}");
                    image?.Dispose();
                    image = null;
                    detail = "Image preview is unavailable; file metadata is shown instead.";
                }
            }
        }
        if (!Owns()) { image?.Dispose(); return; }
        if (image is not null && !TryAdmitAttachmentPreviewBitmapBudget(attachment, image, Owns))
        {
            image.Dispose();
            return;
        }
        var receipt = attachment.TryPublishPreviewOwned(image, text, detail, Owns);
        if (!receipt.Stored) image?.Dispose();
        if (!receipt.Confirmed)
        {
            // A newer same-row preview may supersede this candidate inside a
            // Changing callback. It owns the current picture and must not be
            // erased by an older no-fault result. Only a real notification
            // fault requires the current Files page to enter review hold.
            if (Owns() && receipt.NotificationFault is { } fault) throw fault;
            return;
        }
        if (!Owns() || !TrySetFilesActionHeadline(headline, bytes is null
                ? "Attachment content missing" : "Attachment preview loaded", Owns)) return;
        if (Owns()) AddAudit(bytes is null ? "TAPAL" : "User",
            bytes is null ? "Attachment preview missing" : "Attachment previewed",
            "One attachment");
    }

    private FilesSurfaceRowTicket? filesArmedOpenTicket;
    private int filesOpenSynchronousTransitionDepth;
    private long filesOpenActionIntent;

    private async Task OpenFilesAttachmentAsync(
        AttachmentMemoryItemViewModel row, AttachmentViewModel attachment)
    {
        // Property notifications from the first activation must never count
        // as the user's second confirmation. A later independent activation
        // starts only after this synchronous transition has unwound.
        if (filesOpenSynchronousTransitionDepth != 0) return;
        if (statusPresentationActor is { IsCurrentActor: false } ||
            CaptureFilesSurfaceRowTicket(row) is not { } current ||
            !ReferenceEquals(row.AttachmentActions, attachment)) return;
        var headline = CaptureFilesActionHeadline();
        var intent = Interlocked.Increment(ref filesOpenActionIntent);
        var rowIntent = row.ReserveOpenAction();
        bool OwnsAction() => intent == Volatile.Read(ref filesOpenActionIntent) &&
            row.OwnsOpenAction(rowIntent);

        var armed = filesArmedOpenTicket;
        if (armed is null || !ReferenceEquals(armed.Row, row) ||
            !Equals(armed.Window, current.Window) ||
            armed.VisibleGeneration != current.VisibleGeneration ||
            !OwnsFilesSurfaceRowTicket(armed) ||
            !attachment.IsOpenConfirmationArmed)
        {
            // Reserve the exact row/window before the callback-capable label
            // transition. A later query/route invalidates this confirmation.
            filesOpenSynchronousTransitionDepth++;
            try
            {
                filesArmedOpenTicket = current;
                var armedResult = attachment.TrySetOpenConfirmationOwned(true,
                    () => OwnsAction() && OwnsFilesSurfaceRowTicket(current));
                if (!armedResult.Confirmed)
                {
                    filesArmedOpenTicket = null;
                    if (OwnsAction() && OwnsFilesSurfaceRowTicket(current) &&
                        armedResult.NotificationFault is not null)
                        HoldFilesRowPresentationAfterFault(current);
                    return;
                }
                if (!OwnsAction() || !OwnsFilesSurfaceRowTicket(current)) return;
                bool Owns() => OwnsAction() && OwnsFilesSurfaceRowTicket(current);
                var status = attachment.TrySetOpenStatusOwned(
                    $"Confirm before opening {attachment.Name}. Tapal will prepare a reviewed local copy.",
                    Owns);
                if (status.NotificationFault is { } fault) throw fault;
                if (status.Confirmed && Owns())
                    TrySetFilesActionHeadline(headline,
                        "Attachment open confirmation required", Owns);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                filesArmedOpenTicket = null;
                HoldFilesRowPresentationAfterFault(current);
                throw;
            }
            finally { filesOpenSynchronousTransitionDepth--; }
            return;
        }

        filesOpenSynchronousTransitionDepth++;
        try
        {
            filesArmedOpenTicket = null;
            var disarmed = attachment.TrySetOpenConfirmationOwned(false,
                () => OwnsAction() && OwnsFilesSurfaceRowTicket(current));
            if (!disarmed.Confirmed)
            {
                if (OwnsAction() && OwnsFilesSurfaceRowTicket(current) &&
                    disarmed.NotificationFault is not null)
                    HoldFilesRowPresentationAfterFault(current);
                return;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            HoldFilesRowPresentationAfterFault(current);
            throw;
        }
        finally { filesOpenSynchronousTransitionDepth--; }
        var (ticket, registration) = await VerifyFilesRowActionAsync(
            row, attachment, OwnsAction);
        if (ticket is null || registration is null || !OwnsAction())
        {
            registration?.Dispose();
            return;
        }
        using (registration)
        {
            var closeToken = filesRowActionWork.CloseToken;
            var read = await ReadVerifiedFilesBytesAsync(ticket, closeToken);
            var bytes = read.Bytes;
            var prepared = false;
            var launchAttempted = false;
            var launchResultKnown = false;
            var launchSucceeded = false;
            var launchDetail = string.Empty;
            var effectAdmission = default(FilesUnsafeContentBlockLedger.InspectedEffectStartReceipt);
            string? fileName = null;
            try
            {
                if (!OwnsAction()) return;
                if (read.Outcome == FilesBytesOutcome.Blocked)
                {
                    _ = await PublishFilesRowActionAdmissionAsync(ticket, closeToken,
                        () =>
                        {
                            bool Owns() => OwnsAction() && OwnsFilesSurfaceRowTicket(ticket);
                            var blockReason = !string.IsNullOrWhiteSpace(read.Safety.CurrentInspectionDetail)
                                ? read.Safety.CurrentInspectionDetail
                                : "Unsafe content was detected.";
                            attachment.BlockUnsafeContent(blockReason, Owns);
                            if (!Owns()) return;
                            PropagateFilesUnsafeBlockToVisibleRows(
                                ticket, ticket.Item.Attachment, blockReason, saturated: false, Owns);
                            if (Owns()) TrySetFilesActionHeadline(
                                headline, "Attachment open blocked", Owns);
                        }, ownsAction: OwnsAction);
                    return;
                }
                if (read.Outcome != FilesBytesOutcome.Allowed || bytes is null ||
                    !await PublishFilesRowActionAdmissionAsync(ticket, closeToken,
                        () => effectAdmission = TryAdmitFilesInspectedEffect(ticket, read, bytes),
                        beforeSubmission: () =>
                            VerifyCurrentFilesSourceAsync(ticket, closeToken),
                        ownsAction: OwnsAction) || !effectAdmission.IsAdmitted)
                {
                    if (effectAdmission.State == FilesUnsafeContentBlockLedger.Decision.Blocked)
                    {
                        var observed = filesUnsafeContentBlockLedger.Observe(ticket.Item.Attachment);
                        _ = await PublishFilesRowActionAdmissionAsync(ticket, CancellationToken.None, () =>
                        {
                            bool Owns() => OwnsAction() && OwnsFilesSurfaceRowTicket(ticket);
                            var blockReason = observed.CurrentInspectionDetail ?? "Unsafe content was detected.";
                            attachment.BlockUnsafeContent(blockReason, Owns);
                            if (!Owns()) return;
                            PropagateFilesUnsafeBlockToVisibleRows(
                                ticket, ticket.Item.Attachment, blockReason, saturated: false, Owns);
                            _ = TrySetFilesActionHeadline(headline, "Attachment open blocked", Owns);
                        }, ownsAction: OwnsAction);
                        return;
                    }
                    _ = await ReportFilesRowContentHoldAsync(ticket, attachment, "open",
                        OwnsAction, headline,
                        read.Safety.State == FilesUnsafeContentBlockLedger.Decision.HeldSaturated ||
                        effectAdmission.State == FilesUnsafeContentBlockLedger.Decision.HeldSaturated,
                        ticket.Item.Attachment);
                    return;
                }

                var directory = Path.Combine(platformServices.Paths.DataDirectory,
                    "exports", "attachments", "open");
                Directory.CreateDirectory(directory);
                var path = UniqueExportPath(directory,
                    AttachmentBlobStore.SafeFileName(attachment.Name));
                await OwnerOnlyFileWriter.WriteAllBytesAtomicCreateNewAsync(
                    path, bytes, CancellationToken.None);
                prepared = true;
                fileName = Path.GetFileName(path);
                launchAttempted = true;
                var launch = await platformServices.OpenLocalFileAsync(
                    path, CancellationToken.None);
                launchResultKnown = true;
                launchSucceeded = launch.Succeeded;
                launchDetail = launch.Detail;
                _ = await PublishFilesRowActionAdmissionAsync(ticket,
                    CancellationToken.None, () =>
                    {
                        if (TryPublishFilesActionStatus(ticket, OwnsAction, attachment,
                                true, launchSucceeded
                                    ? $"The operating system accepted {fileName} for the default app; app completion is not observable."
                                    : $"Prepared {fileName}; the platform did not report an accepted default-app handoff. {launchDetail}",
                                launchSucceeded
                                    ? "The operating system reported an accepted handoff; completion in the default app is not observable."
                                    : $"The inspected copy was prepared; the platform did not report an accepted handoff: {launchDetail}",
                                launchSucceeded
                                    ? $"Attachment OS handoff accepted: {fileName}" : launchDetail,
                                headline) &&
                            OwnsAction())
                            AddAudit(launchSucceeded ? "User" : "TAPAL",
                                launchSucceeded ? "Attachment OS handoff accepted" :
                                    "Attachment OS handoff not confirmed", "One attachment");
                    }, ownsAction: OwnsAction);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Files open {(launchAttempted ? "launch" : prepared ? "status" : "prepare")} outcome held: {error.GetType().Name}");
                _ = await PublishFilesRowActionAdmissionAsync(ticket,
                    CancellationToken.None, () =>
                    {
                        var detail = launchResultKnown && launchSucceeded
                            ? $"The operating system accepted {fileName} for the default app; app completion is not observable. The status view needs review."
                            : launchResultKnown
                                ? $"Prepared {fileName}; the platform did not report an accepted default-app handoff. {launchDetail} The status view needs review."
                            : launchAttempted
                            ? $"The inspected copy {fileName} was prepared; the operating-system handoff is unconfirmed. Review Files before retrying."
                            : prepared
                                ? $"The inspected copy {fileName} was prepared; no accepted handoff was recorded. Review Files before retrying."
                                : "The local open copy could not be confirmed. Review Files before retrying.";
                        _ = TryPublishFilesActionStatus(ticket, OwnsAction, attachment,
                            true, detail, detail, "Attachment open outcome needs review",
                            headline);
                    }, ownsAction: OwnsAction);
            }
            finally
            {
                if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            }
        }
    }

    private void HoldFilesRowPresentationAfterFault(FilesSurfaceRowTicket ticket)
    {
        if (!OwnsFilesSurfaceRowTicket(ticket)) return;
        try
        {
            HoldFilesPageBeforeRead(Volatile.Read(ref filesPageSnapshot).Attempt,
                FilesPagePhase.RetryRequired,
                "The Files action changed, but its status could not be confirmed. Refresh Files.");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Files direct-action hold notification failed: {error.GetType().Name}");
        }
    }

    private async Task RecoverFilesAttachmentAsync(
        AttachmentMemoryItemViewModel row, AttachmentViewModel attachment)
    {
        await HandleFilesRecoveryAsync(row, attachment);
    }

    private async Task UseVerifiedFilesAttachmentInComposerAsync(
        AttachmentMemoryItemViewModel row)
    {
        if (statusPresentationActor is { IsCurrentActor: false } ||
            CaptureFilesSurfaceRowTicket(row) is not { } admitted ||
            !IsComposerEditable) return;
        using var inputAdmission = Composer.TryBeginAttachmentInput();
        if (inputAdmission is null) return;
        var headline = CaptureFilesActionHeadline();
        var composerEpoch = composerRecoveryEpoch;
        var composerLifetime = Interlocked.Read(ref composerAttachmentIntakeVersion);
        var owner = Composer.Attachments;
        bool OwnsComposer() => IsComposerEditable &&
            composerEpoch == composerRecoveryEpoch &&
            composerLifetime == Interlocked.Read(ref composerAttachmentIntakeVersion) &&
            ReferenceEquals(Composer.Attachments, owner);
        var actionIntent = row.ReserveComposerAction();
        bool OwnsAction() => row.OwnsComposerAction(actionIntent) && OwnsComposer();

        var (ticket, registration) = await VerifyFilesRowActionAsync(
            row, row.AttachmentActions, OwnsAction);
        if (ticket is null || registration is null ||
            admitted.VisibleGeneration != ticket.VisibleGeneration || !OwnsAction())
        {
            registration?.Dispose();
            return;
        }
        using (registration)
        {
            var closeToken = filesRowActionWork.CloseToken;
            var read = await ReadVerifiedFilesBytesAsync(ticket, closeToken,
                DraftRequestCapture.MaximumAttachmentBytes);
            var bytes = read.Bytes;
            var retainedByComposer = false;
            try
            {
                if (read.Outcome == FilesBytesOutcome.Blocked)
                {
                    _ = await PublishFilesRowActionAdmissionAsync(ticket, closeToken,
                        () =>
                        {
                            bool Owns() => OwnsAction() && OwnsFilesSurfaceRowTicket(ticket);
                            if (!Owns()) return;
                            var blockReason = !string.IsNullOrWhiteSpace(read.Safety.CurrentInspectionDetail)
                                ? read.Safety.CurrentInspectionDetail
                                : "Unsafe content was detected.";
                            row.AttachmentActions.BlockUnsafeContent(blockReason, Owns);
                            if (!Owns()) return;
                            PropagateFilesUnsafeBlockToVisibleRows(
                                ticket, ticket.Item.Attachment, blockReason, saturated: false, Owns);
                            if (!Owns()) return;
                            _ = TryPublishFilesComposerFeedback(ticket, OwnsAction,
                                "This file was blocked after content inspection and was not added to the draft.",
                                "Attachment draft reuse blocked", headline);
                        }, ownsAction: OwnsAction);
                    return;
                }
                if (read.Outcome == FilesBytesOutcome.Missing)
                {
                    _ = await PublishFilesRowActionAdmissionAsync(ticket, closeToken,
                        () =>
                        {
                            _ = TryPublishFilesComposerFeedback(ticket, OwnsAction,
                                "The attachment content is missing. Use account sync, then refresh Files before adding it to a draft.",
                                "Attachment content missing", headline);
                        }, ownsAction: OwnsAction);
                    return;
                }
                if (read.Outcome != FilesBytesOutcome.Allowed || bytes is null) return;

                var candidateBytes = bytes;
                _ = await PublishFilesRowActionAdmissionAsync(ticket, closeToken,
                    () =>
                    {
                        if (!OwnsAction()) return;
                        bool HasCapacity() =>
                            TryObserveComposerAttachmentBudget(out var count,
                                out var aggregateBytes) &&
                            count < DraftRequestCapture.MaximumAttachments &&
                            candidateBytes.LongLength <=
                                DraftRequestCapture.MaximumAggregateAttachmentBytes - aggregateBytes;
                        if (!HasCapacity())
                        {
                            _ = TryPublishFilesComposerFeedback(ticket, OwnsAction,
                                "This file was not added because the draft attachment limit needs review (256 files, 32 MiB total).",
                                "Draft attachment capacity needs review", headline);
                            return;
                        }
                        var cache = new ComposerAttachmentSendProjectionCache();
                        var metadata = EvaluateComposerAttachmentMetadata(
                            row.Name, row.ContentType, cache, CancellationToken.None);
                        if (!OwnsAction()) return;
                        if (metadata != ComposerAttachmentMetadataAdmission.Allowed)
                        {
                            var detail = metadata switch
                            {
                                ComposerAttachmentMetadataAdmission.ExistingDraftUnadmittable =>
                                    "This file was not added because the current draft text needs review.",
                                ComposerAttachmentMetadataAdmission.CandidateInvalidMetadata =>
                                    "This file was not added because its metadata is invalid.",
                                _ => "This file was not added because its metadata exceeds the draft text limit."
                            };
                            _ = TryPublishFilesComposerFeedback(ticket, OwnsAction,
                                detail, "Draft attachment text needs review", headline);
                            return;
                        }
                        if (owner.Any(existing =>
                            string.Equals(existing.FileName, row.Name,
                                StringComparison.OrdinalIgnoreCase) &&
                            existing.Content.AsSpan().SequenceEqual(candidateBytes)))
                        {
                            IsComposerOpen = true;
                            if (!OwnsAction()) return;
                            _ = TryPublishFilesComposerFeedback(ticket, OwnsAction,
                                $"{row.Name} is already in the current draft.",
                                "Attachment already in draft", headline);
                            return;
                        }
                        if (string.IsNullOrWhiteSpace(Composer.From) &&
                            !SelectComposerIdentityForAccount(ticket.Item.AccountId,
                                () => OwnsAction() && OwnsFilesSurfaceRowTicket(ticket))) return;
                        if (!OwnsAction() || !OwnsFilesSurfaceRowTicket(ticket) ||
                            !HasCapacity()) return;
                        metadata = EvaluateComposerAttachmentMetadata(
                            row.Name, row.ContentType, cache, CancellationToken.None);
                        if (!OwnsAction() ||
                            metadata != ComposerAttachmentMetadataAdmission.Allowed) return;

                        // This is the logical start of adding inspected bytes
                        // to the draft. The earlier read was not a retained
                        // permit if the ledger became saturated or closed.
                        var effectAdmission = TryAdmitFilesInspectedEffect(
                            ticket, read, candidateBytes);
                        if (!effectAdmission.IsAdmitted)
                        {
                            bool Owns() => OwnsAction() && OwnsFilesSurfaceRowTicket(ticket);
                            if (effectAdmission.State == FilesUnsafeContentBlockLedger.Decision.Blocked)
                            {
                                var observed = filesUnsafeContentBlockLedger.Observe(ticket.Item.Attachment);
                                var blockReason = observed.CurrentInspectionDetail ?? "Unsafe content was detected.";
                                row.AttachmentActions.BlockUnsafeContent(blockReason, Owns);
                                if (!Owns()) return;
                                PropagateFilesUnsafeBlockToVisibleRows(
                                    ticket, ticket.Item.Attachment, blockReason, saturated: false, Owns);
                            }
                            else if (effectAdmission.State == FilesUnsafeContentBlockLedger.Decision.HeldSaturated)
                            {
                                PropagateFilesUnsafeBlockToVisibleRows(
                                    ticket, ticket.Item.Attachment, reason: null, saturated: true, Owns);
                            }
                            if (!Owns()) return;
                            _ = TryPublishFilesComposerFeedback(ticket, OwnsAction,
                                "The inspected file can no longer be admitted. Refresh Files before adding it to a draft.",
                                "Draft attachment admission needs review", headline);
                            return;
                        }
                        if (!OwnsAction() || !OwnsFilesSurfaceRowTicket(ticket)) return;

                        var copied = new ComposerAttachmentViewModel(
                            row.Name, row.ContentType, candidateBytes,
                            RemoveComposerAttachment);
                        try { owner.Add(copied); }
                        finally { retainedByComposer = owner.Contains(copied); }
                        if (!retainedByComposer || !OwnsAction() ||
                            !OwnsFilesSurfaceRowTicket(ticket)) return;
                        IsComposerOpen = true;
                        if (!OwnsAction() || !owner.Contains(copied)) return;
                        if (!TryPublishFilesComposerFeedback(ticket, OwnsAction,
                                $"Added {row.Name} to the open draft. Review recipients and content before sending.",
                                "Attachment added to draft", headline)) return;
                        if (OwnsAction() && owner.Contains(copied))
                            AddAudit("User", "Attachment reused in draft", "One attachment");
                    }, beforeSubmission: () =>
                        VerifyCurrentFilesSourceAsync(ticket, closeToken),
                    ownsAction: OwnsAction);
            }
            finally
            {
                if (!retainedByComposer && bytes is not null)
                    CryptographicOperations.ZeroMemory(bytes);
            }
        }
    }
}
