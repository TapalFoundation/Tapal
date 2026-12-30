// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using System.Text;
using MimeKit;
using MimeKit.Utils;

namespace Tapal.Mime;

/// <summary>One parsed mailbox identity; display names do not participate.</summary>
public sealed class MimeReplyMailboxIdentity
{
    internal MimeReplyMailboxIdentity(string localPart, string asciiDomain)
    { LocalPart = localPart; AsciiDomain = asciiDomain; }
    public string LocalPart { get; }
    public string AsciiDomain { get; }
    public string Address => LocalPart + "@" + AsciiDomain;

    internal bool Matches(MimeReplyMailboxIdentity other) =>
        string.Equals(LocalPart, other.LocalPart, StringComparison.Ordinal) &&
        string.Equals(AsciiDomain, other.AsciiDomain, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Bounded immutable header facts issued only by the original byte parser.
/// They are not account/source authority, sender authentication or delivery
/// evidence. Missing, ambiguous or unsupported headers remain Unknown.
/// </summary>
public sealed class MimeReplyHeaderObservation
{
    public const int MaximumMessageIdBytes = 998;
    public const int MaximumReferences = 64;
    public const int MaximumMailboxes = 128;
    public const int MaximumMailboxUtf8Bytes = 1024;
    public const int MaximumObservedUtf8Bytes = 64 * 1024;
    private const int MaximumParticipatingRawBytes = 64 * 1024;
    private const int MaximumHeaderRawBytes = 16 * 1024;
    private const int MaximumHeaders = 4096;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private MimeReplyHeaderObservation() { }
    private MimeReplyHeaderObservation(string messageId, string? inReplyTo,
        string[] references, MimeReplyMailboxIdentity sender,
        MimeReplyMailboxIdentity[] to, MimeReplyMailboxIdentity[] cc,
        MimeReplyMailboxIdentity[] bcc, bool hasBccHeader, DateTimeOffset? date)
    {
        IsKnown = true; MessageId = messageId; InReplyTo = inReplyTo;
        References = Array.AsReadOnly(references); Sender = sender;
        To = Array.AsReadOnly(to); Cc = Array.AsReadOnly(cc);
        Bcc = Array.AsReadOnly(bcc); HasBccHeader = hasBccHeader; Date = date;
    }

    public static MimeReplyHeaderObservation Unknown { get; } = new();
    public bool IsKnown { get; }
    public string? MessageId { get; }
    public string? InReplyTo { get; }
    public IReadOnlyList<string> References { get; } = Array.Empty<string>();
    public MimeReplyMailboxIdentity? Sender { get; }
    public IReadOnlyList<MimeReplyMailboxIdentity> To { get; } = Array.Empty<MimeReplyMailboxIdentity>();
    public IReadOnlyList<MimeReplyMailboxIdentity> Cc { get; } = Array.Empty<MimeReplyMailboxIdentity>();
    public IReadOnlyList<MimeReplyMailboxIdentity> Bcc { get; } = Array.Empty<MimeReplyMailboxIdentity>();
    public bool HasBccHeader { get; }
    public DateTimeOffset? Date { get; }

    // The original parser has already bounded and parsed this MIME message.
    // A duplicate, folded or noncanonical application header proves nothing.
    // This optional fact does not alter normal reply-header observation.
    internal static string? ExactClientOperationId(MimeMessage message, CancellationToken token)
    {
        Header? found = null;
        foreach (var header in message.Headers)
        {
            token.ThrowIfCancellationRequested();
            if (!header.Field.Equals("X-Tapal-Operation-Id", StringComparison.OrdinalIgnoreCase)) continue;
            if (found is not null) return null;
            found = header;
        }
        if (found is null || found.RawValue.Length > 128) return null;
        var raw = found.RawValue.AsSpan();
        while (raw.Length > 0 && raw[0] is (byte)' ' or (byte)'\t') raw = raw[1..];
        if (raw.EndsWith("\r\n"u8)) raw = raw[..^2];
        while (raw.Length > 0 && raw[^1] is (byte)' ' or (byte)'\t') raw = raw[..^1];
        if (raw.Length != 32) return null;
        foreach (var value in raw)
            if (value is not (>= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f'))
                return null;
        return Encoding.ASCII.GetString(raw);
    }

    // Limits apply to ADDITIONAL observation factories after MimeKit's original
    // parse. They do not claim to cap transport or MimeKit parser peak memory.
    internal static MimeReplyHeaderObservation FromParsedMessage(
        MimeMessage message, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (message.Headers.Count > MaximumHeaders ||
            message.Body is Multipart report &&
            report.ContentType.MediaSubtype.Equals("report", StringComparison.OrdinalIgnoreCase))
            return Unknown;
        try
        {
            Header? id = null, reply = null, refs = null, from = null,
                to = null, cc = null, bcc = null, date = null, auto = null;
            var rawBytes = 0;
            foreach (var header in message.Headers)
            {
                token.ThrowIfCancellationRequested();
                switch (header.Id)
                {
                    case HeaderId.MessageId: if (!Observe(ref id, header, ref rawBytes)) return Unknown; break;
                    case HeaderId.InReplyTo: if (!Observe(ref reply, header, ref rawBytes)) return Unknown; break;
                    case HeaderId.References: if (!Observe(ref refs, header, ref rawBytes)) return Unknown; break;
                    case HeaderId.From: if (!Observe(ref from, header, ref rawBytes)) return Unknown; break;
                    case HeaderId.To: if (!Observe(ref to, header, ref rawBytes)) return Unknown; break;
                    case HeaderId.Cc: if (!Observe(ref cc, header, ref rawBytes)) return Unknown; break;
                    case HeaderId.Bcc: if (!Observe(ref bcc, header, ref rawBytes)) return Unknown; break;
                    case HeaderId.Date: if (!Observe(ref date, header, ref rawBytes)) return Unknown; break;
                    case HeaderId.AutoSubmitted: if (!Observe(ref auto, header, ref rawBytes)) return Unknown; break;
                }
            }
            if (id is null || from is null || auto is not null && !IsAutoSubmittedNo(auto.RawValue))
                return Unknown;
            var budget = new ObservationBudget();
            if (!TryIds(id.RawValue, 1, ref budget, token, out var ids) || ids.Length != 1)
                return Unknown;
            string? inReplyTo = null;
            if (reply is not null)
            {
                if (!TryIds(reply.RawValue, 1, ref budget, token, out var parents) || parents.Length != 1)
                    return Unknown;
                inReplyTo = parents[0];
            }
            string[] references = [];
            if (refs is not null && (!TryIds(refs.RawValue, MaximumReferences,
                    ref budget, token, out references) || references.Length == 0))
                return Unknown;
            if (string.Equals(inReplyTo, ids[0], StringComparison.Ordinal) ||
                references.Any(reference => string.Equals(reference, ids[0], StringComparison.Ordinal)) ||
                inReplyTo is not null && references.Length != 0 &&
                !string.Equals(inReplyTo, references[^1], StringComparison.Ordinal))
                return Unknown;
            if (!TryMailboxes(from, ref budget, token, out var senders) || senders.Length != 1 ||
                !TryMailboxes(to, ref budget, token, out var recipients) ||
                !TryMailboxes(cc, ref budget, token, out var copies) ||
                !TryMailboxes(bcc, ref budget, token, out var blindCopies)) return Unknown;
            DateTimeOffset? observedDate = null;
            if (date is not null)
            {
                if (!DateUtils.TryParse(date.RawValue, out var parsedDate)) return Unknown;
                observedDate = parsedDate;
            }
            return new(ids[0], inReplyTo, references, senders[0], recipients,
                copies, blindCopies, bcc is not null, observedDate);
        }
        catch (Exception error) when (error is FormatException or ArgumentException or InvalidOperationException)
        {
            token.ThrowIfCancellationRequested();
            return Unknown; // Optional observation never adds a MIME diagnostic.
        }
    }

    private static bool Observe(ref Header? slot, Header actual, ref int bytes)
    {
        if (slot is not null || actual.RawValue.Length > MaximumHeaderRawBytes ||
            actual.RawValue.Length > MaximumParticipatingRawBytes - bytes) return false;
        slot = actual; bytes += actual.RawValue.Length; return true;
    }

    private struct ObservationBudget
    {
        internal int Bytes, Mailboxes;
        internal bool Charge(int bytes)
        {
            if (bytes < 0 || bytes > MaximumObservedUtf8Bytes - Bytes) return false;
            Bytes += bytes; return true;
        }
    }

    // Literal ASCII dot-atom msg-id subset from the actual parsed RawValue.
    // Comments, obsolete/quoted IDs and domain literals are unsupported, never
    // silently normalized. The ENTIRE field must consist of bounded IDs/FWS.
    private static bool TryIds(byte[] raw, int maximum, ref ObservationBudget budget,
        CancellationToken token, out string[] ids)
    {
        ids = []; var count = 0; var total = 0; var position = 0;
        while (position < raw.Length)
        {
            token.ThrowIfCancellationRequested();
            if (!SkipFws(raw, ref position)) return false;
            if (position == raw.Length) break;
            if (raw[position++] != '<') return false;
            var start = position;
            while (position < raw.Length && raw[position] != '>') position++;
            if (position == raw.Length || !ValidId(raw.AsSpan(start, position - start)) ||
                ++count > maximum) return false;
            total += position - start; position++;
            if (position < raw.Length && raw[position] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
                return false;
        }
        if (count == 0 || !budget.Charge(total)) return false;
        ids = new string[count]; position = 0;
        for (var index = 0; index < ids.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            _ = SkipFws(raw, ref position); position++; var start = position;
            while (raw[position] != '>') position++;
            ids[index] = Encoding.ASCII.GetString(raw, start, position - start); position++;
            for (var previous = 0; previous < index; previous++)
                if (string.Equals(ids[previous], ids[index], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static bool ValidId(ReadOnlySpan<byte> value)
    {
        if (value.Length is 0 or > MaximumMessageIdBytes) return false;
        var separator = value.IndexOf((byte)'@');
        return separator > 0 && separator < value.Length - 1 &&
            value[(separator + 1)..].IndexOf((byte)'@') < 0 &&
            DotAtom(value[..separator]) && DotAtom(value[(separator + 1)..]);
    }

    private static bool DotAtom(ReadOnlySpan<byte> value)
    {
        var dot = true;
        foreach (var b in value)
        {
            if (b == '.') { if (dot) return false; dot = true; continue; }
            if (!(b is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or
                >= (byte)'0' and <= (byte)'9' or (byte)'!' or (byte)'#' or (byte)'$' or (byte)'%' or
                (byte)'&' or (byte)'\'' or (byte)'*' or (byte)'+' or (byte)'-' or (byte)'/' or (byte)'=' or
                (byte)'?' or (byte)'^' or (byte)'_' or (byte)'`' or (byte)'{' or (byte)'|' or (byte)'}' or (byte)'~'))
                return false;
            dot = false;
        }
        return !dot;
    }

    private static bool SkipFws(byte[] raw, ref int position)
    {
        while (position < raw.Length)
        {
            if (raw[position] is (byte)' ' or (byte)'\t') { position++; continue; }
            if (raw[position] == '\r')
            {
                if (position + 1 >= raw.Length || raw[position + 1] != '\n') return false;
                position += 2;
            }
            else if (raw[position] == '\n') position++;
            else return true;
            if (position < raw.Length && raw[position] is not ((byte)' ' or (byte)'\t')) return false;
        }
        return true;
    }

    private static bool IsAutoSubmittedNo(byte[] raw)
    {
        var position = 0;
        if (!SkipFws(raw, ref position) || position + 2 > raw.Length ||
            (raw[position] is not ((byte)'n' or (byte)'N')) ||
            (raw[position + 1] is not ((byte)'o' or (byte)'O'))) return false;
        position += 2;
        return SkipFws(raw, ref position) && position == raw.Length;
    }

    private static bool TryMailboxes(Header? header, ref ObservationBudget budget,
        CancellationToken token, out MimeReplyMailboxIdentity[] result)
    {
        result = [];
        if (header is null) return true;
        // Preflight strict UTF8/raw bytes before an additional address parser
        // factory. This remains a local mailbox syntax observation only.
        _ = StrictUtf8.GetCharCount(header.RawValue);
        var whitespace = 0;
        if (!SkipFws(header.RawValue, ref whitespace)) return false;
        if (whitespace == header.RawValue.Length) return true;
        var options = new ParserOptions
        { AddressParserComplianceMode = RfcComplianceMode.Strict, AllowAddressesWithoutDomain = false };
        if (!InternetAddressList.TryParse(options, header.RawValue, out var parsed)) return false;
        var count = 0;
        foreach (var address in parsed)
        {
            token.ThrowIfCancellationRequested();
            if (address is MailboxAddress) count++;
            else if (address is GroupAddress group)
            {
                if (header.Id == HeaderId.From) return false;
                foreach (var member in group.Members)
                { if (member is not MailboxAddress) return false; count++; }
            }
            else return false;
            if (count > MaximumMailboxes - budget.Mailboxes) return false;
        }
        // No large copied address/array destination is admitted from raw text.
        foreach (var mailbox in parsed.Mailboxes)
            if (mailbox.Address.Length > MaximumMailboxUtf8Bytes ||
                StrictUtf8.GetByteCount(mailbox.Address) > MaximumMailboxUtf8Bytes) return false;
        result = new MimeReplyMailboxIdentity[count]; var index = 0;
        var domains = new IdnMapping { UseStd3AsciiRules = true };
        foreach (var mailbox in parsed.Mailboxes)
        {
            token.ThrowIfCancellationRequested(); var actual = mailbox.Address;
            var split = actual.LastIndexOf('@');
            if (split <= 0 || split == actual.Length - 1) return false;
            foreach (var character in actual)
                if (char.IsControl(character)) return false;
            var domain = actual.AsSpan(split + 1);
            if (domain.Length > 253 || domain[0] == '[') return false;
            var ascii = domains.GetAscii(domain.ToString());
            // IDNA can expand the domain. Bound the ACTUAL normalized copy,
            // including its separator, before charging or copying an identity.
            var normalizedUtf8Bytes = StrictUtf8.GetByteCount(actual.AsSpan(0, split)) + ascii.Length + 1;
            if (ascii.Length > 253 || normalizedUtf8Bytes > MaximumMailboxUtf8Bytes ||
                !budget.Charge(normalizedUtf8Bytes)) return false;
            result[index++] = new(actual[..split], ascii);
        }
        budget.Mailboxes += count; return true;
    }
}

public enum MimeReplyRelation
{
    Unknown,
    ObservedDirectReply,
    ObservedReferencedReply
}

/// <summary>
/// Pure positive local header relation. The real caller separately owns both
/// account/source observations and the watch revision. Unknown is never absence
/// of a reply; positive is never authenticated authorship or delivery evidence.
/// </summary>
public static class MimeReplyRelationClassifier
{
    public static MimeReplyRelation Classify(MimeReplyHeaderObservation? watched,
        MimeReplyHeaderObservation? received)
    {
        if (watched is not { IsKnown: true, MessageId: { } original } ||
            received is not { IsKnown: true, MessageId: { } actual, Sender: { } sender } ||
            string.Equals(original, actual, StringComparison.Ordinal) ||
            !IsRecipient(watched, sender)) return MimeReplyRelation.Unknown;
        if (received.InReplyTo is { } parent)
            return string.Equals(parent, original, StringComparison.Ordinal)
                ? MimeReplyRelation.ObservedDirectReply : MimeReplyRelation.Unknown;
        foreach (var reference in received.References)
            if (string.Equals(reference, original, StringComparison.Ordinal))
                return MimeReplyRelation.ObservedReferencedReply;
        return MimeReplyRelation.Unknown;
    }

    private static bool IsRecipient(MimeReplyHeaderObservation watched, MimeReplyMailboxIdentity sender)
    {
        foreach (var target in watched.To) if (target.Matches(sender)) return true;
        foreach (var target in watched.Cc) if (target.Matches(sender)) return true;
        foreach (var target in watched.Bcc) if (target.Matches(sender)) return true;
        return false;
    }
}
