using System.Net;
using System.Security.Cryptography;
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
    private const int MaximumContinuedFileNameHeaderCharacters = 16 * 1024;
    private const int MaximumContinuedFileNameSections = 256;
    private const int MaximumContinuedFileNameEncodedCharacters = 16 * 1024;
    private const int MaximumContinuedFileNameCharacters = 4096;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Encoding StrictAscii = Encoding.GetEncoding("us-ascii",
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    private readonly record struct FileNameSection(string Value, bool Encoded, bool Quoted);

    public static ParsedMimeMessage Parse(string rawMessage, string fallbackId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (headers, body) = SplitHeadersAndBody(rawMessage);
        var headerMap = ParseHeaders(headers, cancellationToken);
        var subject = DecodeHeader(headerMap.GetValueOrDefault("Subject") ?? "(No subject)");
        var messageId = headerMap.GetValueOrDefault("Message-ID")?.Trim('<', '>', ' ');
        if (string.IsNullOrWhiteSpace(messageId))
        {
            messageId = fallbackId;
        }
        var content = new MessageContent();
        try
        {
            ReadEntity(headerMap, body, content, 0, cancellationToken);
            var plainText = content.PlainText ?? StripHtml(content.Html ??
                (content.MalformedMultipart ? body : string.Empty), cancellationToken);
            var html = content.Html;
            cancellationToken.ThrowIfCancellationRequested();

            return new ParsedMimeMessage(
                messageId,
                DecodeHeader(headerMap.GetValueOrDefault("From") ?? string.Empty),
                SplitAddresses(headerMap.GetValueOrDefault("To")),
                SplitAddresses(headerMap.GetValueOrDefault("Cc")),
                SplitAddresses(headerMap.GetValueOrDefault("Bcc")),
                subject,
                ParseDate(headerMap.GetValueOrDefault("Date")),
                plainText.Trim(),
                html?.Trim(),
                content.Attachments);
        }
        catch
        {
            foreach (var attachment in content.Attachments)
                CryptographicOperations.ZeroMemory(attachment.Content);
            throw;
        }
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

    private static Dictionary<string, string> ParseHeaders(string headers,
        CancellationToken cancellationToken)
    {
        var builders = new Dictionary<string, StringBuilder>(StringComparer.OrdinalIgnoreCase);
        string? currentName = null;
        foreach (var line in headers.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (line.StartsWith(' ') || line.StartsWith('\t'))
            {
                if (currentName is not null)
                {
                    builders[currentName].Append(' ').Append(line.Trim());
                }

                continue;
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                continue;
            }

            currentName = line[..colon];
            builders[currentName] = new StringBuilder(line[(colon + 1)..].Trim());
        }

        return builders.ToDictionary(entry => entry.Key, entry => entry.Value.ToString(),
            StringComparer.OrdinalIgnoreCase);
    }

    private sealed class MessageContent
    {
        public string? PlainText { get; set; }
        public string? Html { get; set; }
        public bool MalformedMultipart { get; set; }
        public List<ParsedMimeAttachment> Attachments { get; } = [];
    }

    private static void ReadEntity(
        IReadOnlyDictionary<string, string> headers,
        string body,
        MessageContent content,
        int depth,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Malformed deeply nested messages must not exhaust the process stack.
        if (depth >= 64)
        {
            return;
        }

        var typeHeader = headers.GetValueOrDefault("Content-Type") ?? "text/plain";
        var type = NormalizeContentType(typeHeader);
        var disposition = headers.GetValueOrDefault("Content-Disposition") ?? string.Empty;
        var continuedDispositionName = DecodeContinuedFileName(disposition, "filename", cancellationToken);
        var dispositionExtendedName = GetHeaderParameter(disposition, "filename*");
        if (continuedDispositionName is not null && dispositionExtendedName is not null)
            throw MalformedFileNameContinuation();
        string fileName;
        if (continuedDispositionName is not null)
            fileName = continuedDispositionName;
        else if (dispositionExtendedName is not null)
            fileName = DecodeMimeParameter(dispositionExtendedName);
        else
        {
            var typeExtendedName = GetHeaderParameter(typeHeader, "name*");
            var dispositionBareName = GetHeaderParameter(disposition, "filename");
            // Consider a numbered type name only without a bare disposition
            // filename; keep the old single-extended precedence below.
            var continuedTypeName = dispositionBareName is null
                ? DecodeContinuedFileName(typeHeader, "name", cancellationToken) : null;
            if (continuedTypeName is not null && typeExtendedName is not null)
                throw MalformedFileNameContinuation();
            fileName = continuedTypeName ??
                (typeExtendedName is not null ? DecodeMimeParameter(typeExtendedName) : null) ??
                DecodeHeader(dispositionBareName ??
                    GetHeaderParameter(typeHeader, "name") ?? string.Empty);
        }
        var attachment = disposition.Split(';', 2)[0].Trim()
            .Equals("attachment", StringComparison.OrdinalIgnoreCase);
        var inlineResource = headers.ContainsKey("Content-ID") &&
            !type.StartsWith("text/", StringComparison.OrdinalIgnoreCase) &&
            !type.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase);
        if (attachment || fileName.Length > 0 || inlineResource)
        {
            content.Attachments.Add(new ParsedMimeAttachment(
                fileName.Length > 0 ? fileName : "attachment",
                type,
                DecodeTransferBytes(body, headers.GetValueOrDefault("Content-Transfer-Encoding"), cancellationToken)));
            return;
        }

        if (type.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase))
        {
            var boundary = GetHeaderParameter(typeHeader, "boundary");
            var foundPart = false;
            if (!string.IsNullOrEmpty(boundary))
            {
                foreach (var part in SplitMultipart(body, boundary, cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foundPart = true;
                    var (partHeaders, partBody) = SplitHeadersAndBody(part);
                    ReadEntity(ParseHeaders(partHeaders, cancellationToken), partBody, content, depth + 1,
                        cancellationToken);
                }
            }

            // Preserve the existing readable fallback for malformed multipart input.
            content.MalformedMultipart |= !foundPart;
            return;
        }

        var encoding = headers.GetValueOrDefault("Content-Transfer-Encoding");
        var text = DecodeText(body, encoding, GetHeaderParameter(typeHeader, "charset"), cancellationToken);
        if (type.Equals("text/html", StringComparison.OrdinalIgnoreCase))
        {
            content.Html ??= text;
        }
        else if (type.Equals("text/plain", StringComparison.OrdinalIgnoreCase))
        {
            content.PlainText ??= text;
        }
    }

    private static IEnumerable<string> SplitMultipart(string body, string boundary,
        CancellationToken cancellationToken)
    {
        var delimiter = "--" + boundary;
        var closingDelimiter = delimiter + "--";
        var partStart = -1;
        for (var lineStart = 0; lineStart < body.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lineEnd = body.IndexOf('\n', lineStart);
            var nextLine = lineEnd < 0 ? body.Length : lineEnd + 1;
            var line = body[lineStart..(lineEnd < 0 ? body.Length : lineEnd)].TrimEnd('\r', ' ', '\t');
            var closing = line.Equals(closingDelimiter, StringComparison.Ordinal);
            if (closing || line.Equals(delimiter, StringComparison.Ordinal))
            {
                if (partStart >= 0)
                {
                    // Only the CRLF introducing the delimiter belongs to MIME framing.
                    // Other trailing newlines may be real attachment bytes.
                    var partEnd = lineStart;
                    if (partEnd > partStart && body[partEnd - 1] == '\n')
                    {
                        partEnd--;
                        if (partEnd > partStart && body[partEnd - 1] == '\r')
                        {
                            partEnd--;
                        }
                    }

                    yield return body[partStart..partEnd];
                }

                if (closing)
                {
                    yield break;
                }

                partStart = nextLine;
            }

            lineStart = nextLine;
        }

        // Tolerate an interrupted export missing its final closing delimiter.
        if (partStart >= 0 && partStart < body.Length)
        {
            yield return body[partStart..];
        }
    }

    private static string DecodeText(string body, string? transferEncoding, string? charset,
        CancellationToken cancellationToken)
    {
        // Unencoded input is already Unicode because the public parser takes a string.
        if (!string.Equals(transferEncoding, "base64", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(transferEncoding, "quoted-printable", StringComparison.OrdinalIgnoreCase))
        {
            return body;
        }

        var bytes = DecodeTransferBytes(body, transferEncoding, cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return GetTextEncoding(charset).GetString(bytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static Encoding GetTextEncoding(string? charset)
    {
        try
        {
            return string.IsNullOrWhiteSpace(charset) ? Encoding.UTF8 : Encoding.GetEncoding(charset.Trim());
        }
        catch (ArgumentException)
        {
            return GetLegacyEncoding(charset);
        }
        catch (NotSupportedException)
        {
            return GetLegacyEncoding(charset);
        }
    }

    private static Encoding GetLegacyEncoding(string? charset)
    {
        // Resolve common mail code pages without changing process-wide encoding registration.
        return charset is null ? Encoding.UTF8 :
            CodePagesEncodingProvider.Instance.GetEncoding(charset.Trim()) ?? Encoding.UTF8;
    }

    private static byte[] DecodeTransferBytes(string body, string? encoding,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.Equals(encoding, "base64", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var decoded = Convert.FromBase64String(body);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return decoded;
                }
                catch
                {
                    CryptographicOperations.ZeroMemory(decoded);
                    throw;
                }
            }
            catch (FormatException)
            {
                return Encoding.UTF8.GetBytes(body);
            }
        }

        return string.Equals(encoding, "quoted-printable", StringComparison.OrdinalIgnoreCase)
            ? DecodeQuotedPrintable(body, cancellationToken)
            : Encoding.UTF8.GetBytes(body);
    }

    private static byte[] DecodeQuotedPrintable(string value,
        CancellationToken cancellationToken = default)
    {
        using var bytes = new MemoryStream();
        try
        {
            var literalStart = 0;
            for (var index = 0; index < value.Length; index++)
            {
                if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (value[index] != '=')
                {
                    continue;
                }

                var consumed = 0;
                byte? decoded = null;
                if (index + 2 < value.Length && char.IsAsciiHexDigit(value[index + 1]) && char.IsAsciiHexDigit(value[index + 2]))
                {
                    decoded = Convert.ToByte(value.Substring(index + 1, 2), 16);
                    consumed = 3;
                }
                else if (index + 2 < value.Length && value[index + 1] == '\r' && value[index + 2] == '\n')
                {
                    consumed = 3;
                }
                else if (index + 1 < value.Length && value[index + 1] == '\n')
                {
                    consumed = 2;
                }

                if (consumed == 0)
                {
                    continue;
                }

                bytes.Write(Encoding.UTF8.GetBytes(value[literalStart..index]));
                if (decoded.HasValue)
                {
                    bytes.WriteByte(decoded.Value);
                }

                index += consumed - 1;
                literalStart = index + 1;
            }

            bytes.Write(Encoding.UTF8.GetBytes(value[literalStart..]));
            return bytes.ToArray();
        }
        finally { CryptographicOperations.ZeroMemory(bytes.GetBuffer()); }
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
        foreach (Match match in HeaderParameterRegex().Matches(header))
        {
            if (match.Groups["name"].Value.Equals(parameterName, StringComparison.OrdinalIgnoreCase))
            {
                return match.Groups["quoted"].Success
                    ? Regex.Replace(match.Groups["quoted"].Value, @"\\(.)", "$1")
                    : match.Groups["value"].Value.Trim();
            }
        }

        return null;
    }

    private static string? DecodeContinuedFileName(string header, string parameterName,
        CancellationToken cancellationToken)
    {
        // Leave old bare and single-extended parameters on their existing path.
        // A linear scan also avoids allocating regex matches for arbitrary-size
        // external headers that have no numbered parameter.
        if (!HasNumberedParameter(header, parameterName, cancellationToken)) return null;
        if (header.Length > MaximumContinuedFileNameHeaderCharacters)
            throw MalformedFileNameContinuation();

        var sections = new FileNameSection?[MaximumContinuedFileNameSections];
        var highest = -1;
        var count = 0;
        var encodedCharacters = 0;
        foreach (Match match in HeaderParameterRegex().Matches(header))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = match.Groups["name"].Value;
            if (!name.StartsWith(parameterName + "*", StringComparison.OrdinalIgnoreCase)) continue;
            var suffix = name.AsSpan(parameterName.Length + 1);
            if (suffix.IsEmpty || !char.IsAsciiDigit(suffix[0])) continue;
            var encoded = suffix[^1] == '*';
            var digits = encoded ? suffix[..^1] : suffix;
            if (digits.IsEmpty || digits.Length > 3 ||
                digits.Length > 1 && digits[0] == '0' ||
                !int.TryParse(digits, out var section) ||
                section >= MaximumContinuedFileNameSections ||
                encoded && match.Groups["quoted"].Success || sections[section] is not null)
                throw MalformedFileNameContinuation();

            var quoted = match.Groups["quoted"].Success;
            var value = quoted ? match.Groups["quoted"].Value : match.Groups["value"].Value.Trim();
            if (value.Length > MaximumContinuedFileNameEncodedCharacters - encodedCharacters)
                throw MalformedFileNameContinuation();
            encodedCharacters += value.Length;
            sections[section] = new FileNameSection(value, encoded, quoted);
            highest = Math.Max(highest, section);
            count++;
        }

        if (highest < 0 || sections[0] is null || count != highest + 1)
            throw MalformedFileNameContinuation();
        var first = sections[0]!.Value;
        var prefixCharacters = 0;
        Encoding encoding = StrictAscii;
        if (first.Encoded)
        {
            var charsetEnd = first.Value.IndexOf('\'');
            var languageEnd = charsetEnd < 0 ? -1 : first.Value.IndexOf('\'', charsetEnd + 1);
            if (charsetEnd < 0 || languageEnd < 0)
                throw MalformedFileNameContinuation();
            ValidateContinuationLanguage(first.Value.AsSpan(charsetEnd + 1,
                languageEnd - charsetEnd - 1));
            encoding = GetContinuationEncoding(first.Value[..charsetEnd]);
            prefixCharacters = languageEnd + 1;
        }

        // RFC 2231 joins octets before decoding the charset. This also handles
        // external senders that split a multibyte character across sections.
        var bytes = new byte[MaximumContinuedFileNameEncodedCharacters];
        var byteCount = 0;
        try
        {
            for (var section = 0; section <= highest; section++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = sections[section]!.Value;
                var value = item.Value.AsSpan(section == 0 ? prefixCharacters : 0);
                for (var index = 0; index < value.Length; index++)
                {
                    if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var character = value[index];
                    if (item.Encoded && character == '%')
                    {
                        if (index + 2 >= value.Length ||
                            !char.IsAsciiHexDigit(value[index + 1]) ||
                            !char.IsAsciiHexDigit(value[index + 2]))
                            throw MalformedFileNameContinuation();
                        bytes[byteCount++] = (byte)((HexDigit(value[++index]) << 4) | HexDigit(value[++index]));
                    }
                    else if (item.Encoded && IsRfc2231AttributeChar(character) ||
                             !item.Encoded && !item.Quoted && IsMimeTokenChar(character) ||
                             !item.Encoded && item.Quoted && character is >= ' ' and <= '~')
                    {
                        if (item.Quoted && character == '\\')
                        {
                            if (++index >= value.Length || value[index] is < ' ' or > '~')
                                throw MalformedFileNameContinuation();
                            character = value[index];
                        }
                        bytes[byteCount++] = (byte)character;
                    }
                    else throw MalformedFileNameContinuation();
                }
            }

            string decoded;
            try { decoded = encoding.GetString(bytes, 0, byteCount); }
            catch (DecoderFallbackException) { throw MalformedFileNameContinuation(); }
            if (decoded.Length == 0 || decoded.Length > MaximumContinuedFileNameCharacters ||
                decoded.Any(static character => char.IsControl(character)))
                throw MalformedFileNameContinuation();
            return decoded;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static bool HasNumberedParameter(string header, string parameterName,
        CancellationToken cancellationToken)
    {
        var inQuotes = false;
        var escaped = false;
        var atParameterStart = true;
        for (var index = 0; index < header.Length; index++)
        {
            if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            var character = header[index];
            if (inQuotes)
            {
                if (escaped) escaped = false;
                else if (character == '\\') escaped = true;
                else if (character == '"') inQuotes = false;
                continue;
            }
            if (character == '"')
            {
                inQuotes = true;
                continue;
            }
            if (character == ';')
            {
                atParameterStart = true;
                continue;
            }
            if (!atParameterStart) continue;
            if (character is ' ' or '\t') continue;
            atParameterStart = false;
            if (index + parameterName.Length + 1 < header.Length &&
                string.Compare(header, index, parameterName, 0, parameterName.Length,
                    StringComparison.OrdinalIgnoreCase) == 0 &&
                header[index + parameterName.Length] == '*' &&
                char.IsAsciiDigit(header[index + parameterName.Length + 1]))
                return true;
        }
        return false;
    }

    private static bool IsRfc2231AttributeChar(char character) =>
        character is >= '!' and <= '~' &&
        "()<>@,;:\\\"/[]?=*'%".IndexOf(character) < 0;

    private static bool IsMimeTokenChar(char character) =>
        character is >= '!' and <= '~' &&
        "()<>@,;:\\\"/[]?=".IndexOf(character) < 0;

    private static void ValidateContinuationLanguage(ReadOnlySpan<char> language)
    {
        if (language.Length > 63) throw MalformedFileNameContinuation();
        if (!language.IsEmpty && !char.IsAsciiLetter(language[0]))
            throw MalformedFileNameContinuation();
        var previousWasHyphen = true;
        foreach (var character in language)
        {
            if (char.IsAsciiLetterOrDigit(character)) previousWasHyphen = false;
            else if (character == '-' && !previousWasHyphen) previousWasHyphen = true;
            else throw MalformedFileNameContinuation();
        }
        if (!language.IsEmpty && previousWasHyphen) throw MalformedFileNameContinuation();
    }

    private static Encoding GetContinuationEncoding(string charset)
    {
        if (charset.Length == 0 || charset.Equals("us-ascii", StringComparison.OrdinalIgnoreCase))
            return StrictAscii;
        if (charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase))
            return StrictUtf8;
        if (charset.Equals("iso-8859-1", StringComparison.OrdinalIgnoreCase))
            return Encoding.Latin1;
        if (charset.Equals("windows-1252", StringComparison.OrdinalIgnoreCase))
            return CodePagesEncodingProvider.Instance.GetEncoding(1252,
                       EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
                   ?? throw MalformedFileNameContinuation();
        throw MalformedFileNameContinuation();
    }

    private static int HexDigit(char character) => character switch
    {
        >= '0' and <= '9' => character - '0',
        >= 'A' and <= 'F' => character - 'A' + 10,
        _ => character - 'a' + 10
    };

    /// <summary>Validates RFC 2231 filename/name continuations using the same strict bounds as <see cref="Parse"/>.</summary>
    public static string? ValidateAndDecodeRfc2231FileNameHeaders(
        string? contentDispositionHeader,
        string? contentTypeHeader,
        CancellationToken cancellationToken = default)
    {
        var disposition = UnfoldMimeHeaderValue(contentDispositionHeader);
        var continuedDispositionName = DecodeContinuedFileName(disposition, "filename", cancellationToken);
        var dispositionExtendedName = GetHeaderParameter(disposition, "filename*");
        if (continuedDispositionName is not null && dispositionExtendedName is not null)
            throw MalformedFileNameContinuation();
        if (continuedDispositionName is not null)
            return continuedDispositionName;
        if (dispositionExtendedName is not null)
            return DecodeStrictSingleExtendedParameter(dispositionExtendedName, cancellationToken);

        var typeHeader = UnfoldMimeHeaderValue(contentTypeHeader);
        var typeExtendedName = GetHeaderParameter(typeHeader, "name*");
        var dispositionBareName = GetHeaderParameter(disposition, "filename");
        var continuedTypeName = dispositionBareName is null
            ? DecodeContinuedFileName(typeHeader, "name", cancellationToken)
            : null;
        if (continuedTypeName is not null && typeExtendedName is not null)
            throw MalformedFileNameContinuation();
        if (continuedTypeName is not null)
            return continuedTypeName;
        if (typeExtendedName is not null)
            return DecodeStrictSingleExtendedParameter(typeExtendedName, cancellationToken);

        return null;
    }

    private static string DecodeStrictSingleExtendedParameter(string rawValue, CancellationToken cancellationToken)
    {
        if (rawValue.Length > MaximumContinuedFileNameEncodedCharacters)
            throw MalformedFileNameContinuation();

        var charsetEnd = rawValue.IndexOf('\'');
        var languageEnd = charsetEnd < 0 ? -1 : rawValue.IndexOf('\'', charsetEnd + 1);
        if (charsetEnd < 0 || languageEnd < 0)
            throw MalformedFileNameContinuation();

        ValidateContinuationLanguage(rawValue.AsSpan(charsetEnd + 1, languageEnd - charsetEnd - 1));
        var encoding = GetContinuationEncoding(rawValue[..charsetEnd]);
        var encodedSpan = rawValue.AsSpan(languageEnd + 1);
        var bytes = new byte[MaximumContinuedFileNameEncodedCharacters];
        var byteCount = 0;
        try
        {
            for (var index = 0; index < encodedSpan.Length; index++)
            {
                if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                var character = encodedSpan[index];
                if (character == '%')
                {
                    if (index + 2 >= encodedSpan.Length ||
                        !char.IsAsciiHexDigit(encodedSpan[index + 1]) ||
                        !char.IsAsciiHexDigit(encodedSpan[index + 2]))
                        throw MalformedFileNameContinuation();
                    bytes[byteCount++] = (byte)((HexDigit(encodedSpan[++index]) << 4) | HexDigit(encodedSpan[++index]));
                }
                else if (IsRfc2231AttributeChar(character))
                {
                    bytes[byteCount++] = (byte)character;
                }
                else
                {
                    throw MalformedFileNameContinuation();
                }
            }

            string decoded;
            try { decoded = encoding.GetString(bytes, 0, byteCount); }
            catch (DecoderFallbackException) { throw MalformedFileNameContinuation(); }
            if (decoded.Length == 0 || decoded.Length > MaximumContinuedFileNameCharacters ||
                decoded.Any(static character => char.IsControl(character)))
                throw MalformedFileNameContinuation();
            return decoded;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static string UnfoldMimeHeaderValue(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return Regex.Replace(value, @"\r?\n[ \t]+", " ").Trim();
    }

    private static FormatException MalformedFileNameContinuation() =>
        new("Unsupported MIME filename continuation.");

    private static string DecodeMimeParameter(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        var charsetEnd = trimmed.IndexOf('\'');
        var languageEnd = charsetEnd < 0 ? -1 : trimmed.IndexOf('\'', charsetEnd + 1);
        if (charsetEnd > 0 && languageEnd >= 0)
        {
            var encoded = trimmed[(languageEnd + 1)..];
            using var bytes = new MemoryStream();
            try
            {
                for (var index = 0; index < encoded.Length; index++)
                {
                    if (encoded[index] == '%' && index + 2 < encoded.Length &&
                        char.IsAsciiHexDigit(encoded[index + 1]) && char.IsAsciiHexDigit(encoded[index + 2]))
                    {
                        bytes.WriteByte(Convert.ToByte(encoded.Substring(index + 1, 2), 16));
                        index += 2;
                    }
                    else
                    {
                        bytes.Write(Encoding.UTF8.GetBytes(encoded[index].ToString()));
                    }
                }

                return GetTextEncoding(trimmed[..charsetEnd]).GetString(
                    bytes.GetBuffer().AsSpan(0, (int)bytes.Length));
            }
            finally { CryptographicOperations.ZeroMemory(bytes.GetBuffer()); }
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
        var decoded = new StringBuilder();
        var end = 0;
        var previousWasEncoded = false;
        foreach (Match match in EncodedWordRegex().Matches(value))
        {
            var word = match.Value;
            var valid = true;
            byte[]? bytes = null;
            try
            {
                bytes = match.Groups["encoding"].Value.Equals("B", StringComparison.OrdinalIgnoreCase)
                    ? Convert.FromBase64String(match.Groups["value"].Value)
                    : DecodeQuotedPrintable(match.Groups["value"].Value.Replace('_', ' '));
                word = GetTextEncoding(match.Groups["charset"].Value).GetString(bytes);
            }
            catch (FormatException)
            {
                valid = false;
            }
            finally { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }

            var gap = value[end..match.Index];
            // RFC 2047 folding whitespace between adjacent encoded words is not text.
            if (!(previousWasEncoded && valid && string.IsNullOrWhiteSpace(gap)))
            {
                decoded.Append(gap);
            }

            decoded.Append(word);
            end = match.Index + match.Length;
            previousWasEncoded = valid;
        }

        return decoded.Append(value[end..]).ToString();
    }

    private static DateTimeOffset ParseDate(string? value) =>
        DateTimeOffset.TryParse(value, out var parsed) ? parsed : DateTimeOffset.UtcNow;

    private static string StripHtml(string value, CancellationToken cancellationToken)
    {
        // Match the legacy <[^>]+> replacement in one pass. Repeated '<'
        // without a closing '>' otherwise makes the regex rescan the tail.
        var stripped = new StringBuilder(value.Length);
        var copyStart = 0;
        var open = -1;
        for (var index = 0; index < value.Length; index++)
        {
            if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (value[index] == '<' && open < 0)
            {
                open = index;
            }
            else if (value[index] == '>' && open >= 0)
            {
                if (index > open + 1)
                {
                    stripped.Append(value, copyStart, open - copyStart).Append(' ');
                    copyStart = index + 1;
                }
                open = -1;
            }
        }

        stripped.Append(value, copyStart, value.Length - copyStart);
        cancellationToken.ThrowIfCancellationRequested();
        return WebUtility.HtmlDecode(stripped.ToString());
    }

    [GeneratedRegex("""(?:^|;)\s*(?<name>[^=;\s]+)\s*=\s*(?:"(?<quoted>(?:\\.|[^"])*)"|(?<value>[^;]*))""",
        RegexOptions.NonBacktracking)]
    private static partial Regex HeaderParameterRegex();

    [GeneratedRegex(@"=\?(?<charset>[^?]+)\?(?<encoding>[BQbq])\?(?<value>[^?]+)\?=")]
    private static partial Regex EncodedWordRegex();

}
