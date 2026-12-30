using System.Globalization;
using System.Text;
using Tapal.Core.Domain;

namespace Tapal.Providers.Gmail;

// Keep short Unicode names in the existing single RFC 2231 parameter. Longer
// values use bounded, numbered continuations at UTF-8 scalar boundaries.
internal static class GmailMimeAttachmentFileNameAdmission
{
    private const int MaximumPhysicalHeaderCharacters = 998;
    private const int MaximumEncodedSegmentCharacters = 48;
    private const int MaximumContinuationSegments = 256;
    private const int MaximumGeneratedHeaderCharacters = 16 * 1024;
    private const int MaximumCombinedHeaderCharacters = 24 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal readonly record struct Headers(string ContentType, string ContentDisposition);

    internal static Headers Format(string mediaType, string fileName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (fileName.Length > DraftRequestCapture.MaximumReferenceCharacters ||
            fileName.Any(static character => char.IsControl(character)))
            throw Unsupported();

        string contentType;
        string contentDisposition;
        if (fileName.Any(static character => character > '~'))
        {
            byte[] bytes;
            try { bytes = StrictUtf8.GetBytes(fileName); }
            catch (EncoderFallbackException) { throw Unsupported(); }

            var encoded = EncodeExtendedValue(bytes, cancellationToken);
            contentType = "Content-Type: " + mediaType + "; name*=utf-8''" + encoded;
            contentDisposition = "Content-Disposition: attachment; filename*=utf-8''" + encoded;
            if (contentType.Length > MaximumPhysicalHeaderCharacters ||
                contentDisposition.Length > MaximumPhysicalHeaderCharacters)
            {
                var segments = EncodeContinuationSegments(bytes, cancellationToken);
                contentType = BuildContinuedHeader("Content-Type: " + mediaType, "name", segments,
                    cancellationToken);
                contentDisposition = BuildContinuedHeader("Content-Disposition: attachment", "filename",
                    segments, cancellationToken);
            }
        }
        else
        {
            var quoted = GmailMimeHeaderAdmission.EscapeQuotedFileName(fileName);
            contentType = "Content-Type: " + mediaType + "; name=\"" + quoted + '"';
            contentDisposition = "Content-Disposition: attachment; filename=\"" + quoted + '"';
        }

        if (contentType.Length > MaximumGeneratedHeaderCharacters ||
            contentDisposition.Length > MaximumGeneratedHeaderCharacters ||
            (long)contentType.Length + contentDisposition.Length > MaximumCombinedHeaderCharacters)
            throw Unsupported();
        GmailMimeHeaderAdmission.ValidatePhysicalLine(contentType);
        GmailMimeHeaderAdmission.ValidatePhysicalLine(contentDisposition);
        cancellationToken.ThrowIfCancellationRequested();
        return new Headers(contentType, contentDisposition);
    }

    private static string BuildContinuedHeader(string prefix, string parameter,
        IReadOnlyList<string> segments, CancellationToken cancellationToken)
    {
        // The media type/disposition itself is never split to admit a long
        // unrelated value. The semicolon stays before the first fold.
        if (prefix.Length + 1 > MaximumPhysicalHeaderCharacters) throw Unsupported();
        var header = new StringBuilder(prefix).Append(';');
        for (var index = 0; index < segments.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            header.Append("\r\n ").Append(parameter).Append('*')
                .Append(index.ToString(CultureInfo.InvariantCulture)).Append("*=");
            if (index == 0) header.Append("utf-8''");
            header.Append(segments[index]);
            if (index + 1 < segments.Count) header.Append(';');
            if (header.Length > MaximumGeneratedHeaderCharacters) throw Unsupported();
        }
        return header.ToString();
    }

    private static IReadOnlyList<string> EncodeContinuationSegments(byte[] bytes,
        CancellationToken cancellationToken)
    {
        var segments = new List<string>();
        var segment = new StringBuilder(MaximumEncodedSegmentCharacters);
        var scalar = new StringBuilder(12);
        for (var offset = 0; offset < bytes.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // StrictUtf8.GetBytes produced well-formed UTF-8, so a leading
            // byte identifies the whole scalar. Never split its encoded bytes.
            var first = bytes[offset];
            var scalarBytes = first < 0x80 ? 1 : first < 0xe0 ? 2 : first < 0xf0 ? 3 : 4;
            scalar.Clear();
            for (var index = 0; index < scalarBytes; index++)
                AppendEncodedByte(scalar, bytes[offset + index]);
            if (segment.Length > 0 && segment.Length + scalar.Length > MaximumEncodedSegmentCharacters)
            {
                if (segments.Count >= MaximumContinuationSegments) throw Unsupported();
                segments.Add(segment.ToString());
                segment.Clear();
            }
            segment.Append(scalar);
            offset += scalarBytes;
        }
        if (segment.Length > 0)
        {
            if (segments.Count >= MaximumContinuationSegments) throw Unsupported();
            segments.Add(segment.ToString());
        }
        return segments;
    }

    private static string EncodeExtendedValue(byte[] bytes, CancellationToken cancellationToken)
    {
        var encoded = new StringBuilder(bytes.Length * 3);
        foreach (var valueByte in bytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AppendEncodedByte(encoded, valueByte);
        }
        return encoded.ToString();
    }

    private static void AppendEncodedByte(StringBuilder encoded, byte value)
    {
        if (IsUnescapedByte(value))
        {
            encoded.Append((char)value);
            return;
        }
        const string hex = "0123456789ABCDEF";
        encoded.Append('%');
        encoded.Append(hex[value >> 4]);
        encoded.Append(hex[value & 0x0f]);
    }

    private static bool IsUnescapedByte(byte value) =>
        value >= (byte)'A' && value <= (byte)'Z' ||
        value >= (byte)'a' && value <= (byte)'z' ||
        value >= (byte)'0' && value <= (byte)'9' ||
        value == (byte)'-' || value == (byte)'.' || value == (byte)'_' || value == (byte)'~';

    private static InvalidOperationException Unsupported() =>
        new("Gmail cannot serialize the attachment filename safely. Review the message before retrying; no new Gmail send or draft request was made.");
}
