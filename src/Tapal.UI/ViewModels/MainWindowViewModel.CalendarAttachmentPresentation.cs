namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const int CalendarAttachmentExaminationLimit = 4096;
    private const int CalendarAttachmentMatchLimit = 256;
    private const int CalendarAttachmentNameCharacterLimit = 4096;
    private const int CalendarAttachmentContentTypeCharacterLimit = 1024;
    private const int CalendarAttachmentIdCharacterLimit = 65536;
    private const int CalendarAttachmentMetadataCharacterLimit = 1024 * 1024;

    private sealed record CalendarInviteAttachmentSelection(
        bool IsComplete, IReadOnlyList<AttachmentViewModel> Attachments, string? IncompleteReason);

    // This bounded snapshot is deliberately recomputed. A read-only interface
    // does not establish immutable collection ownership or a safe cache key.
    private CalendarInviteAttachmentSelection ReadCalendarInviteAttachmentPresentation() =>
        !HasSelectedMessage ? new(true, Array.Empty<AttachmentViewModel>(), null) :
        SelectedMessageDetail.MessageId != SelectedMessage?.Id || !SelectedMessageDetail.HasUsableProjection
            ? IncompleteCalendarAttachmentSelection(UnavailableMessageContentText)
            : CaptureCalendarInviteAttachmentSelection(SelectedMessageDetail.Attachments, CancellationToken.None);

    private static CalendarInviteAttachmentSelection CaptureCalendarInviteAttachmentSelection(
        Tapal.Core.Domain.MailMessage message, CancellationToken cancellationToken)
    {
        if (!message.HasUsableProjection) return IncompleteCalendarAttachmentSelection(UnavailableMessageContentText);
        var count = message.Attachments.Count;
        if (count is < 0 or > CalendarAttachmentExaminationLimit)
            return IncompleteCalendarAttachmentSelection("The message's attachment count exceeds the calendar detection limit.");
        var items = new AttachmentViewModel[count];
        var metadataCharacters = 0;
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var metadata = message.Attachments[index];
            if (metadata.FileName is null || metadata.FileName.Length > CalendarAttachmentNameCharacterLimit ||
                metadata.ContentType is null || metadata.ContentType.Length > CalendarAttachmentContentTypeCharacterLimit ||
                metadata.Id is null || metadata.Id.Length is 0 or > CalendarAttachmentIdCharacterLimit)
                return IncompleteCalendarAttachmentSelection("An attachment's details are missing or outside the calendar detection limits.");
            var characters = metadata.FileName.Length + metadata.ContentType.Length + metadata.Id.Length;
            if (characters > CalendarAttachmentMetadataCharacterLimit - metadataCharacters)
                return IncompleteCalendarAttachmentSelection("The message's combined attachment details exceed the calendar detection limit.");
            metadataCharacters += characters;
            items[index] = new AttachmentViewModel(metadata);
        }
        if (message.Attachments.Count != count)
            return IncompleteCalendarAttachmentSelection("The attachment selection changed while it was being checked.");
        return CaptureCalendarInviteAttachmentSelection(items, cancellationToken);
    }

    private static CalendarInviteAttachmentSelection CaptureCalendarInviteAttachmentSelection(
        IReadOnlyList<AttachmentViewModel> attachments, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var count = attachments.Count;
        if (count is < 0 or > CalendarAttachmentExaminationLimit)
            return IncompleteCalendarAttachmentSelection("The message's attachment count cannot be checked within the 4,096-attachment limit.");
        var matches = new List<AttachmentViewModel>();
        var metadataCharacters = 0;
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attachment = attachments[index];
            if (!CalendarAttachmentMetadataFits(attachment))
                return IncompleteCalendarAttachmentSelection("An attachment name or content type is missing or too long to check safely.");
            if (attachment.Id is null || attachment.Id.Length is 0 or > CalendarAttachmentIdCharacterLimit)
                return IncompleteCalendarAttachmentSelection("An attachment has a missing or oversized identifier.");
            var characters = attachment.Name.Length + attachment.ContentType.Length + attachment.Id.Length;
            if (characters > CalendarAttachmentMetadataCharacterLimit - metadataCharacters)
                return IncompleteCalendarAttachmentSelection("The message's combined attachment details exceed the calendar detection limit.");
            metadataCharacters += characters;
            if (string.IsNullOrWhiteSpace(attachment.Id))
                return IncompleteCalendarAttachmentSelection("An attachment has a missing identifier.");
            if (!IsCalendarInviteAttachment(attachment)) continue;
            if (matches.Count == CalendarAttachmentMatchLimit)
                return IncompleteCalendarAttachmentSelection("The message has more than 256 calendar attachments.");
            matches.Add(attachment);
        }
        if (attachments.Count != count)
            return IncompleteCalendarAttachmentSelection("The attachment selection changed while it was being checked.");
        cancellationToken.ThrowIfCancellationRequested();
        return new(true, Array.AsReadOnly(matches.ToArray()), null);
    }

    private static CalendarInviteAttachmentSelection IncompleteCalendarAttachmentSelection(string reason) =>
        new(false, Array.Empty<AttachmentViewModel>(), reason);

    private static bool CalendarAttachmentMetadataFits(AttachmentViewModel attachment) =>
        attachment.Name is not null && attachment.Name.Length <= CalendarAttachmentNameCharacterLimit &&
        attachment.ContentType is not null && attachment.ContentType.Length <= CalendarAttachmentContentTypeCharacterLimit;

    private static string CalendarAttachmentDisplayName(AttachmentViewModel attachment)
    {
        const int maximumPreviewCharacters = 160;
        var name = attachment.Name;
        if (name.Length <= maximumPreviewCharacters) return name;
        var length = maximumPreviewCharacters;
        if (char.IsHighSurrogate(name[length - 1])) length--;
        return name[..length] + "…";
    }
}
