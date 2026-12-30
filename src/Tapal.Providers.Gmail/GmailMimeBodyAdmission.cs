using Tapal.Core.Domain;

namespace Tapal.Providers.Gmail;

// Source admission for UTF-8 text leaves before their 7bit base64 transfer
// projection. Keep the decoded text bounds and CR/LF normalization checks;
// this does not establish that a live provider accepts the resulting message.
internal static class GmailMimeBodyAdmission
{
    private const int MaximumDecodedLineOctets = 998;

    internal static void ValidateEmittedParts(GmailDraftRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.PlainTextBody is null ||
            request.PlainTextBody.Length > DraftRequestCapture.MaximumTextCharacters ||
            (request.HtmlBody is not null &&
             request.HtmlBody.Length > DraftRequestCapture.MaximumTextCharacters))
            throw Unsupported();

        ValidatePart(request.PlainTextBody, cancellationToken);
        if (!string.IsNullOrWhiteSpace(request.HtmlBody))
            ValidatePart(request.HtmlBody!, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static void ValidatePart(string body, CancellationToken cancellationToken)
    {
        var lineOctets = 0;
        for (var index = 0; index < body.Length; index++)
        {
            if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            var character = body[index];
            if (character is '\r' or '\n')
            {
                if (character == '\r' && index + 1 < body.Length && body[index + 1] == '\n')
                    index++;
                lineOctets = 0;
                continue;
            }
            if (character == '\0') throw Unsupported();
            if (char.IsHighSurrogate(character))
            {
                if (++index >= body.Length || !char.IsLowSurrogate(body[index]))
                    throw Unsupported();
                lineOctets += 4;
            }
            else if (char.IsLowSurrogate(character))
            {
                throw Unsupported();
            }
            else
            {
                lineOctets += character <= 0x7f ? 1 : character <= 0x7ff ? 2 : 3;
            }
            if (lineOctets > MaximumDecodedLineOctets) throw Unsupported();
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static InvalidOperationException Unsupported() =>
        new("Gmail cannot serialize the selected body as bounded UTF-8 MIME text. Review the message before retrying; no new Gmail send or draft request was made.");
}
