using System.Security.Cryptography;
using System.Text;
using MimeKit;
using MimeKit.Utils;
using Tapal.Core.Mime;

namespace Tapal.Mime;

/// <summary>
/// Creates an owned original-byte snapshot plus an explicitly fallible display
/// projection. It neither assigns local identity nor writes import ownership.
/// MIME diagnostics mean the original is recoverable, not that import is complete.
/// </summary>
public static class ByteMimeParser
{
    /// <summary>
    /// Copies input before the first asynchronous operation. The caller may release
    /// its input after this call returns its task. The returned document must be disposed.
    /// Resource-limit failures throw; recoverable syntax/projection gaps retain raw bytes
    /// with diagnostics. No unbounded disk spool or implicit resource policy is selected.
    /// </summary>
    public static Task<OwnedMimeImportDocument> ParseAsync(ReadOnlyMemory<byte> rawMime,
        MimeImportLimits limits, CancellationToken cancellationToken) =>
        ParseOriginalAsync(rawMime, limits, cancellationToken, includeReplyHeaders: false, includeUnsubscribeHeaders: false, includeCleaningProtection: false);

    /// <summary>
    /// Explicitly observe bounded reply headers using the SAME original byte
    /// parser and retirement. Ordinary parsing retains its existing defaults.
    /// Returned facts never grant source/account, delivery or absence authority.
    /// </summary>
    public static Task<OwnedMimeImportDocument> ParseWithReplyHeadersAsync(ReadOnlyMemory<byte> rawMime,
        MimeImportLimits limits, CancellationToken cancellationToken) =>
        ParseOriginalAsync(rawMime, limits, cancellationToken, includeReplyHeaders: true, includeUnsubscribeHeaders: false, includeCleaningProtection: false);

    /// <summary>
    /// Explicit literal original header observation through the same MIME parser
    /// and document owner. It grants no URI, sender-authentication or effect right.
    /// Ordinary import and reply callers do not request this projection.
    /// </summary>
    public static Task<OwnedMimeImportDocument> ParseWithUnsubscribeHeadersAsync(ReadOnlyMemory<byte> rawMime,
        MimeImportLimits limits, CancellationToken cancellationToken) =>
        ParseOriginalAsync(rawMime, limits, cancellationToken, includeReplyHeaders: false, includeUnsubscribeHeaders: true, includeCleaningProtection: false);

    /// <summary>Explicit complete protection projection through the SAME owned byte/parser/retirement owner.</summary>
    public static Task<OwnedMimeImportDocument> ParseWithCleaningProtectionAsync(ReadOnlyMemory<byte> rawMime,
        MimeImportLimits limits, int remainingHeaderCharacters, CancellationToken cancellationToken) =>
        ParseOriginalAsync(rawMime, limits, cancellationToken, includeReplyHeaders: false,
            includeUnsubscribeHeaders: false, includeCleaningProtection: true, remainingHeaderCharacters);

    /// <summary>Optional ingestion evidence after ordinary projection, with an
    /// independent finite header policy. Refusal never changes body diagnostics.</summary>
    public static Task<OwnedMimeImportDocument> ParseWithIngestionCleaningEvidenceAsync(
        ReadOnlyMemory<byte> rawMime, MimeImportLimits limits, CancellationToken cancellationToken) =>
        ParseOriginalAsync(rawMime, limits, cancellationToken, false, false, false,
            includeIngestionCleaningEvidence: true);

    private static Task<OwnedMimeImportDocument> ParseOriginalAsync(ReadOnlyMemory<byte> rawMime,
        MimeImportLimits limits, CancellationToken cancellationToken, bool includeReplyHeaders,
        bool includeUnsubscribeHeaders, bool includeCleaningProtection, int remainingHeaderCharacters = 0,
        bool includeIngestionCleaningEvidence = false)
    {
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        if (remainingHeaderCharacters < 0) throw new ArgumentOutOfRangeException(nameof(remainingHeaderCharacters));
        cancellationToken.ThrowIfCancellationRequested();
        if (rawMime.Length > limits.MaximumRawBytes)
            throw new InvalidDataException("The MIME document exceeds the raw-byte limit.");
        return ParseOwnedAsync(rawMime.ToArray(), limits, cancellationToken, includeReplyHeaders, includeUnsubscribeHeaders, includeCleaningProtection, remainingHeaderCharacters, includeIngestionCleaningEvidence);
    }

