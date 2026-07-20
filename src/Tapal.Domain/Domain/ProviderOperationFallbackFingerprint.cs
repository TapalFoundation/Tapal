using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tapal.Core.Mime;

namespace Tapal.Core.Domain;

public sealed record ProviderOperationFallbackCriteria(
    string SearchFrom,
    string SearchSubject,
    DateTimeOffset WindowStart,
    DateTimeOffset WindowEnd,
    string Fingerprint);

public sealed record ProviderOperationFallbackMatchResult(
    int ExactMatchCount,
    bool SearchComplete)
{
    public bool HasUniqueExactMatch => SearchComplete && ExactMatchCount == 1;
}

public static partial class ProviderOperationFallbackFingerprint
{
    private static readonly TimeSpan WindowBeforeAttempt = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan WindowAfterAttempt = TimeSpan.FromMinutes(15);

    public static bool TryCreate(
        QueuedMailOperation operation,
        out ProviderOperationFallbackCriteria criteria)
    {
        criteria = default!;
        SendMailRequest request;
        try
        {
            request = operation.Kind switch
            {
                MessageOperationKind.Send =>
                    ProviderNeutralMailOperationPayloads.Deserialize<SendMailRequest>(operation),
                MessageOperationKind.SaveDraft =>
                    ProviderNeutralMailOperationPayloads.Deserialize<SaveDraftOperation>(operation).Draft,
                _ => throw new NotSupportedException()
            };
        }
        catch (Exception exception) when (
            exception is JsonException or InvalidOperationException or NotSupportedException)
        {
            return false;
        }

        var searchFrom = NormalizeAddress(request.From);
        if (string.IsNullOrWhiteSpace(searchFrom))
        {
            return false;
        }

        var attemptedAt = operation.LastAttemptAt ?? operation.CreatedAt;
        criteria = new ProviderOperationFallbackCriteria(
            searchFrom,
            NormalizeSubject(request.Subject),
            attemptedAt - WindowBeforeAttempt,
            attemptedAt + WindowAfterAttempt,
            Fingerprint(request));
        return true;
    }

    public static bool Matches(
        ProviderOperationFallbackCriteria criteria,
        byte[] rawMime,
        DateTimeOffset providerTimestamp)
    {
        if (providerTimestamp < criteria.WindowStart || providerTimestamp > criteria.WindowEnd)
        {
            return false;
        }

        ParsedMimeMessage parsed;
        try
        {
            parsed = SimpleMimeParser.Parse(Encoding.UTF8.GetString(rawMime), "fallback-candidate");
        }
        catch (Exception exception) when (exception is FormatException or InvalidOperationException)
        {
            return false;
        }

        var candidate = new SendMailRequest(
            parsed.From,
            parsed.To,
            parsed.Cc,
            parsed.Bcc,
            parsed.Subject,
            parsed.PlainTextBody,
            parsed.HtmlBody,
            parsed.Attachments
                .Select(attachment => new RemoteAttachment(
                    attachment.FileName,
                    attachment.ContentType,
                    attachment.Content))
                .ToArray());
        return CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(criteria.Fingerprint),
            Convert.FromHexString(Fingerprint(candidate)));
    }

    private static string Fingerprint(SendMailRequest request)
    {
        var normalized = new ProviderOperationCanonicalMessage(
            NormalizeAddress(request.From),
            NormalizeAddresses(request.To),
            NormalizeAddresses(request.Cc),
            NormalizeAddresses(request.Bcc),
            NormalizeSubject(request.Subject),
            string.IsNullOrWhiteSpace(request.HtmlBody) ? "text" : "html",
            NormalizeBody(string.IsNullOrWhiteSpace(request.HtmlBody)
                ? request.PlainTextBody
                : request.HtmlBody!),
            request.Attachments
                .Select(attachment => new ProviderOperationCanonicalAttachment(
                    NormalizeSubject(attachment.FileName),
                    attachment.ContentType.Trim().ToLowerInvariant(),
                    Convert.ToHexStringLower(SHA256.HashData(attachment.Content))))
                .OrderBy(attachment => attachment.FileName, StringComparer.Ordinal)
                .ThenBy(attachment => attachment.ContentType, StringComparer.Ordinal)
                .ThenBy(attachment => attachment.ContentDigest, StringComparer.Ordinal)
                .ToArray());
        return Convert.ToHexStringLower(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(
                normalized,
                DomainJsonSerializerContext.Default.ProviderOperationCanonicalMessage)));
    }

    private static string NormalizeAddress(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        try
        {
            return new MailAddress(trimmed).Address.Trim().ToLowerInvariant();
        }
        catch (FormatException)
        {
            var angleStart = trimmed.LastIndexOf('<');
            var angleEnd = trimmed.LastIndexOf('>');
            return angleStart >= 0 && angleEnd > angleStart
                ? trimmed[(angleStart + 1)..angleEnd].Trim().ToLowerInvariant()
                : trimmed.ToLowerInvariant();
        }
    }

    private static IReadOnlyList<string> NormalizeAddresses(IReadOnlyList<string> values) =>
        values
            .Select(NormalizeAddress)
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static string NormalizeSubject(string value) =>
        WhitespaceRegex().Replace(value.Normalize(NormalizationForm.FormKC).Trim(), " ");

    private static string NormalizeBody(string value) =>
        value.Normalize(NormalizationForm.FormKC)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .TrimEnd();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();

}

internal sealed record ProviderOperationCanonicalMessage(
    string From,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    IReadOnlyList<string> Bcc,
    string Subject,
    string BodyKind,
    string Body,
    IReadOnlyList<ProviderOperationCanonicalAttachment> Attachments);

internal sealed record ProviderOperationCanonicalAttachment(
    string FileName,
    string ContentType,
    string ContentDigest);
