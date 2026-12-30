using Tapal.Core.Domain;
using Tapal.Providers.Shared;

namespace Tapal.Providers.ImapSmtp.Protocol;

// Holds the bounded private attachment arrays until the MIME send or append
// finishes. Callers must not mutate their source arrays during this capture.
internal sealed class OutboundMimeRequestCapture : IDisposable
{
    private readonly OutboundQueuePayloadAdmission.Lists<RemoteAttachment> lists;

    private OutboundMimeRequestCapture(
        SendMailRequest request, OutboundQueuePayloadAdmission.Lists<RemoteAttachment> lists)
    {
        Request = request;
        this.lists = lists;
    }

    internal SendMailRequest Request { get; }

    internal static OutboundMimeRequestCapture Capture(
        SendMailRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var lists = OutboundQueuePayloadAdmission.Capture(
            request.From, request.To, request.Cc, request.Bcc,
            request.Subject, request.PlainTextBody, request.HtmlBody,
            request.ClientOperationId, request.Attachments,
            static attachment => new OutboundQueuePayloadAdmission.AttachmentFields(
                null, attachment.FileName, attachment.ContentType, attachment.Content),
            static fields => new RemoteAttachment(fields.FileName!, fields.ContentType!, fields.Content!),
            requireAttachmentId: false, draftsFolderProviderPath: null,
            requireDraftsFolder: false, token: cancellationToken);
        try
        {
            return new OutboundMimeRequestCapture(request with
            {
                To = lists.To, Cc = lists.Cc, Bcc = lists.Bcc,
                Attachments = lists.Attachments
            }, lists);
        }
        catch
        {
            lists.Dispose();
            throw;
        }
    }

    public void Dispose() => lists.Dispose();
}

