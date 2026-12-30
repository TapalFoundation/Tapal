using System.Text;
using Tapal.Core.Domain;

namespace Tapal.Providers.Gmail;

// Apply the same conservative raw-MIME budget before queue persistence and
// before direct HTTP copies attachment bytes. The writer enforces the exact
// limit incrementally; this projection deliberately reserves space for all
// multipart delimiters and fixed headers, including 256 attachment parts.
internal static class GmailMimeSizeAdmission
{
    internal const int MaximumBytes = 64 * 1024 * 1024;
    private const int StructuralAllowance = 64 * 1024;

    internal static void Validate(GmailDraftRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long projected = StructuralAllowance;
        projected += GmailMimeMailboxAdmission.FormatFrom(request.From, cancellationToken).Length;
        if (request.To.Count > 0)
            projected += GmailMimeMailboxAdmission.FormatRecipients("To", request.To, cancellationToken).Length;
        if (request.Cc.Count > 0)
            projected += GmailMimeMailboxAdmission.FormatRecipients("Cc", request.Cc, cancellationToken).Length;
        projected += GmailMimeHeaderAdmission.EncodeSubject(request.Subject, cancellationToken).Length;
        if (!string.IsNullOrWhiteSpace(request.ClientOperationId))
        {
            projected += ProviderOperationIdentity.ToMessageId(request.ClientOperationId).Length;
            projected += request.ClientOperationId.Length;
        }

        var hasHtml = !string.IsNullOrWhiteSpace(request.HtmlBody);
        projected += EncodedTextLength(request.PlainTextBody,
            includeTerminalLineBreak: !hasHtml && request.Attachments.Count == 0,
            cancellationToken: cancellationToken);
        if (hasHtml)
            projected += EncodedTextLength(request.HtmlBody!,
                includeTerminalLineBreak: false, cancellationToken: cancellationToken);

        foreach (var attachment in request.Attachments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var headers = GmailMimeAttachmentFileNameAdmission.Format(
                attachment.ContentType, attachment.FileName, cancellationToken);
            projected += headers.ContentType.Length + headers.ContentDisposition.Length;
            projected += EncodedBase64Length(attachment.Content.Length);
            if (projected > MaximumBytes) throw Limit();
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (projected > MaximumBytes) throw Limit();
    }

    private static long EncodedTextLength(string body, bool includeTerminalLineBreak,
        CancellationToken cancellationToken)
    {
        long bytes = Encoding.UTF8.GetByteCount(body);
        for (var index = 0; index < body.Length; index++)
        {
            if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (body[index] == '\r')
            {
                if (index + 1 < body.Length && body[index + 1] == '\n') index++;
                else bytes++;
            }
            else if (body[index] == '\n') bytes++;
        }
        if (includeTerminalLineBreak) bytes += 2;
        return EncodedBase64Length(bytes);
    }

    private static long EncodedBase64Length(long bytes)
    {
        var characters = 4 * ((bytes + 2) / 3);
        return characters + 2 * ((characters + 75) / 76);
    }

    internal static InvalidOperationException Limit() =>
        new("Gmail MIME exceeds the local 64 MiB raw-message limit. Review the message before retrying; no Gmail send or draft request was created.");
}