    private static async Task<OwnedMimeImportDocument> ParseOwnedAsync(byte[] raw,
        MimeImportLimits limits, CancellationToken cancellationToken, bool includeReplyHeaders,
        bool includeUnsubscribeHeaders, bool includeCleaningProtection, int remainingHeaderCharacters,
        bool includeIngestionCleaningEvidence)
    {
        List<byte[]>? content = null;
        var transferred = false;
        try
        {
            content = [];
            var state = new ProjectionState(raw, limits, content, cancellationToken, includeReplyHeaders, includeUnsubscribeHeaders, includeCleaningProtection, remainingHeaderCharacters, includeIngestionCleaningEvidence);
            var projection = await state.ParseAsync();
            cancellationToken.ThrowIfCancellationRequested();
            var observation = state.BodySecurityObservation;
            // Any separate parse/projection gap prevents a positive packaging
            // observation. multipart/encrypted itself already reports the
            // existing UnsupportedEntity diagnostic.
            if (state.Diagnostics.Any(diagnostic => diagnostic.Code != MimeImportDiagnosticCode.UnsupportedEntity))
                observation = MimeBodySecurityObservation.Unknown;
            else if (observation == MimeBodySecurityObservation.Unknown &&
                state.Diagnostics.Any(diagnostic => diagnostic.Code == MimeImportDiagnosticCode.UnsupportedEntity))
                observation = MimeBodySecurityObservation.OtherUnsupported;
            var document = new OwnedMimeImportDocument(raw, projection, state.Attachments,
                content, state.Diagnostics, observation);
            transferred = true;
            return document;
        }
        finally
        {
            if (!transferred)
            {
                CryptographicOperations.ZeroMemory(raw);
                if (content is not null)
                    foreach (var bytes in content) CryptographicOperations.ZeroMemory(bytes);
            }
        }
    }

