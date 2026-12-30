using Tapal.Core.Domain;

namespace Tapal.Providers.Gmail;

// Text leaves use base64 transfer, whose alphabet cannot form a boundary
// delimiter. Retain conservative source-line checks for boundary selection.
internal static class GmailMimeBoundaryAdmission
{
    private const int MaximumCandidates = 4;

    internal static string Choose(GmailDraftRequest request, CancellationToken cancellationToken,
        string? excludedBoundary = null, Func<string>? candidateFactory = null)
    {
        var hasHtml = !string.IsNullOrWhiteSpace(request.HtmlBody);
        for (var candidate = 0; candidate < MaximumCandidates; candidate++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var boundary = candidateFactory?.Invoke() ?? $"tapal-{Guid.NewGuid():N}";
            if (!string.IsNullOrWhiteSpace(boundary) &&
                !string.Equals(boundary, excludedBoundary, StringComparison.Ordinal) &&
                !ContainsDelimiterPrefix(request.PlainTextBody, $"--{boundary}", cancellationToken) &&
                (!hasHtml || !ContainsDelimiterPrefix(request.HtmlBody!, $"--{boundary}", cancellationToken)))
                return boundary;
        }

        throw new InvalidOperationException(
            "Gmail could not choose a unique multipart boundary. Review the message before retrying; no new Gmail send or draft request was made.");
    }

    private static bool ContainsDelimiterPrefix(
        string body,
        string delimiter,
        CancellationToken cancellationToken)
    {
        var atLineStart = true;
        var prefix = delimiter.AsSpan();
        for (var index = 0; index < body.Length; index++)
        {
            if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (atLineStart && body.AsSpan(index).StartsWith(prefix, StringComparison.Ordinal))
                return true;

            // The transfer writer maps CR, LF and CRLF to canonical CRLF.
            // Each makes the next source character start a source line.
            atLineStart = body[index] is '\r' or '\n';
        }

        cancellationToken.ThrowIfCancellationRequested();
        return false;
    }
}
