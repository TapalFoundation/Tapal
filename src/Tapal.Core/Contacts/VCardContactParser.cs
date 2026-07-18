using Tapal.Core.Domain;

namespace Tapal.Core.Contacts;

public static class VCardContactParser
{
    public static IReadOnlyList<Contact> Parse(string rawVCard)
    {
        if (string.IsNullOrWhiteSpace(rawVCard) ||
            !rawVCard.Contains("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        return rawVCard
            .Split("BEGIN:VCARD", StringSplitOptions.RemoveEmptyEntries)
            .Select(block => ParseBlock("BEGIN:VCARD" + block))
            .Where(contact => contact is not null)
            .Select(contact => contact!)
            .ToArray();
    }

    private static Contact? ParseBlock(string block)
    {
        var unfolded = block
            .Replace("\r\n ", string.Empty, StringComparison.Ordinal)
            .Replace("\n ", string.Empty, StringComparison.Ordinal);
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
