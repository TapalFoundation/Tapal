using System.Diagnostics;
using Tapal.App.Services;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private sealed record MessageLinkReviewAdmission(
        MailReaderAdmissionWitness ReaderAdmission,
        VerifiedMailReaderReceipt Reader,
        MessageDetailViewModel Detail,
        SafeMessageLink Link,
        long IntentRevision,
        long StatusAssignmentVersion);

    private long messageLinkReviewIntentRevision;
    private int messageLinkReviewProjectionHeld;

    private MessageLinkReviewAdmission? CaptureMessageLinkReviewAdmission(
        SafeMessageLink? link, long intent)
    {
        if (link is null ||
            CaptureCurrentVerifiedMailReader() is not
                { Completion.Kind: MailReaderCompletionKind.VerifiedContent } reader ||
            !ReferenceEquals(reader.Completion.VerifiedDetail, SelectedMessageDetail) ||
            !SelectedMessageDetail.Links.Any(candidate => ReferenceEquals(candidate, link)))
            return null;
        var admission = new MessageLinkReviewAdmission(
            CaptureMailReaderAdmissionWitness(), reader, SelectedMessageDetail,
            link, intent, Interlocked.Read(ref forwardStatusAssignmentVersion));
        return OwnsMessageLinkReviewAdmission(admission) ? admission : null;
    }

    private bool OwnsMessageLinkReviewAdmission(MessageLinkReviewAdmission admission) =>
        Interlocked.Read(ref messageLinkReviewIntentRevision) ==
            admission.IntentRevision &&
        OwnsMailReaderAdmissionWitness(admission.ReaderAdmission) &&
        ReferenceEquals(CaptureCurrentVerifiedMailReader(), admission.Reader) &&
        ReferenceEquals(SelectedMessageDetail, admission.Detail) &&
        ReferenceEquals(admission.Reader.Completion.VerifiedDetail, admission.Detail) &&
        admission.Detail.Links.Any(candidate => ReferenceEquals(candidate, admission.Link));

    private async Task ReviewMessageLinkOwnedAsync(SafeMessageLink? link)
    {
        if (disposed || statusPresentationActor is { IsCurrentActor: false }) return;
        var intent = Interlocked.Increment(ref messageLinkReviewIntentRevision);
        Volatile.Write(ref messageLinkReviewProjectionHeld, 1);
        messageLinkReviewProducers.RevokeCurrent();
        var admission = CaptureMessageLinkReviewAdmission(link, intent);
        try { OpenReviewedMessageLinkCommand.NotifyCanExecuteChanged(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Link review eligibility held: {error.GetType().Name}");
            return;
        }
        if (admission is null || !OwnsMessageLinkReviewAdmission(admission)) return;
        var start = messageLinkReviewProducers.TryStartLatest(
            flight => RunMessageLinkReviewAsync(admission, flight));
        if (start.Admission != FilesPageProducerAdmission.Accepted ||
            start.Producer is null) return;
        await start.Producer.ConfigureAwait(false);
    }

    private async Task RunMessageLinkReviewAsync(
        MessageLinkReviewAdmission admission,
        FilesPageProducerCoordinator.Flight flight)
    {
        if (!flight.IsCurrent || admission.ReaderAdmission.Row is null ||
            string.IsNullOrWhiteSpace(admission.ReaderAdmission.RowLocalIncarnationToken))
            return;
        MailMessage? message;
        try
        {
            message = await queryService.ReadMessageAsync(
                admission.ReaderAdmission.RowMessageId!, flight.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (flight.Token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Link review read held: {error.GetType().Name}");
            await ReportMessageLinkReviewHoldAsync(admission, flight,
                "The message could not be confirmed. Link review remains held.")
                .ConfigureAwait(false);
            return;
        }
        if (!flight.IsCurrent || message is null || !message.HasUsableProjection ||
            !string.Equals(message.Summary.AccountId,
                admission.ReaderAdmission.RowAccountId, StringComparison.Ordinal) ||
            !string.Equals(message.Summary.Id,
                admission.ReaderAdmission.RowMessageId, StringComparison.Ordinal) ||
            !string.Equals(message.Summary.LocalIncarnationToken,
                admission.ReaderAdmission.RowLocalIncarnationToken,
                StringComparison.Ordinal) ||
            !string.Equals(message.Summary.From, admission.Detail.From,
                StringComparison.Ordinal))
        {
            await ReportMessageLinkReviewHoldAsync(admission, flight,
                "The message changed. Link review remains held.")
                .ConfigureAwait(false);
            return;
        }
        try
        {
            if (!SafeHtmlRenderer.ExtractLinks(message.HtmlBody,
                    message.PlainTextBody, message.Summary.From)
                .Contains(admission.Link))
            {
                await ReportMessageLinkReviewHoldAsync(admission, flight,
                    "This link could not be verified in the current message. Link review remains held.")
                    .ConfigureAwait(false);
                return;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Link review extraction held: {error.GetType().Name}");
            await ReportMessageLinkReviewHoldAsync(admission, flight,
                "The link safety review could not be confirmed. Link review remains held.")
                .ConfigureAwait(false);
            return;
        }
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
                PublishMessageLinkReviewOnActor(admission, flight), flight.Token)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // The review gate remains closed after any partial notification.
            Debug.WriteLine($"Link review publication held: {error.GetType().Name}");
        }
    }

    private bool PublishMessageLinkReviewOnActor(
        MessageLinkReviewAdmission admission,
        FilesPageProducerCoordinator.Flight flight)
    {
        if (!flight.IsCurrent || !OwnsMessageLinkReviewAdmission(admission))
            return false;
        var setterBefore = selectedMessageLinkSetterRevision;
        SelectedMessageLink = admission.Link;
        bool OwnsPublishedLink() =>
            flight.IsCurrent && OwnsMessageLinkReviewAdmission(admission) &&
            selectedMessageLinkSetterRevision == setterBefore + 1 &&
            ReferenceEquals(SelectedMessageLink, admission.Link);
        if (!OwnsPublishedLink()) return false;
        _ = SetStatusText(admission.Link.CanOpen
                ? $"Review destination: {admission.Link.DestinationHost}"
                : $"Blocked message link: {admission.Link.DestinationHost}",
            version => version == admission.StatusAssignmentVersion + 1 &&
                OwnsPublishedLink());
        if (!OwnsPublishedLink()) return false;
        AddAudit("TAPAL", "Message link destination reviewed",
            admission.Link.DestinationHost);
        if (!OwnsPublishedLink()) return false;
        Volatile.Write(ref messageLinkReviewProjectionHeld, 0);
        try
        {
            OpenReviewedMessageLinkCommand.NotifyCanExecuteChanged();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (OwnsPublishedLink())
                Volatile.Write(ref messageLinkReviewProjectionHeld, 1);
            Debug.WriteLine($"Link review completion held: {error.GetType().Name}");
            return false;
        }
        return OwnsPublishedLink() &&
            Volatile.Read(ref messageLinkReviewProjectionHeld) == 0;
    }

    private async Task ReportMessageLinkReviewHoldAsync(
        MessageLinkReviewAdmission admission,
        FilesPageProducerCoordinator.Flight flight, string detail)
    {
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!flight.IsCurrent ||
                    !OwnsMessageLinkReviewAdmission(admission)) return false;
                _ = SetStatusText(detail, version =>
                    version == admission.StatusAssignmentVersion + 1 &&
                    flight.IsCurrent && OwnsMessageLinkReviewAdmission(admission));
                return true;
            }, flight.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Link review hold presentation failed: {error.GetType().Name}");
        }
    }
}