    private sealed class ProjectionState(byte[] raw, MimeImportLimits limits,
        List<byte[]> contents, CancellationToken cancellationToken, bool includeReplyHeaders,
        bool includeUnsubscribeHeaders, bool includeCleaningProtection, int remainingHeaderCharacters,
        bool includeIngestionCleaningEvidence)
    {
        private readonly Dictionary<MimeEntity, (long Start, long End)> ranges = new();
        private readonly List<MimeEntity> entities = [];
        private readonly List<MimeMessage> messages = [];
        private int decodedBytes;
        private int textCharacters;
        private int activeDepth;
        private bool depthReported;
        private string? plain;
        private string? html;
        public List<MimeImportAttachment> Attachments { get; } = [];
        public List<MimeImportDiagnostic> Diagnostics { get; } = [];
        public MimeBodySecurityObservation BodySecurityObservation { get; private set; }

        public async Task<MimeImportProjection> ParseAsync()
        {
            using var source = new MemoryStream(raw, writable: false);
            var options = new ParserOptions { MaxMimeDepth = limits.MaximumMimeDepth };
            var parser = new MimeParser(options, source, MimeFormat.Entity, persistent: true);
            parser.MimeMessageBegin += (_, args) => messages.Add(args.Message);
            parser.MimeEntityBegin += (_, args) =>
            {
                // Begin follows header/entity allocation but precedes its content.
                // Retain even the first over-limit object for failed-parse cleanup.
                entities.Add(args.Entity);
                cancellationToken.ThrowIfCancellationRequested();
                if (entities.Count > limits.MaximumEntities)
                    throw new InvalidDataException("The MIME document exceeds the entity-count limit.");
                if (activeDepth++ >= limits.MaximumMimeDepth && !depthReported)
                {
                    depthReported = true;
                    Add(MimeImportDiagnosticCode.DepthLimit, "Nested MIME content reaches the configured projection depth limit.");
                }
            };
            parser.MimeEntityEnd += (_, args) =>
            {
                ranges[args.Entity] = (args.HeadersEndOffset, args.EndOffset);
                activeDepth--;
            };
            try
            {
                MimeMessage message;
                try
                {
                    message = await parser.ParseMessageAsync(cancellationToken);
                }
                catch (FormatException)
                {
                    Add(MimeImportDiagnosticCode.InvalidMessage, "The MIME message could not be parsed.");
                    return EmptyProjection();
                }
                if (message.Headers.Count == 0)
                    Add(MimeImportDiagnosticCode.InvalidMessage, "The message has no parsed headers.");
                var from = HeaderValues(message, HeaderId.From);
                foreach (var header in message.Headers.Where(header => header.Id == HeaderId.From))
                    if (!InternetAddressList.TryParse(header.RawValue, out _))
                        Add(MimeImportDiagnosticCode.InvalidMessage, "A From header could not be parsed as addresses.");
                var to = Addresses(message, HeaderId.To);
                var cc = Addresses(message, HeaderId.Cc);
                var bcc = Addresses(message, HeaderId.Bcc);
                var subject = Text(message.Subject ?? string.Empty);
                var id = message.MessageId;
                if (id is not null) Text(id);
                var dates = message.Headers.Where(header => header.Id == HeaderId.Date).ToArray();
                DateTimeOffset? date = null;
                if (dates.Length == 1 && DateUtils.TryParse(dates[0].RawValue, out var parsedDate)) date = parsedDate;
                else if (dates.Length > 0)
                    Add(MimeImportDiagnosticCode.InvalidMessage, "The message date is invalid or ambiguous.");
                if (message.Headers.Count(header => header.Id == HeaderId.MessageId) > 1)
                    Add(MimeImportDiagnosticCode.InvalidMessage, "The message has multiple Message-ID headers.");
                else if (message.Headers.Contains(HeaderId.MessageId) && string.IsNullOrWhiteSpace(id))
                    Add(MimeImportDiagnosticCode.InvalidMessage, "The Message-ID header could not be projected.");
                if (message.Body is null)
                    Add(MimeImportDiagnosticCode.MissingBody, "No MIME body could be projected.");
                else
                {
                    if (!TryBodyRange(message.Body, out var bodyStart, out _) || !HasHeaderSeparator(bodyStart))
                        Add(MimeImportDiagnosticCode.MalformedStructure, "The message header/body separator is missing.");
                    await VisitAsync(message.Body, 0, forceAttachment: false);
                }
                var projection = new MimeImportProjection(id, from, to, cc, bcc, subject, date, plain, html)
                {
                    ListIdentity = VerifiedMimeListId.FromParsedHeaders(message.Headers),
                    Importance = VerifiedMimeImportance.FromParsedHeaders(message.Headers, cancellationToken),
                    ReplyHeaders = includeReplyHeaders && Diagnostics.Count == 0
                        ? MimeReplyHeaderObservation.FromParsedMessage(message, cancellationToken)
                        : MimeReplyHeaderObservation.Unknown,
                    ClientOperationId = includeReplyHeaders && Diagnostics.Count == 0
                        ? MimeReplyHeaderObservation.ExactClientOperationId(message, cancellationToken)
                        : null
                };
                if (includeUnsubscribeHeaders && Diagnostics.Count == 0)
                {
                    // The header owner admits its complete temporary/target text
                    // allowance BEFORE Header.Value, including later refusals.
                    var headers = MimeUnsubscribeHeaderObservation.FromParsedHeaders(
                        message.Headers, projection.ListIdentity,
                        limits.MaximumProjectedTextCharacters - textCharacters,
                        out var chargedCharacters, cancellationToken);
                    textCharacters = checked(textCharacters + chargedCharacters);
                    projection = projection with { UnsubscribeHeaders = headers };
                }
                if (includeCleaningProtection && Diagnostics.Count == 0)
                {
                    var headers = CleaningMimeHeaderFields.ObserveComplete(raw,
                        Math.Min(limits.MaximumProjectedTextCharacters - textCharacters, remainingHeaderCharacters),
                        out var chargedCharacters, cancellationToken);
                    textCharacters = checked(textCharacters + chargedCharacters);
                    projection = projection with { CleaningProtectionHeaders = headers,
                        CleaningProtectionChargedCharacters = chargedCharacters };
                }
                if (includeIngestionCleaningEvidence && Diagnostics.Count == 0)
                {
                    // This is additional purpose funding, not unused body credit.
                    // The SAME tokenizer charges every attempted prefix/factory;
                    // optional null does not add diagnostics or change projection.
                    var headers = CleaningMimeHeaderFields.ObserveComplete(raw,
                        Tapal.Core.Contracts.OriginalMailingListCleaningLimits.MaximumIngestionHeaderCharacters,
                        out _, cancellationToken);
                    projection = projection with { IngestionCleaningProtectionHeaders = headers };
                }
                return projection;
            }
            finally
            {
                // A failed child may not yet be linked to its parent; root-only
                // cleanup would miss it. MimeKit disposal is idempotent.
                try
                {
                    foreach (var entity in entities) entity.Dispose();
                }
                finally
                {
                    foreach (var message in messages) message.Dispose();
                }
            }
        }

        private async Task VisitAsync(MimeEntity entity, int depth, bool forceAttachment)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (depth >= limits.MaximumMimeDepth ||
                (entity is MimePart && entity.ContentType.MediaType.Equals("multipart", StringComparison.OrdinalIgnoreCase)))
            {
                Add(MimeImportDiagnosticCode.DepthLimit, "A nested MIME structure could not be projected within the depth limit.");
                return;
            }
            if (!ValidateHeaders(entity, out var validatedRfc2231FileName)) return;
            if (depth == 0 && !forceAttachment)
                BodySecurityObservation = ObserveTopLevelBody(entity);
            var name = validatedRfc2231FileName ?? entity.ContentDisposition?.FileName ?? entity.ContentType.Name;
            var isAttachment = forceAttachment || entity.IsAttachment || !string.IsNullOrEmpty(name) ||
                entity is MessagePart || (entity is MimePart && entity is not TextPart) ||
                (entity is TextPart otherText && !otherText.IsPlain && !otherText.IsHtml);
            if (entity is Multipart multipart)
            {
                if (!HasClosingBoundary(multipart))
                    Add(MimeImportDiagnosticCode.MalformedStructure, "A multipart closing boundary is missing or unavailable.");
                if (isAttachment)
                {
                    await AddContainerAttachmentAsync(entity, name);
                    return;
                }
                if (multipart.ContentType.MediaSubtype.Equals("encrypted", StringComparison.OrdinalIgnoreCase))
                {
                    Add(MimeImportDiagnosticCode.UnsupportedEntity, "Encrypted MIME content remains available only in the original message.");
                    return;
                }
                var relatedRoot = multipart is MultipartRelated related ? related.Root : null;
                foreach (var child in multipart)
                    await VisitAsync(child, depth + 1, relatedRoot is not null && !ReferenceEquals(child, relatedRoot));
                return;
            }
            if (entity is MessagePart attachedMessage)
            {
                if (attachedMessage.Message is null)
                    Add(MimeImportDiagnosticCode.MalformedStructure, "An attached message has no parsed message structure.");
                await AddContainerAttachmentAsync(entity, name);
                return;
            }
            if (entity is not MimePart part)
            {
                Add(MimeImportDiagnosticCode.AttachmentUnavailable, "A MIME entity has no readable content stream.");
                return;
            }
            byte[]? decoded = null;
            try
            {
                var remaining = limits.MaximumAggregateDecodedBytes - decodedBytes;
                var maximum = isAttachment ? Math.Min(limits.MaximumDecodedAttachmentBytes, remaining) : remaining;
                var content = part.Content;
                if (content is not null)
                {
                    var source = content.Stream;
                    if (source is null)
                    {
                        Add(MimeImportDiagnosticCode.AttachmentUnavailable, "A MIME entity has no readable content stream.");
                        return;
                    }
                    decoded = await MimeTransferDecoder.DecodeAsync(source, content.Encoding,
                        maximum, cancellationToken);
                }
                else if (TryBodyRange(part, out _, out var emptyLength) && emptyLength == 0)
                    decoded = []; // MimeKit omits Content for a valid zero-byte part.
                else
                {
                    Add(MimeImportDiagnosticCode.AttachmentUnavailable, "A MIME entity has no readable content stream.");
                    return;
                }
                decodedBytes += decoded.Length;
                if (isAttachment)
                {
                    AddAttachment(entity, name, decoded);
                    decoded = null; // ownership transferred to contents
                }
                else if (part is TextPart text)
                {
                    var body = DecodeText(decoded, text.ContentType.Charset);
                    if (body is null) return;
                    if (text.IsPlain && plain is null) plain = body;
                    else if (text.IsHtml && html is null) html = body;
                    else Add(MimeImportDiagnosticCode.UnsupportedEntity,
                        "Additional body alternatives or fragments are retained only in the original message.");
                }
            }
            catch (FormatException)
            {
                Add(MimeImportDiagnosticCode.InvalidTransferEncoding, "A MIME entity has malformed transfer-encoded content.");
            }
            catch (NotSupportedException)
            {
                Add(MimeImportDiagnosticCode.InvalidTransferEncoding, "A MIME entity uses an unsupported transfer encoding.");
            }
            finally
            {
                if (decoded is not null) CryptographicOperations.ZeroMemory(decoded);
            }
        }

