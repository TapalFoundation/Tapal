using MimeKit;
using Tapal.Core.Domain;

namespace Tapal.Mime;

/// <summary>One unambiguous literal Importance header in the original parsed MIME only.</summary>
public sealed class VerifiedMimeImportance
{
    private VerifiedMimeImportance(MailImportance value) => Value = value;
    public MailImportance Value { get; }

    internal static VerifiedMimeImportance? FromParsedHeaders(HeaderList headers, CancellationToken token)
    {
        Header? selected = null;
        foreach (var header in headers)
        {
            token.ThrowIfCancellationRequested();
            if (!header.Field.Equals("Importance", StringComparison.OrdinalIgnoreCase)) continue;
            if (selected is not null) return null;
            selected = header;
        }
        if (selected is null || !EqualsAscii(selected.RawField, "importance"u8)) return null;
        // Work on original bytes, never decoded RFC2047 text or MimeKit's Normal fallback.
        ReadOnlySpan<byte> raw = selected.RawValue;
        if (raw.EndsWith("\r\n"u8)) raw = raw[..^2];
        else if (raw.EndsWith("\n"u8)) raw = raw[..^1];
        var at = 0;
        if (!SkipWhitespace(raw, ref at, token)) return null;
        var start = at;
        while (at < raw.Length && raw[at] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
        {
            if (at - start == 6) return null;
            at++;
        }
        var value = raw[start..at];
        if (!SkipWhitespace(raw, ref at, token) || at != raw.Length) return null;
        var observed = EqualsAscii(value, "low"u8) ? MailImportance.Low :
            EqualsAscii(value, "normal"u8) ? MailImportance.Normal :
            EqualsAscii(value, "high"u8) ? MailImportance.High : MailImportance.Unknown;
        return MailImportancePolicy.IsKnown(observed) ? new(observed) : null;
    }

    // The original MIME parser has already split header framing. Permit its
    // accepted CRLF/LF folding only when followed by WSP, never split a token.
    private static bool SkipWhitespace(ReadOnlySpan<byte> value, ref int at, CancellationToken token)
    {
        while (at < value.Length)
        {
            token.ThrowIfCancellationRequested();
            if (value[at] is (byte)' ' or (byte)'\t') { at++; continue; }
            if (value[at] == (byte)'\r')
            {
                if (at + 2 >= value.Length || value[at + 1] != (byte)'\n' || value[at + 2] is not ((byte)' ' or (byte)'\t')) return false;
                at += 2; continue;
            }
            if (value[at] == (byte)'\n')
            {
                if (at + 1 >= value.Length || value[at + 1] is not ((byte)' ' or (byte)'\t')) return false;
                at++; continue;
            }
            break;
        }
        return true;
    }

    private static bool EqualsAscii(ReadOnlySpan<byte> value, ReadOnlySpan<byte> expected)
    {
        if (value.Length != expected.Length) return false;
        for (var index = 0; index < value.Length; index++)
        {
            var item = value[index];
            if (item is >= (byte)'A' and <= (byte)'Z') item += (byte)('a' - 'A');
            if (item != expected[index]) return false;
        }
        return true;
    }
}
