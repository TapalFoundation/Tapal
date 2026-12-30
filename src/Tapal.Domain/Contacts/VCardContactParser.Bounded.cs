using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Domain;

namespace Tapal.Core.Contacts;

public static partial class VCardContactParser
{
    /// <summary>
    /// Complete bounded vCard 3/4 contact projection, not archival format preservation.
    /// Unsupported structure/encoding holds the whole file. No source I/O occurs here.
    /// The one-argument overload remains the legacy DAV compatibility parser.
    /// </summary>
    public static IReadOnlyList<Contact> Parse(string rawVCard, VCardParseLimits limits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rawVCard);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        return new BoundedParser(limits with { }, cancellationToken).Parse(rawVCard);
    }

    private sealed class BoundedParser(VCardParseLimits limits, CancellationToken cancellationToken)
    {
        private const int MaximumEmbeddedPhotoBytes = 5 * 1024 * 1024;
        private const int MaximumEmbeddedPhotoCharacters = ((MaximumEmbeddedPhotoBytes + 2) / 3) * 4;
        private readonly List<Contact> contacts = [];
        private readonly List<string> emails = [];
        private readonly HashSet<string> emailSet = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> singletons = new(StringComparer.OrdinalIgnoreCase);
        private bool inCard;
        private bool hasVersion;
        private int cards, properties, emailValues, projected;
        private long work;
        private string fullName = "", uid = "", organization = "", notes = "", photo = "";
        private string version = "";

        internal IReadOnlyList<Contact> Parse(string raw)
        {
            if (raw.Length > limits.MaximumInputCharacters) Limit("Input character limit exceeded.");
            var line = new StringBuilder();
            var index = raw.Length > 0 && raw[0] == '\uFEFF' ? 1 : 0;
            var physicalLines = 0;
            var haveLine = false;
            while (index < raw.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++physicalLines > limits.MaximumPhysicalLines) Limit("Physical line limit exceeded.");
                var start = index;
                while (index < raw.Length && raw[index] is not ('\r' or '\n'))
                {
                    Tick();
                    var c = raw[index];
                    if (c == '\u007f' || (c < ' ' && c != '\t') || char.IsLowSurrogate(c)) Invalid("Invalid text scalar.");
                    if (char.IsHighSurrogate(c))
                    {
                        if (index + 1 >= raw.Length || !char.IsLowSurrogate(raw[index + 1])) Invalid("Invalid text scalar.");
                        index++;
                        Tick();
                    }
                    index++;
                }
                var length = index - start;
                if (index < raw.Length && raw[index++] == '\r')
                {
                    if (index == raw.Length || raw[index++] != '\n') Invalid("A bare carriage return is unsupported.");
                }
                var folded = length > 0 && raw[start] is ' ' or '\t';
                if (folded)
                {
                    if (!haveLine || line.Length == 0) Invalid("A folded line has no preceding content line.");
                    start++; length--;
                }
                else if (haveLine)
                {
                    Process(line.ToString());
                    line.Clear();
                }
                if (length > limits.MaximumLogicalLineCharacters - line.Length) Limit("Logical line limit exceeded.");
                Charge(length);
                line.Append(raw, start, length);
                haveLine = true;
            }
            if (haveLine) Process(line.ToString());
            if (inCard) Invalid("A vCard is missing END:VCARD.");
            if (contacts.Count == 0) Invalid("No complete supported contacts were found.");
            cancellationToken.ThrowIfCancellationRequested();
            return Array.AsReadOnly(contacts.ToArray());
        }

        private void Process(string line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Charge(line.Length);
            if (line.Length == 0 && !inCard) return;
            var colon = line.IndexOf(':');
            if (colon <= 0) Invalid("A content line lacks its property separator.");
            var header = line[..colon];
            var value = line[(colon + 1)..];
            var separator = header.IndexOf(';');
            var name = separator < 0 ? header : header[..separator];
            if (name.Contains('.')) Unsupported("Grouped properties require manual review.");
            if (!IsToken(name)) Invalid("Invalid property token.");
            name = name.ToUpperInvariant();
            if (name == "BEGIN")
            {
                if (inCard || separator >= 0 || !value.Equals("VCARD", StringComparison.OrdinalIgnoreCase)) Invalid("Invalid or nested vCard begin marker.");
                if (++cards > limits.MaximumCards) Limit("Contact count limit exceeded.");
                inCard = true; hasVersion = false; properties = 1; emailValues = 0;
                fullName = uid = organization = notes = photo = version = "";
                emails.Clear(); emailSet.Clear(); singletons.Clear();
                return;
            }
            if (!inCard) Invalid("Content appears outside a vCard.");
            if (++properties > limits.MaximumPropertiesPerCard) Limit("Property count limit exceeded.");
            var parameters = ValidateParameters(header, separator, name);
            if (name == "VERSION")
            {
                if (hasVersion || properties != 2 || separator >= 0) Invalid("VERSION must occur once immediately after BEGIN.");
                if (value is not ("3.0" or "4.0")) Unsupported("Only the supported vCard 3.0/4.0 projection is available.");
                hasVersion = true;
                version = value;
                return;
            }
            if (!hasVersion) Invalid("The vCard version is missing.");
            if (name == "END")
            {
                if (separator >= 0 || !value.Equals("VCARD", StringComparison.OrdinalIgnoreCase)) Invalid("Invalid vCard end marker.");
                if (emails.Count == 0) Unsupported("Contacts without an email address require manual review.");
                var id = uid.Length == 0 ? emails[0].ToLowerInvariant() : uid;
                Retain(id.Length);
                contacts.Add(new Contact(id, fullName.Length == 0 ? emails[0] : fullName,
                    Array.AsReadOnly(emails.ToArray()), NullIfEmpty(organization), NullIfEmpty(notes), PhotoUri: NullIfEmpty(photo)));
                inCard = false;
                return;
            }
            // Contact is a projection: unrelated fields such as N/TEL/ADR and
            // extension properties are not represented. Encodings and parameter
            // forms are still checked before any such property is ignored.
            if (name is not ("FN" or "UID" or "EMAIL" or "ORG" or "NOTE" or "PHOTO")) return;
            if (name != "EMAIL" && !singletons.Add(name)) Unsupported("Repeated projected scalar properties require manual review.");
            if (name == "EMAIL" && ++emailValues > limits.MaximumEmailsPerCard) Limit("Email value limit exceeded.");
            string decoded;
            if (name == "PHOTO")
            {
                decoded = parameters.Encoding is null ? ReadPhotoUri(value, parameters.Type) :
                    ReadInlinePhoto(value, parameters.Type);
            }
            else if (name == "UID" && (parameters.ValueType?.Equals("uri", StringComparison.OrdinalIgnoreCase) == true ||
                (version == "4.0" && parameters.ValueType is null)))
                decoded = ReadUri(value, limits.MaximumFieldCharacters);
            else decoded = Decode(value, name == "ORG");
            if (name != "PHOTO" && decoded.Length > limits.MaximumFieldCharacters) Limit("Projected field limit exceeded.");
            Retain(decoded.Length);
            switch (name)
            {
                case "FN": fullName = decoded; break;
                case "UID": uid = decoded; break;
                case "ORG": organization = decoded; break;
                case "NOTE": notes = decoded; break;
                case "PHOTO": photo = decoded; break;
                case "EMAIL":
                    if (decoded.Length == 0 || decoded.Any(char.IsWhiteSpace)) Unsupported("An empty or structured email value requires manual review.");
                    if (emailSet.Add(decoded)) emails.Add(decoded);
                    break;
            }
        }

        private sealed record PropertyParameters(string? ValueType, string? Encoding, string? Type);

        private PropertyParameters ValidateParameters(string header, int position, string property)
        {
            var count = 0;
            string? valueType = null, encoding = null, type = null;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (position >= 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++count > limits.MaximumParametersPerProperty) Limit("Property parameter limit exceeded.");
                var next = header.IndexOf(';', position + 1);
                var parameter = header[(position + 1)..(next < 0 ? header.Length : next)];
                var equals = parameter.IndexOf('=');
                if (equals <= 0 || equals == parameter.Length - 1) Unsupported("Unsupported parameter syntax.");
                var key = parameter[..equals];
                var value = parameter[(equals + 1)..];
                if (!IsToken(key) || !seen.Add(key) || value.Contains('"') || value.Contains('^')) Unsupported("Unsupported parameter form.");
                if (key.Equals("CHARSET", StringComparison.OrdinalIgnoreCase))
                    Unsupported("Charset-specific values require manual review.");
                if (key.Equals("ENCODING", StringComparison.OrdinalIgnoreCase))
                {
                    if (property != "PHOTO" || version != "3.0" ||
                        !(value.Equals("B", StringComparison.OrdinalIgnoreCase) || value.Equals("BASE64", StringComparison.OrdinalIgnoreCase)))
                        Unsupported("This encoded property requires manual review.");
                    encoding = value;
                }
                else if (key.Equals("VALUE", StringComparison.OrdinalIgnoreCase))
                {
                    valueType = value;
                }
                else if (key.Equals("TYPE", StringComparison.OrdinalIgnoreCase))
                {
                    if (value[0] == ',' || value[^1] == ',' || value.Contains(",,", StringComparison.Ordinal) ||
                        value.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or ',' || (property == "PHOTO" && c == '/'))))
                        Unsupported("Unsupported type parameter.");
                    type = value;
                }
                else if (key.Equals("PREF", StringComparison.OrdinalIgnoreCase))
                {
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var preference) || preference is < 1 or > 100)
                        Unsupported("Unsupported preference parameter.");
                }
                else Unsupported("Unsupported property parameter.");
                Charge(parameter.Length);
                position = next;
            }
            if (valueType is not null)
            {
                var supported = property switch
                {
                    "PHOTO" => valueType.Equals(encoding is null ? "uri" : "binary", StringComparison.OrdinalIgnoreCase),
                    "UID" => valueType.Equals("uri", StringComparison.OrdinalIgnoreCase) || valueType.Equals("text", StringComparison.OrdinalIgnoreCase),
                    _ => valueType.Equals("text", StringComparison.OrdinalIgnoreCase)
                };
                if (!supported) Unsupported("Unsupported property value type.");
            }
            return new(valueType, encoding, type);
        }

        private string ReadUri(string value, int maximumCharacters)
        {
            if (value.Length > maximumCharacters) Limit("URI character limit exceeded.");
            cancellationToken.ThrowIfCancellationRequested();
            if (!Uri.TryCreate(value, UriKind.Absolute, out _) || value.Any(char.IsWhiteSpace)) Unsupported("Only an absolute URI is supported here.");
            cancellationToken.ThrowIfCancellationRequested();
            return value; // URI punctuation and escaping are not vCard TEXT decoding.
        }

        private string ReadPhotoUri(string value, string? type)
        {
            var uri = ReadUri(value, limits.MaximumPhotoUriCharacters);
            if (IsTiffType(type)) Unsupported("TIFF contact photos cannot be displayed by this import projection.");
            if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var mediaEnd = "data:".Length;
                while (mediaEnd < uri.Length && uri[mediaEnd] is not (';' or ',')) mediaEnd++;
                if (mediaEnd > "data:".Length &&
                    IsTiffType(uri["data:".Length..mediaEnd]))
                    Unsupported("TIFF contact photos cannot be displayed by this import projection.");
                var comma = uri.IndexOf(',');
                if (!uri.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) ||
                    comma < 0 || comma > 64 ||
                    !uri[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                    Unsupported("Only supported base64 image data URIs can be imported as contact photos.");
                var mediaType = uri["data:".Length..(comma - ";base64".Length)];
                AdmitEmbeddedPhoto(uri.AsSpan(comma + 1), mediaType);
            }
            return uri;
        }

        private static bool IsTiffType(string? type)
        {
            if (type is null) return false;
            var remaining = type.AsSpan();
            while (true)
            {
                var separator = remaining.IndexOf(',');
                var value = separator < 0 ? remaining : remaining[..separator];
                if (value.Equals("TIFF", StringComparison.OrdinalIgnoreCase) ||
                    value.Equals("IMAGE/TIFF", StringComparison.OrdinalIgnoreCase) ||
                    value.Equals("IMAGE/X-TIFF", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (separator < 0) return false;
                remaining = remaining[(separator + 1)..];
            }
        }

        private string ReadInlinePhoto(string value, string? type)
        {
            var mediaType = type?.ToUpperInvariant() switch
            {
                "JPEG" or "JPG" or "IMAGE/JPEG" => "image/jpeg",
                "PNG" or "IMAGE/PNG" => "image/png",
                "GIF" or "IMAGE/GIF" => "image/gif",
                "WEBP" or "IMAGE/WEBP" => "image/webp",
                "BMP" or "IMAGE/BMP" => "image/bmp",
                _ => throw new VCardParseException(VCardParseFailureReason.UnsupportedFeature,
                    "Inline photos require an explicitly supported image type.")
            };
            var prefix = "data:" + mediaType + ";base64,";
            if (value.Length > limits.MaximumPhotoUriCharacters - prefix.Length) Limit("Photo URI limit exceeded.");
            if (value.Length == 0 || value.Length % 4 != 0) Invalid("Invalid inline-photo base64 length.");
            var padding = value.EndsWith("==", StringComparison.Ordinal) ? 2 : value[^1] == '=' ? 1 : 0;
            for (var index = 0; index < value.Length - padding; index++)
            {
                Tick();
                if (Base64Digit(value[index]) < 0) Invalid("Invalid inline-photo base64 alphabet or padding.");
            }
            if ((padding == 2 && (Base64Digit(value[^3]) & 15) != 0) ||
                (padding == 1 && (Base64Digit(value[^2]) & 3) != 0)) Invalid("Invalid inline-photo base64 padding bits.");
            AdmitEmbeddedPhoto(value.AsSpan(), mediaType);
            return prefix + value;
        }

        private void AdmitEmbeddedPhoto(ReadOnlySpan<char> base64, string mediaType)
        {
            if (base64.IsEmpty || base64.Length > MaximumEmbeddedPhotoCharacters)
                Limit("Embedded photo byte limit exceeded.");
            if (base64.Length % 4 != 0) Invalid("Invalid embedded-photo base64 length.");
            Charge(base64.Length);
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = new byte[Math.Min(MaximumEmbeddedPhotoBytes, (base64.Length / 4) * 3)];
            try
            {
                if (!Convert.TryFromBase64Chars(base64, bytes, out var length) ||
                    length is 0 or > MaximumEmbeddedPhotoBytes)
                    Invalid("Invalid or oversized embedded-photo bytes.");
                cancellationToken.ThrowIfCancellationRequested();
                try { _ = ContactPhotoImageAdmission.Admit(bytes.AsSpan(0, length), mediaType); }
                catch (ContactPhotoContentRejectedException)
                {
                    Unsupported("Embedded photo bytes do not match a supported image format.");
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }

        private static int Base64Digit(char value) => value switch
        {
            >= 'A' and <= 'Z' => value - 'A', >= 'a' and <= 'z' => value - 'a' + 26,
            >= '0' and <= '9' => value - '0' + 52, '+' => 62, '/' => 63, _ => -1
        };

        private string Decode(string value, bool organizationValue)
        {
            var decoded = new StringBuilder();
            for (var index = 0; index < value.Length; index++)
            {
                Tick();
                var c = value[index];
                if (c == '\\')
                {
                    if (++index == value.Length) Invalid("An escape sequence is incomplete.");
                    c = value[index];
                    c = c is 'n' or 'N' ? ' ' : c is '\\' or ',' or ';' ? c : throw new VCardParseException(
                        VCardParseFailureReason.UnsupportedFeature, "Unsupported text escape.");
                    AppendCharacter(c);
                }
                else if (c == ';' && organizationValue) Append(" / ");
                else
                {
                    if (c == ',' || c == ';') Unsupported("Unescaped structured/list values require manual review.");
                    AppendCharacter(c);
                }
            }
            return decoded.ToString().Trim();

            void Append(string text)
            {
                if (text.Length > limits.MaximumFieldCharacters - decoded.Length) Limit("Projected field limit exceeded.");
                decoded.Append(text);
            }
            void AppendCharacter(char character)
            {
                if (decoded.Length >= limits.MaximumFieldCharacters) Limit("Projected field limit exceeded.");
                decoded.Append(character);
            }
        }

        private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;
        private static bool IsToken(string value) => value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
        private void Retain(int characters)
        {
            if (characters > limits.MaximumProjectedCharacters - projected) Limit("Total projection character limit exceeded.");
            projected += characters;
        }
        private void Tick() { if ((work & 255) == 0) cancellationToken.ThrowIfCancellationRequested(); Charge(1); }
        private void Charge(int amount)
        {
            if (amount > limits.MaximumWorkUnits - work) Limit("Parser work limit exceeded.");
            work += amount;
        }
        private static void Invalid(string detail) => throw new VCardParseException(VCardParseFailureReason.InvalidStructure, detail);
        private static void Unsupported(string detail) => throw new VCardParseException(VCardParseFailureReason.UnsupportedFeature, detail);
        private static void Limit(string detail) => throw new VCardParseException(VCardParseFailureReason.LimitExceeded, detail);
    }
}