        private bool ValidateHeaders(MimeEntity entity, out string? validatedRfc2231FileName)
        {
            validatedRfc2231FileName = null;
            // Known absent metadata must not be inferred from a present header
            // that the library could not project, or from one of several values.
            var contentIds = entity.Headers.Where(header => header.Id == HeaderId.ContentId).ToArray();
            var contentId = entity.ContentId;
            if (contentIds.Length > 1 || (contentIds.Length == 1 &&
                (string.IsNullOrWhiteSpace(contentId) || contentId.Any(char.IsControl))))
            {
                Add(MimeImportDiagnosticCode.MalformedStructure, "An entity has an invalid or ambiguous content identifier.");
                return false;
            }
            var dispositions = entity.Headers.Where(header => header.Id == HeaderId.ContentDisposition).ToArray();
            if (dispositions.Length > 1 || (dispositions.Length == 1 &&
                (!ContentDisposition.TryParse(dispositions[0].RawValue, out var disposition) ||
                 string.IsNullOrEmpty(disposition.Disposition) || disposition.Disposition.Any(character =>
                     character <= ' ' || character >= '\u007f' || "()<>@,;:\\\"/[]?=".IndexOf(character) >= 0) ||
                 entity.ContentDisposition is null ||
                 !string.Equals(disposition.Disposition, entity.ContentDisposition.Disposition, StringComparison.OrdinalIgnoreCase))))
            {
                Add(MimeImportDiagnosticCode.MalformedStructure, "An entity has an invalid or ambiguous content disposition.");
                return false;
            }
            var types = entity.Headers.Where(header => header.Id == HeaderId.ContentType).ToArray();
            if (types.Length > 1 || (types.Length == 1 && !ContentType.TryParse(types[0].RawValue, out _)))
            {
                Add(MimeImportDiagnosticCode.MalformedStructure, "An entity has an invalid or ambiguous content type.");
                return false;
            }
            try
            {
                var rawDisposition = dispositions.Length == 1
                    ? Encoding.Latin1.GetString(dispositions[0].RawValue)
                    : null;
                var rawType = types.Length == 1
                    ? Encoding.Latin1.GetString(types[0].RawValue)
                    : null;
                validatedRfc2231FileName = SimpleMimeParser.ValidateAndDecodeRfc2231FileNameHeaders(
                    rawDisposition, rawType, cancellationToken);
            }
            catch (FormatException)
            {
                Add(MimeImportDiagnosticCode.MalformedStructure,
                    "An entity has an unsupported or malformed MIME filename continuation.");
                return false;
            }
            var transfers = entity.Headers.Where(header => header.Id == HeaderId.ContentTransferEncoding).ToArray();
            if (transfers.Length > 1 || (transfers.Length == 1 && !IsKnownTransfer(Encoding.ASCII.GetString(transfers[0].RawValue))))
            {
                Add(MimeImportDiagnosticCode.InvalidTransferEncoding, "An entity has an unknown or ambiguous transfer encoding.");
                return false;
            }
            return true;
        }

