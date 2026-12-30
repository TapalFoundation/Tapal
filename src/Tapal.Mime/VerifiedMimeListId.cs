using MimeKit;
using Tapal.Core.Domain;

namespace Tapal.Mime;

/// <summary>
/// A narrow List-ID observation from exactly one parsed message header. Missing,
/// duplicate, oversized, encoded, malformed, or non-ASCII values stay unknown.
/// This is local presentation evidence, not a sender or provider identity.
/// </summary>
public sealed class VerifiedMimeListId
{
    private VerifiedMimeListId(string observedId) => ObservedId = observedId;

    public string ObservedId { get; }

    private const int MaximumRawHeaderBytes = 512;

    internal static VerifiedMimeListId? FromParsedHeaders(HeaderList headers)
    {
        Header? listHeader = null;
        foreach (var header in headers)
        {
            if (!header.Field.Equals("List-ID", StringComparison.OrdinalIgnoreCase)) continue;
            if (listHeader is not null) return null;
            listHeader = header;
        }
        if (listHeader is null || listHeader.RawValue.Length > MaximumRawHeaderBytes) return null;
        // Header.Value is decoded and unfolded by MimeKit. Reject non-ASCII raw
        // bytes before consulting it so a replacement or charset conversion can
        // never turn an invalid source byte into apparent ASCII evidence.
        foreach (var rawByte in listHeader.RawValue)
            if (rawByte > 0x7f) return null;
        // A decoded display value can hide an RFC 2047 encoded-word. Accept only
        // the literal ASCII header evidence that the source actually supplied.
        if (listHeader.RawValue.AsSpan().IndexOf("=?"u8) >= 0) return null;
        var value = listHeader.Value.Trim();
        var open = value.IndexOf('<');
        var close = value.IndexOf('>');
        if (open < 0 || close != value.Length - 1 || close <= open + 1 ||
            value.IndexOf('<', open + 1) >= 0 || value.IndexOf('>', close + 1) >= 0 ||
            value.AsSpan(0, open).IndexOf('>') >= 0)
            return null;
        var identity = value.AsSpan(open + 1, close - open - 1);
        // The factored identity predicate preserves the same narrow ASCII
        // alphabet/dot rules. This original owner still proves raw headers.
        if (!ObservedMailingListIdentity.IsSupported(identity)) return null;
        // Display names are allowed, but only a plain ASCII phrase before the
        // bracketed ID. Never decode an encoded-word into identity evidence.
        foreach (var character in value.AsSpan(0, open))
            if (character < ' ' || character > '~' || character is '<' or '>' || character == '=')
                return null;
        return new VerifiedMimeListId(identity.ToString());
    }
}
