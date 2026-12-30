using Tapal.Core.Domain;

namespace Tapal.Core.Contacts;

public static partial class VCardContactParser
{
    public static IReadOnlyList<Contact> Parse(string rawVCard)
    {
        if (string.IsNullOrWhiteSpace(rawVCard) ||
            !rawVCard.Contains("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var contacts = new List<Contact>();
        var start = FindBeginLine(rawVCard, 0);
        while (start >= 0)
        {
            var next = FindBeginLine(rawVCard, start + 1);
            var contact = ParseBlock(rawVCard[start..(next < 0 ? rawVCard.Length : next)]);
            if (contact is not null)
            {
                contacts.Add(contact);
            }

            start = next;
        }

        return contacts.ToArray();
    }

    private static int FindBeginLine(string text, int offset)
    {
        for (var start = offset; start < text.Length;)
        {
            var end = text.IndexOfAny(['\r', '\n'], start);
            if (end < 0)
                end = text.Length;

            // A leading SP/HTAB is a folded continuation, not a new card.
            var line = start == 0 && text[0] == '\uFEFF'
                ? text[1..end]
                : text[start..end];
            if (string.Equals(line, "BEGIN:VCARD", StringComparison.OrdinalIgnoreCase))
                return start;

            start = end;
            while (start < text.Length && text[start] is '\r' or '\n')
                start++;
        }

        return -1;
    }

    private static Contact? ParseBlock(string block)
    {
        var unfolded = block
            .Replace("\r\n ", string.Empty, StringComparison.Ordinal)
            .Replace("\r\n\t", string.Empty, StringComparison.Ordinal)
            .Replace("\n ", string.Empty, StringComparison.Ordinal)
            .Replace("\n\t", string.Empty, StringComparison.Ordinal);
        var lines = unfolded.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var emails = new List<string>();
        var fullName = string.Empty;
        var uid = string.Empty;
        var organization = string.Empty;
        var notes = string.Empty;
        var photoUri = string.Empty;

        foreach (var line in lines)
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon < 0)
            {
                continue;
            }

            var key = line[..colon];
            var value = line[(colon + 1)..].Trim();
            if (key.StartsWith("FN", StringComparison.OrdinalIgnoreCase))
            {
                fullName = DecodeVCardValue(value);
            }
            else if (key.StartsWith("UID", StringComparison.OrdinalIgnoreCase))
            {
                uid = DecodeVCardValue(value);
            }
            else if (key.StartsWith("EMAIL", StringComparison.OrdinalIgnoreCase) &&
                     !string.IsNullOrWhiteSpace(value))
            {
                emails.Add(DecodeVCardValue(value));
            }
            else if (key.StartsWith("ORG", StringComparison.OrdinalIgnoreCase))
            {
                organization = FormatOrganization(value);
            }
            else if (key.StartsWith("NOTE", StringComparison.OrdinalIgnoreCase))
            {
                notes = DecodeVCardValue(value);
            }
            else if (key.StartsWith("PHOTO", StringComparison.OrdinalIgnoreCase))
            {
                photoUri = NormalizePhotoUri(key, value);
            }
        }

        if (emails.Count == 0)
        {
            return null;
        }

        var id = string.IsNullOrWhiteSpace(uid) ? emails[0].ToLowerInvariant() : uid;
        return new Contact(
            id,
            string.IsNullOrWhiteSpace(fullName) ? emails[0] : fullName,
            emails.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            string.IsNullOrWhiteSpace(organization) ? null : organization,
            string.IsNullOrWhiteSpace(notes) ? null : notes,
            PhotoUri: string.IsNullOrWhiteSpace(photoUri) ? null : photoUri);
    }

    private static string FormatOrganization(string value)
    {
        var decoded = DecodeVCardValue(value);
        var parts = decoded
            .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0
            ? decoded
            : string.Join(" / ", parts);
    }

    private static string DecodeVCardValue(string value) =>
        value
            .Trim()
            .Replace("\\n", " ", StringComparison.OrdinalIgnoreCase)
            .Replace("\\,", ",", StringComparison.Ordinal)
            .Replace("\\;", ";", StringComparison.Ordinal)
            .Replace("\\\\", "\\", StringComparison.Ordinal)
            .Trim();

    private static string NormalizePhotoUri(string key, string value)
    {
        var decoded = DecodeVCardValue(value);
        if (string.IsNullOrWhiteSpace(decoded))
        {
            return string.Empty;
        }

        if (Uri.IsWellFormedUriString(decoded, UriKind.Absolute))
        {
            return decoded;
        }

        if (!key.Contains("ENCODING=B", StringComparison.OrdinalIgnoreCase) &&
            !key.Contains("ENCODING=BASE64", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        var mediaType = key
            .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(part => part.StartsWith("TYPE=", StringComparison.OrdinalIgnoreCase))
            .Select(part => part["TYPE=".Length..].Trim())
            .FirstOrDefault(type => type.Length > 0);
        mediaType = string.IsNullOrWhiteSpace(mediaType)
            ? "image/jpeg"
            : mediaType.Contains('/', StringComparison.Ordinal)
                ? mediaType.ToLowerInvariant()
                : $"image/{mediaType.ToLowerInvariant()}";

        return $"data:{mediaType};base64,{decoded}";
    }
}
