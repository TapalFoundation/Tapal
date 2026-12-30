// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Text;
using System.Text.RegularExpressions;

namespace Tapal.Core.Attachments;

public enum LocalAttachmentSearchDisposition
{
    Matched = 0,
    NoMatch = 1,
    ConsentRequired = 2,
    RefusedEncryptedOrOpaque = 3,
    OversizedUnsupported = 4,
    UnsupportedMediaType = 5
}

public sealed record LocalAttachmentSearchCandidate(
    string AttachmentId,
    string FileName,
    string MediaType,
    bool IsEncryptedOrSignedPayload,
    byte[] RawBytes);

public sealed record LocalAttachmentContentSearchRequest(
    string Query,
    bool UserConsentedToContentIndexing,
    IReadOnlyList<LocalAttachmentSearchCandidate> Candidates);

public sealed record LocalAttachmentSearchMatch(
    string AttachmentId,
    string FileName,
    LocalAttachmentSearchDisposition Disposition,
    string? Snippet);

public sealed record LocalAttachmentSearchResult(
    LocalAttachmentSearchDisposition OverallDisposition,
    int MatchedCount,
    int UnsupportedOrHeldCount,
    IReadOnlyList<LocalAttachmentSearchMatch> Entries);

/// <summary>
/// Consent-gated, size-bounded local attachment content search limited strictly to safely
/// decoded text formats while refusing encrypted/opaque/binary payloads without execution.
/// </summary>
public static partial class LocalAttachmentContentSearchGuard
{
    public const int MaximumInspectableBytes = 4 * 1024 * 1024;

    private static readonly HashSet<string> SupportedTextMediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "text/plain",
        "text/markdown",
        "text/csv",
        "application/json",
        "text/html"
    };

    private static readonly HashSet<string> OpaqueCryptoMediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/pkcs7-mime",
        "application/pkcs7-signature",
        "application/pgp-encrypted",
        "application/pgp-signature",
        "multipart/encrypted"
    };

    public static LocalAttachmentSearchResult Search(LocalAttachmentContentSearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Query);

        if (!request.UserConsentedToContentIndexing)
        {
            var blocked = request.Candidates
                .Select(c => new LocalAttachmentSearchMatch(
                    c.AttachmentId, c.FileName, LocalAttachmentSearchDisposition.ConsentRequired,
                    "Attachment content search requires explicit local-indexing consent."))
                .ToArray();
            return new(LocalAttachmentSearchDisposition.ConsentRequired, 0, blocked.Length, blocked);
        }

        var query = request.Query.Trim();
        var entries = new List<LocalAttachmentSearchMatch>(request.Candidates.Count);
        var matched = 0;
        var held = 0;

        foreach (var candidate in request.Candidates)
        {
            var mediaType = candidate.MediaType.Split(';', 2)[0].Trim();
            if (candidate.IsEncryptedOrSignedPayload || OpaqueCryptoMediaTypes.Contains(mediaType))
            {
                held++;
                entries.Add(new(candidate.AttachmentId, candidate.FileName,
                    LocalAttachmentSearchDisposition.RefusedEncryptedOrOpaque,
                    "Encrypted or cryptographic attachment kept opaque."));
                continue;
            }

            if (candidate.RawBytes.Length > MaximumInspectableBytes)
            {
                held++;
                entries.Add(new(candidate.AttachmentId, candidate.FileName,
                    LocalAttachmentSearchDisposition.OversizedUnsupported,
                    $"Attachment exceeds {MaximumInspectableBytes} byte safe-decode limit."));
                continue;
            }

            if (!SupportedTextMediaTypes.Contains(mediaType))
            {
                held++;
                entries.Add(new(candidate.AttachmentId, candidate.FileName,
                    LocalAttachmentSearchDisposition.UnsupportedMediaType,
                    $"Attachment content search unsupported for {mediaType}."));
                continue;
            }

            var decoded = DecodeSafeText(mediaType, candidate.RawBytes);
            var hitIndex = decoded.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            if (hitIndex >= 0)
            {
                matched++;
                var start = Math.Max(0, hitIndex - 24);
                var len = Math.Min(decoded.Length - start, query.Length + 64);
                entries.Add(new(candidate.AttachmentId, candidate.FileName,
                    LocalAttachmentSearchDisposition.Matched,
                    decoded.Substring(start, len)));
            }
            else
            {
                entries.Add(new(candidate.AttachmentId, candidate.FileName,
                    LocalAttachmentSearchDisposition.NoMatch, null));
            }
        }

        var overall = matched > 0
            ? LocalAttachmentSearchDisposition.Matched
            : held > 0 && held == entries.Count
                ? entries[0].Disposition
                : LocalAttachmentSearchDisposition.NoMatch;
        return new(overall, matched, held, entries);
    }

    private static string DecodeSafeText(string mediaType, byte[] rawBytes)
    {
        var text = Encoding.UTF8.GetString(rawBytes);
        if (!string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase))
            return text;

        text = ScriptOrStyleRegex().Replace(text, " ");
        text = HtmlTagRegex().Replace(text, " ");
        return text;
    }

    [GeneratedRegex("<(script|style)[^>]*>.*?</\\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScriptOrStyleRegex();

    [GeneratedRegex("<[^>]+>", RegexOptions.Singleline)]
    private static partial Regex HtmlTagRegex();
}
