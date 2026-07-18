using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Tapal.Core.Mime;

public sealed record ParsedMimeAttachment(
    string FileName,
    string ContentType,
    byte[] Content);

public sealed record ParsedMimeMessage(
    string MessageId,
    string From,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    IReadOnlyList<string> Bcc,
    string Subject,
    DateTimeOffset Date,
    string PlainTextBody,
    string? HtmlBody,
    IReadOnlyList<ParsedMimeAttachment> Attachments);

public static partial class SimpleMimeParser
{
    public static ParsedMimeMessage Parse(string rawMessage, string fallbackId)
    {
        var (headers, body) = SplitHeadersAndBody(rawMessage);
        var headerMap = ParseHeaders(headers);
        var subject = DecodeHeader(headerMap.GetValueOrDefault("Subject") ?? "(No subject)");
        var plainText = ExtractTextBody(headerMap, body, "text/plain") ?? StripHtml(ExtractTextBody(headerMap, body, "text/html") ?? body);
        var html = ExtractTextBody(headerMap, body, "text/html");
        var attachments = ExtractAttachments(headerMap, body);

        return new ParsedMimeMessage(
            headerMap.GetValueOrDefault("Message-ID")?.Trim('<', '>', ' ') ??
            headerMap.GetValueOrDefault("Message-Id")?.Trim('<', '>', ' ') ??
            fallbackId,
            DecodeHeader(headerMap.GetValueOrDefault("From") ?? string.Empty),
            SplitAddresses(headerMap.GetValueOrDefault("To")),
            SplitAddresses(headerMap.GetValueOrDefault("Cc")),
            SplitAddresses(headerMap.GetValueOrDefault("Bcc")),
            subject,
            ParseDate(headerMap.GetValueOrDefault("Date")),
            plainText.Trim(),
            html?.Trim(),
            attachments);
    }

    private static (string Headers, string Body) SplitHeadersAndBody(string rawMessage)
    {
        var marker = rawMessage.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var markerLength = 4;
        if (marker < 0)
        {
            marker = rawMessage.IndexOf("\n\n", StringComparison.Ordinal);
            markerLength = 2;
        }

        return marker < 0
            ? (rawMessage, string.Empty)
            : (rawMessage[..marker], rawMessage[(marker + markerLength)..]);
    }

    private static Dictionary<string, string> ParseHeaders(string headers)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? currentName = null;
        foreach (var line in headers.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (line.StartsWith(' ') || line.StartsWith('\t'))
            {
                if (currentName is not null)
                {
                    map[currentName] = $"{map[currentName]} {line.Trim()}";
                }

                continue;
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                continue;
            }

            currentName = line[..colon];
            map[currentName] = line[(colon + 1)..].Trim();
        }

