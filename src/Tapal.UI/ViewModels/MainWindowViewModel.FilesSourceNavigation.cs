using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private long filesSourceNavigationIntent;

    private async Task NavigateFilesSourceMailAsync(AttachmentMemoryItemViewModel row)
    {
        if (statusPresentationActor is not { IsCurrentActor: true } ||
            CaptureFilesSurfaceRowTicket(row) is not { } captured)
            return;

        // A second click, including a click on the same row, revokes the older
        // source attempt before its first callback or local verification.
        var intent = Interlocked.Increment(ref filesSourceNavigationIntent);
        var rowIntent = row.ReserveSourceAction();
        var headline = CaptureFilesActionHeadline();
        bool OwnsAttempt() => intent == Volatile.Read(ref filesSourceNavigationIntent) &&
            row.OwnsSourceAction(rowIntent) && !filesPageAdmissionClosed && !disposed;
        var item = captured.Item;
        var attachmentIncarnation = item.AttachmentRowIncarnationToken;
        if (string.IsNullOrWhiteSpace(item.AccountIncarnationId) ||
            string.IsNullOrWhiteSpace(item.SourceMessageLocalIncarnationToken) ||
            string.IsNullOrWhiteSpace(item.AttachmentRowIncarnationToken))
        {
            _ = TrySetFilesActionFeedback(headline,
                "This Files source has no verified lifetime. Refresh Files before opening its mail.",
                () => OwnsAttempt() && OwnsFilesSurfaceRowTicket(captured));
            return;
        }
        var claim = new MailSourceLifetimeClaim(item.AccountId,
            item.AccountIncarnationId, item.MessageId,
            item.SourceMessageLocalIncarnationToken);

        var (ticket, registration) = await VerifyFilesRowActionAsync(
            row, row.AttachmentActions, OwnsAttempt);
        if (ticket is null || registration is null)
        {
            if (OwnsAttempt() && filesRowActionWork.TryRegister(out _) is { } heldRegistration)
            {
                using (heldRegistration)
                {
                    _ = await PublishFilesRowActionAdmissionAsync(captured, filesRowActionWork.CloseToken,
                        () => _ = TrySetFilesActionFeedback(headline,
                            "The attachment source could not be confirmed. Refresh Files before opening its mail.",
                            () => OwnsAttempt() && OwnsFilesSurfaceRowTicket(captured)),
                        ownsAction: OwnsAttempt);
                }
            }
            return;
        }
        using (registration)
        {
            if (ticket.VisibleGeneration != captured.VisibleGeneration ||
                !Equals(ticket.Window, captured.Window) || !OwnsAttempt()) return;
            var closeToken = filesRowActionWork.CloseToken;
            Task<SourceMailNavigationCompletion>? navigation = null;
            bool OwnsOrigin() => OwnsAttempt() && OwnsFilesSurfaceRowTicket(ticket);
            bool OriginClaimUnchanged() => OwnsAttempt() &&
                ReferenceEquals(ticket.Row.Item, item) &&
                string.Equals(item.AccountId, claim.AccountId, StringComparison.Ordinal) &&
                string.Equals(item.AccountIncarnationId,
                    claim.AccountIncarnationId, StringComparison.Ordinal) &&
                string.Equals(item.MessageId, claim.MessageId, StringComparison.Ordinal) &&
                string.Equals(item.SourceMessageLocalIncarnationToken,
                    claim.MessageLocalIncarnationToken, StringComparison.Ordinal) &&
                string.Equals(item.AttachmentRowIncarnationToken,
                    attachmentIncarnation, StringComparison.Ordinal);
            var dispatched = await PublishFilesRowActionAdmissionAsync(ticket, closeToken,
                () =>
                {
                    if (OwnsOrigin())
                        navigation = NavigateToVerifiedMailSourceAsync(
                            claim, OwnsOrigin, OriginClaimUnchanged, closeToken,
                            ct => VerifyCurrentFilesSourceAsync(ticket, ct));
                }, beforeSubmission: () =>
                    VerifyCurrentFilesSourceAsync(ticket, closeToken),
                    ownsAction: OwnsAttempt);
            if (!dispatched && navigation is null)
            {
                _ = await PublishFilesRowActionAdmissionAsync(ticket, closeToken,
                    () => _ = TrySetFilesActionFeedback(headline,
                        "The attachment source could not be confirmed. Refresh Files before opening its mail.",
                        OwnsOrigin), ownsAction: OwnsAttempt);
            }
            // The navigator intentionally switches away from Files. Its task
            // is retained and joined even if the row handoff's post-callback
            // Files-ticket check is false because that switch already began.
            if (navigation is null) return;
            try
            {
                var completed = await navigation;
                if (completed.Kind == SourceMailNavigationKind.Held && OwnsAttempt())
                {
                    _ = await PublishFilesRowActionAdmissionAsync(ticket, closeToken,
                        () => _ = TrySetFilesActionFeedback(headline,
                            "The attachment source could not be confirmed. Refresh Files before opening its mail.",
                            OwnsOrigin), ownsAction: OwnsAttempt);
                }
            }
            catch (OperationCanceledException) when (closeToken.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Files source navigation outcome held: {error.GetType().Name}");
            }
        }
    }
}