        private static bool IsKnownTransfer(string value) => value.Trim().ToLowerInvariant() is
            "7bit" or "8bit" or "binary" or "base64" or "quoted-printable";

        private MimeBodySecurityObservation ObserveTopLevelBody(MimeEntity entity)
        {
            // A filename, signature attachment, nested part, or inferred default
            // Content-Type is never evidence of encrypted message content.
            if (entity.Headers.Count(header => header.Id == HeaderId.ContentType) != 1)
                return MimeBodySecurityObservation.Unknown;

            if (entity is Multipart multipart)
            {
                var subtype = multipart.ContentType.MediaSubtype;
                if (!subtype.Equals("encrypted", StringComparison.OrdinalIgnoreCase) &&
                    !subtype.Equals("signed", StringComparison.OrdinalIgnoreCase))
                    return MimeBodySecurityObservation.Unknown;
                if (multipart.Count != 2 || !HasClosingBoundary(multipart))
                    return MimeBodySecurityObservation.Unknown;
                var protocol = UniqueParameter(multipart, "protocol");
                if (protocol is null ||
                    !TryBodyRange(multipart[0], out _, out var controlLength) || controlLength == 0 ||
                    !TryBodyRange(multipart[1], out _, out var dataLength) || dataLength == 0)
                    return MimeBodySecurityObservation.Unknown;
                if (subtype.Equals("encrypted", StringComparison.OrdinalIgnoreCase))
                    return protocol.Equals("application/pgp-encrypted", StringComparison.OrdinalIgnoreCase) &&
                        HasExactContentType(multipart[0], protocol) &&
                        HasExactContentType(multipart[1], "application/octet-stream")
                        ? MimeBodySecurityObservation.DeclaredMultipartEncrypted
                        : MimeBodySecurityObservation.Unknown;
                var pgpSignature = protocol.Equals("application/pgp-signature", StringComparison.OrdinalIgnoreCase);
                var smimeSignature = protocol.Equals("application/pkcs7-signature", StringComparison.OrdinalIgnoreCase);
                var micalg = UniqueParameter(multipart, "micalg");
                return (pgpSignature || smimeSignature) &&
                    micalg is not null && HasValidMicalg(micalg, pgpSignature) &&
                    HasExactContentType(multipart[1], protocol)
                    ? MimeBodySecurityObservation.DeclaredSignedContainer
                    : MimeBodySecurityObservation.Unknown;
            }

            if (entity is not MimePart part ||
                !HasExactContentType(part, "application/pkcs7-mime") ||
                !TryBodyRange(part, out _, out var partLength) || partLength == 0)
                return MimeBodySecurityObservation.Unknown;
            var smimeType = UniqueParameter(part, "smime-type");
            if (smimeType is null) return MimeBodySecurityObservation.Unknown;
            if (smimeType.Equals("enveloped-data", StringComparison.OrdinalIgnoreCase))
                return MimeBodySecurityObservation.DeclaredSmimeEnvelopedData;
            if (smimeType.Equals("authEnveloped-data", StringComparison.OrdinalIgnoreCase))
                return MimeBodySecurityObservation.DeclaredSmimeAuthenticatedEnvelopedData;
            return smimeType.Equals("signed-data", StringComparison.OrdinalIgnoreCase)
                ? MimeBodySecurityObservation.DeclaredSignedContainer
                : MimeBodySecurityObservation.Unknown;
        }