        return map;
    }

    private static string? ExtractTextBody(
        IReadOnlyDictionary<string, string> headers,
        string body,
        string contentType)
    {
        var contentTypeHeader = headers.GetValueOrDefault("Content-Type") ?? string.Empty;
        if (!contentTypeHeader.Contains("multipart/", StringComparison.OrdinalIgnoreCase))
        {
            return contentTypeHeader.Contains(contentType, StringComparison.OrdinalIgnoreCase) ||
                   contentType == "text/plain"
                ? DecodeTransfer(body, headers.GetValueOrDefault("Content-Transfer-Encoding"))
                : null;
        }

        var boundary = BoundaryRegex().Match(contentTypeHeader).Groups["boundary"].Value;
        if (string.IsNullOrWhiteSpace(boundary))
        {
            return null;
        }

        foreach (var part in body.Split($"--{boundary}", StringSplitOptions.RemoveEmptyEntries))
        {
            var (partHeadersRaw, partBody) = SplitHeadersAndBody(part.Trim('\r', '\n'));
            var partHeaders = ParseHeaders(partHeadersRaw);
            if ((partHeaders.GetValueOrDefault("Content-Type") ?? string.Empty)
                .Contains(contentType, StringComparison.OrdinalIgnoreCase))
            {
                return DecodeTransfer(partBody, partHeaders.GetValueOrDefault("Content-Transfer-Encoding"));
            }
        }

        return null;
    }

    private static string DecodeTransfer(string body, string? encoding)
    {
        if (string.Equals(encoding, "base64", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return Encoding.UTF8.GetString(Convert.FromBase64String(body.Trim()));
            }
            catch (FormatException)
            {
                return body;
            }
        }

        if (string.Equals(encoding, "quoted-printable", StringComparison.OrdinalIgnoreCase))
        {
            return QuotedPrintableRegex().Replace(
                body.Replace("=\r\n", string.Empty, StringComparison.Ordinal)
                    .Replace("=\n", string.Empty, StringComparison.Ordinal),
                match => ((char)Convert.ToInt32(match.Groups[1].Value, 16)).ToString());
        }

        return body;
    }

    private static IReadOnlyList<ParsedMimeAttachment> ExtractAttachments(
        IReadOnlyDictionary<string, string> headers,
        string body)
    {
        var attachments = new List<ParsedMimeAttachment>();
        ExtractAttachments(headers, body, attachments);
        return attachments;
    }

    private static void ExtractAttachments(
        IReadOnlyDictionary<string, string> headers,
        string body,
        ICollection<ParsedMimeAttachment> attachments)
    {
        var contentTypeHeader = headers.GetValueOrDefault("Content-Type") ?? string.Empty;
        if (!contentTypeHeader.Contains("multipart/", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var boundary = BoundaryRegex().Match(contentTypeHeader).Groups["boundary"].Value;
        if (string.IsNullOrWhiteSpace(boundary))
        {
            return;
        }

        foreach (var part in body.Split($"--{boundary}", StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmedPart = part.Trim('\r', '\n');
            if (trimmedPart is "--" || trimmedPart.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            var (partHeadersRaw, partBody) = SplitHeadersAndBody(trimmedPart);
            var partHeaders = ParseHeaders(partHeadersRaw);
            var partContentTypeHeader = partHeaders.GetValueOrDefault("Content-Type") ?? string.Empty;
            if (partContentTypeHeader.Contains("multipart/", StringComparison.OrdinalIgnoreCase))
            {
                ExtractAttachments(partHeaders, partBody, attachments);
                continue;
            }

            var disposition = partHeaders.GetValueOrDefault("Content-Disposition") ?? string.Empty;
            var fileName = DecodeMimeParameter(
                GetHeaderParameter(disposition, "filename*") ??
                GetHeaderParameter(disposition, "filename") ??
                GetHeaderParameter(partContentTypeHeader, "name*") ??
                GetHeaderParameter(partContentTypeHeader, "name"));
            if (string.IsNullOrWhiteSpace(fileName) ||
                !disposition.Contains("attachment", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            attachments.Add(new ParsedMimeAttachment(
                fileName,
                NormalizeContentType(partContentTypeHeader),
                DecodeTransferBytes(partBody, partHeaders.GetValueOrDefault("Content-Transfer-Encoding"))));
        }
    }

    private static byte[] DecodeTransferBytes(string body, string? encoding)
    {
        if (string.Equals(encoding, "base64", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return Convert.FromBase64String(body.Trim());
            }
            catch (FormatException)
            {
                return Encoding.UTF8.GetBytes(body);
            }
        }

        return Encoding.UTF8.GetBytes(DecodeTransfer(body, encoding));
    }

    private static string NormalizeContentType(string value)
    {
        var contentType = value.Split(';', 2)[0].Trim();
        return string.IsNullOrWhiteSpace(contentType)
            ? "application/octet-stream"
            : contentType;
    }

    private static string? GetHeaderParameter(string header, string parameterName)
    {
        foreach (var segment in header.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = segment.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0)
            {
                continue;
            }

            var name = segment[..equals].Trim();
            if (!string.Equals(name, parameterName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return segment[(equals + 1)..].Trim().Trim('"');
        }

        return null;
    }

    private static string DecodeMimeParameter(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        var encodedMarker = trimmed.IndexOf("''", StringComparison.Ordinal);
        if (encodedMarker >= 0 && encodedMarker + 2 < trimmed.Length)
        {
            trimmed = trimmed[(encodedMarker + 2)..];
            try
            {
                return Uri.UnescapeDataString(trimmed);
            }
            catch (UriFormatException)
            {
                return trimmed;
            }
        }

        return DecodeHeader(trimmed);
    }

    private static IReadOnlyList<string> SplitAddresses(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(DecodeHeader)
                .ToArray();

    private static string DecodeHeader(string value)
    {
        // Minimal encoded-word support; enough for imported previews without pulling a MIME dependency into Core.
        return EncodedWordRegex().Replace(value, match =>
        {
            try
            {
                var encoding = match.Groups["encoding"].Value.ToUpperInvariant();
                var bytes = encoding == "B"
                    ? Convert.FromBase64String(match.Groups["value"].Value)
                    : Encoding.ASCII.GetBytes(
                        QuotedPrintableRegex().Replace(
                            match.Groups["value"].Value.Replace('_', ' '),
                            item => ((char)Convert.ToInt32(item.Groups[1].Value, 16)).ToString()));
                return Encoding.UTF8.GetString(bytes);
            }
            catch (FormatException)
            {
                return match.Value;
            }
        });
    }

    private static DateTimeOffset ParseDate(string? value) =>
        DateTimeOffset.TryParse(value, out var parsed) ? parsed : DateTimeOffset.UtcNow;

    private static string StripHtml(string value) =>
        WebUtility.HtmlDecode(HtmlTagRegex().Replace(value, " "));

    [GeneratedRegex("boundary=\"?(?<boundary>[^\";]+)\"?", RegexOptions.IgnoreCase)]
    private static partial Regex BoundaryRegex();

    [GeneratedRegex("=([0-9A-Fa-f]{2})")]
    private static partial Regex QuotedPrintableRegex();

    [GeneratedRegex(@"=\?(?<charset>[^?]+)\?(?<encoding>[BQbq])\?(?<value>[^?]+)\?=")]
    private static partial Regex EncodedWordRegex();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTagRegex();
}
