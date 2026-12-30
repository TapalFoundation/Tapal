using System.Text;
using MimeKit;
using Tapal.Core.Domain;

namespace Tapal.Providers.Gmail;

// Each source item is one RFC 5322 mailbox, never a group or address list.
// Encode display names for 7-bit transport; SMTPUTF8 addr-specs remain held.
internal static class GmailMimeMailboxAdmission
{
    private const int MaximumPhysicalHeaderCharacters = 998;
    private const int MaximumJoinedHeaderCharacters = DraftRequestCapture.MaximumOrdinaryCharacters;

    internal static string FormatFrom(string value, CancellationToken cancellationToken)
    {
        var formatted = "From: " + FormatOne(value, "From", cancellationToken);
        Validate("From", formatted, cancellationToken);
        return formatted;
    }

    internal static string FormatRecipients(string field, IReadOnlyList<string> values,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (values is null || values.Count is 0 or > DraftRequestCapture.MaximumRecipients)
            throw Unsupported(field);
        var mailboxes = new string[values.Count];
        var builder = new StringBuilder(field).Append(": ");
        for (var index = 0; index < values.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (index > 0) builder.Append(", ");
            mailboxes[index] = FormatOne(values[index], field, cancellationToken);
            builder.Append(mailboxes[index]);
            if (builder.Length > MaximumJoinedHeaderCharacters) throw Unsupported(field);
        }
        var formatted = builder.ToString();
        if (formatted.Length <= MaximumPhysicalHeaderCharacters)
        {
            Validate(field, formatted, cancellationToken);
            return formatted;
        }

        // Fold only between already formatted mailboxes. Unfolding restores
        // the original comma and SP, including for encoded display names.
        if (field is not ("To" or "Cc") || values.Count < 2)
            throw Unsupported(field);
        builder.Clear().Append(field).Append(": ");
        for (var index = 0; index < mailboxes.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (index > 0) builder.Append(",\r\n ");
            builder.Append(mailboxes[index]);
            if (builder.Length > MaximumJoinedHeaderCharacters) throw Unsupported(field);
        }
        formatted = builder.ToString();
        GmailMimeHeaderAdmission.ValidatePhysicalLine(formatted);
        cancellationToken.ThrowIfCancellationRequested();
        return formatted;
    }

    private static string FormatOne(string value, string field, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var parser = ParserOptions.Default.Clone();
        parser.AddressParserComplianceMode = RfcComplianceMode.Strict;
        parser.AllowAddressesWithoutDomain = false;
        parser.AllowUnquotedCommasInAddresses = false;
        MailboxAddress? mailbox;
        try
        {
            if (!MailboxAddress.TryParse(parser, value, out mailbox) || mailbox is null ||
                mailbox.IsInternational)
                throw Unsupported(field);

            mailbox.Encoding = Encoding.UTF8;
            var format = FormatOptions.Default.Clone();
            format.International = false;
            format.NewLineFormat = NewLineFormat.Dos;
            // The writer adds up to a six-byte field prefix to the first line.
            format.MaxLineLength = 66;
            var encoded = mailbox.ToString(format, encode: true);
            cancellationToken.ThrowIfCancellationRequested();
            return encoded;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or ParseException)
        {
            throw Unsupported(field);
        }
    }

    private static void Validate(string field, string formatted,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Counting the entire folded value is conservative but bounds all
        // intermediate queue/wire strings as well as each physical line.
        if (formatted.Length > MaximumPhysicalHeaderCharacters) throw Unsupported(field);
        GmailMimeHeaderAdmission.ValidatePhysicalLine(formatted);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static InvalidOperationException Unsupported(string field) =>
        new($"Gmail cannot serialize the {field} mailbox safely. Review the message before retrying; no new Gmail send or draft request was made.");
}