        private static string? UniqueParameter(MimeEntity entity, string name)
        {
            var headers = entity.Headers.Where(header => header.Id == HeaderId.ContentType).Take(2).ToArray();
            if (headers.Length != 1 || !HasExactlyOneAsciiToken(headers[0].RawValue, name))
                return null;
            string? value = null;
            foreach (var parameter in entity.ContentType.Parameters)
            {
                if (!parameter.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                if (value is not null || string.IsNullOrWhiteSpace(parameter.Value)) return null;
                value = parameter.Value;
            }
            return value?.Trim();
        }

        private static bool HasExactlyOneAsciiToken(ReadOnlySpan<byte> header, string token)
        {
            var matches = 0;
            for (var index = 0; index <= header.Length - token.Length; index++)
            {
                var match = true;
                for (var offset = 0; offset < token.Length; offset++)
                {
                    var value = header[index + offset];
                    if (value is >= (byte)'A' and <= (byte)'Z') value += (byte)('a' - 'A');
                    if (value == (byte)token[offset]) continue;
                    match = false;
                    break;
                }
                if (match && ++matches > 1) return false;
            }
            return matches == 1;
        }

        private static bool HasValidMicalg(string value, bool pgpSignature)
        {
            // This is only syntax admission for a MIME declaration. The
            // claimed hash and signature are not verified here.
            if (value.Length is 0 or > 256) return false;
            var lastWasSeparator = true;
            var separators = 0;
            foreach (var character in value)
            {
                if (character == ',')
                {
                    if (lastWasSeparator) return false;
                    separators++;
                    lastWasSeparator = true;
                }
                else if ((character is >= 'a' and <= 'z') ||
                    (character is >= 'A' and <= 'Z') ||
                    (character is >= '0' and <= '9') || character == '-')
                    lastWasSeparator = false;
                else return false;
            }
            return !lastWasSeparator && (!pgpSignature ||
                (separators == 0 && value.Length > 4 &&
                 value.StartsWith("pgp-", StringComparison.OrdinalIgnoreCase)));
        }

        private static bool HasExactContentType(MimeEntity entity, string mimeType)
        {
            return HasExplicitContentType(entity) &&
                entity.ContentType.MimeType.Equals(mimeType, StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasExplicitContentType(MimeEntity entity)
        {
            var headers = entity.Headers.Where(header => header.Id == HeaderId.ContentType).Take(2).ToArray();
            return headers.Length == 1 && ContentType.TryParse(headers[0].RawValue, out var parsed) &&
                parsed.MimeType.Equals(entity.ContentType.MimeType, StringComparison.OrdinalIgnoreCase);
        }

        private async Task AddContainerAttachmentAsync(MimeEntity entity, string? name)
        {
            var transfer = entity.Headers[HeaderId.ContentTransferEncoding]?.Trim();
            if ((!string.IsNullOrEmpty(transfer) && !new[] { "7bit", "8bit", "binary" }.Contains(transfer, StringComparer.OrdinalIgnoreCase)) ||
                !TryBodyRange(entity, out var start, out var length))
            {
                Add(MimeImportDiagnosticCode.AttachmentUnavailable, "Original container attachment bytes could not be located without reconstruction.");
                return;
            }
            if (length > limits.MaximumDecodedAttachmentBytes || length > limits.MaximumAggregateDecodedBytes - decodedBytes)
                throw new InvalidDataException("The MIME document exceeds the decoded attachment limit.");
            byte[]? bytes = null;
            try
            {
                using var source = new MemoryStream(raw, start, length, writable: false);
                var encoding = transfer?.ToLowerInvariant() switch
                {
                    "7bit" => ContentEncoding.SevenBit,
                    "8bit" => ContentEncoding.EightBit,
                    "binary" => ContentEncoding.Binary,
                    _ => ContentEncoding.Default
                };
                bytes = await MimeTransferDecoder.DecodeAsync(source, encoding,
                    Math.Min(limits.MaximumDecodedAttachmentBytes, limits.MaximumAggregateDecodedBytes - decodedBytes),
                    cancellationToken);
                decodedBytes += bytes.Length;
                AddAttachment(entity, name, bytes);
                bytes = null;
            }
            catch (FormatException)
            {
                Add(MimeImportDiagnosticCode.InvalidTransferEncoding, "A container attachment violates its declared transfer encoding.");
            }
            finally
            {
                if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            }
        }

        private void AddAttachment(MimeEntity entity, string? name, byte[] bytes)
        {
            var ordinal = contents.Count;
            var descriptor = new MimeImportAttachment(ordinal,
                Text(string.IsNullOrEmpty(name) ? $"attachment-{ordinal + 1}" : name),
                Text(entity.ContentType.MimeType), OptionalText(entity.ContentDisposition?.Disposition),
                OptionalText(entity.ContentId), bytes.LongLength, Convert.ToHexStringLower(SHA256.HashData(bytes)));
            contents.Add(bytes);
            Attachments.Add(descriptor);
        }

        private bool TryBodyRange(MimeEntity entity, out int start, out int length)
        {
            start = length = 0;
            if (!ranges.TryGetValue(entity, out var range) || range.Start < 0 || range.End < range.Start || range.End > raw.Length)
                return false;
            start = (int)range.Start;
            length = (int)(range.End - range.Start);
            return true;
        }

        private bool HasHeaderSeparator(int bodyStart)
        {
            if (bodyStart < 2 || raw[bodyStart - 1] != '\n') return false;
            var previous = bodyStart - 2;
            if (raw[previous] == '\r') previous--;
            return previous >= 0 && raw[previous] == '\n';
        }

        private bool HasClosingBoundary(Multipart multipart)
        {
            if (string.IsNullOrEmpty(multipart.Boundary) || !TryBodyRange(multipart, out var start, out var length)) return false;
            var marker = "--" + multipart.Boundary + "--";
            var body = raw.AsSpan(start, length);
            while (!body.IsEmpty)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var newline = body.IndexOf((byte)'\n');
                var line = newline < 0 ? body : body[..newline];
                if (!line.IsEmpty && line[^1] == (byte)'\r') line = line[..^1];
                while (!line.IsEmpty && line[^1] is (byte)' ' or (byte)'\t') line = line[..^1];
                if (line.Length == marker.Length)
                {
                    var matches = true;
                    for (var i = 0; i < line.Length; i++)
                        if (marker[i] > 127 || line[i] != (byte)marker[i]) { matches = false; break; }
                    if (matches) return true;
                }
                if (newline < 0) break;
                body = body[(newline + 1)..];
            }
            return false;
        }

        private string? DecodeText(byte[] bytes, string? charset)
        {
            Encoding? encoding;
            try
            {
                var label = string.IsNullOrWhiteSpace(charset) ? "us-ascii" : charset.Trim();
                try { encoding = Encoding.GetEncoding(label); }
                catch (ArgumentException) { encoding = CodePagesEncodingProvider.Instance.GetEncoding(label); }
                if (encoding is null) throw new ArgumentException("Unknown MIME charset.");
                encoding = (Encoding)encoding.Clone();
                encoding.DecoderFallback = DecoderFallback.ExceptionFallback;
            }
            catch (ArgumentException)
            {
                Add(MimeImportDiagnosticCode.UnsupportedCharset, "A text entity declares an unsupported charset.");
                return null;
            }
            try
            {
                var count = encoding.GetCharCount(bytes);
                if (count > limits.MaximumProjectedTextCharacters - textCharacters)
                    throw new InvalidDataException("The MIME document exceeds the projected-text limit.");
                return Text(encoding.GetString(bytes));
            }
            catch (DecoderFallbackException)
            {
                Add(MimeImportDiagnosticCode.InvalidText, "Text bytes are invalid under their declared charset.");
                return null;
            }
        }

        private IReadOnlyList<string> Addresses(MimeMessage message, HeaderId id)
        {
            var result = new List<string>();
            foreach (var header in message.Headers.Where(header => header.Id == id))
            {
                if (string.IsNullOrWhiteSpace(header.Value)) continue;
                if (!InternetAddressList.TryParse(header.RawValue, out var addresses))
                {
                    Add(MimeImportDiagnosticCode.InvalidMessage, "An address header could not be projected.");
                    continue;
                }
                foreach (var address in addresses) result.Add(Text(address.ToString()));
            }
            return result;
        }

        private string HeaderValues(MimeMessage message, HeaderId id) =>
            Text(string.Join(", ", message.Headers.Where(header => header.Id == id).Select(header => header.Value)));

        private string Text(string value)
        {
            if (value.Length > limits.MaximumProjectedTextCharacters - textCharacters)
                throw new InvalidDataException("The MIME document exceeds the projected-text limit.");
            textCharacters += value.Length;
            return value;
        }

        private string? OptionalText(string? value) => value is null ? null : Text(value);
        private void Add(MimeImportDiagnosticCode code, string message) => Diagnostics.Add(new(code, message));
        private static MimeImportProjection EmptyProjection() => new(null, string.Empty, [], [], [], string.Empty, null, null, null);
    }
}
