using System.Security.Cryptography;
using Tapal.Core.Domain;

namespace Tapal.Data.Store;

/// <summary>
/// Private synchronous capture for a future provider publication command. Owned
/// bytes are borrowed only by internal consumers until disposal. This object is
/// single-consumer and grants no provider ticket or publication authority.
/// </summary>
internal sealed class ProviderContentPayloadSnapshot : IDisposable
{
    private readonly ProviderContentPayload payload;
    private readonly byte[] raw;
    private readonly byte[][] attachments;
    private bool disposed;

    private ProviderContentPayloadSnapshot(ProviderContentPayload payload, byte[] raw, byte[][] attachments)
    {
        this.payload = payload;
        this.raw = raw;
        this.attachments = attachments;
    }

    internal ProviderContentPayload Payload
    {
        get { ObjectDisposedException.ThrowIf(disposed, this); return payload; }
    }

    /// <summary>
    /// Copies and validates before returning; no deferred reads of caller data.
    /// Count-first indexed copies and final count checks bound collections and
    /// detect some changes, but cannot atomically capture concurrent mutation.
    /// Callers must not mutate collections or bytes during this call. A hostile
    /// custom collection/memory implementation can throw or block in its own code;
    /// this boundary does not promise a hard deadline or a total heap limit.
    /// </summary>
    internal static ProviderContentPayloadSnapshot Capture(ProviderContentPayload value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(value);
        ct.ThrowIfCancellationRequested();
        var status = value.Status;
        var sourceRaw = value.RawMime;
        if (sourceRaw.Length > ProviderContentPayloadLimits.MaximumRawBytes)
            throw Invalid("Provider raw content exceeds the payload limit.");
        var rawHash = HashText(value.RawSha256);
        var diagnosticSource = value.Diagnostics;
        var diagnosticCount = Count(diagnosticSource, ProviderContentPayloadLimits.MaximumDiagnostics);
        var attachmentSource = value.Attachments;
        var attachmentCount = Count(attachmentSource, ProviderContentPayloadLimits.MaximumAttachments);
        var sourceProjection = value.Projection;
        if (status == ProviderContentProjectionStatus.Complete)
        {
            if (sourceProjection is null || diagnosticCount != 0 || sourceRaw.IsEmpty)
                throw Invalid("Complete provider content requires nonempty original bytes and a projection without diagnostics.");
        }
        else if (status == ProviderContentProjectionStatus.RawRetained)
        {
            if (sourceProjection is not null || attachmentCount != 0 || diagnosticCount == 0)
                throw Invalid("Retained provider originals cannot expose a partial projection.");
        }
        else throw Invalid("A new provider payload requires an explicit projection observation.");

        var diagnostics = new ProviderContentDiagnosticCode[diagnosticCount];
        var seen = new HashSet<ProviderContentDiagnosticCode>();
        for (var index = 0; index < diagnostics.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var code = diagnosticSource[index];
            if (!Enum.IsDefined(code) || !seen.Add(code)) throw Invalid("Provider diagnostic codes are invalid.");
            diagnostics[index] = code;
        }
        UnchangedCount(diagnosticSource, diagnosticCount);

        var textCharacters = 0;
        ProviderMimeProjection? projection = null;
        if (sourceProjection is not null)
        {
            ValidateListProof(sourceProjection);
            ValidateImportanceProof(sourceProjection);
            if (sourceProjection.CleaningProtectionHeaders is { } protection &&
                (!protection.MatchesBoundedRaw(rawHash) || sourceProjection.MailingListEvidence.ObservedListId is null))
                throw Invalid("Provider cleaning header evidence belongs to different raw content or exceeds its independent policy.");
            projection = sourceProjection with
            {
                HeaderMessageId = Text(sourceProjection.HeaderMessageId, false),
                From = Text(sourceProjection.From, true)!,
                To = Addresses(sourceProjection.To),
                Cc = Addresses(sourceProjection.Cc),
                Bcc = Addresses(sourceProjection.Bcc),
                Subject = Text(sourceProjection.Subject, true)!,
                HeaderDate = sourceProjection.HeaderDate,
                PlainTextBody = Text(sourceProjection.PlainTextBody, false),
                HtmlBody = Text(sourceProjection.HtmlBody, false)
            };
        }

        byte[]? raw = null;
        var buffers = new byte[attachmentCount][];
        var transferred = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            raw = new byte[sourceRaw.Length];
            sourceRaw.Span.CopyTo(raw);
            VerifyHash(raw, rawHash, ct);
            var copied = new ProviderContentAttachmentPayload[attachmentCount];
            long aggregate = 0;
            for (var index = 0; index < copied.Length; index++)
            {
                ct.ThrowIfCancellationRequested();
                var item = attachmentSource[index];
                if (item is null || item.Ordinal != index || item.MimeMetadata is null)
                    throw Invalid("Provider attachments require ordered occurrences and explicit MIME metadata.");
                var content = item.Content;
                if (content.Length > ProviderContentPayloadLimits.MaximumAttachmentBytes)
                    throw Invalid("A provider attachment exceeds the payload limit.");
                aggregate += content.Length;
                if (aggregate > ProviderContentPayloadLimits.MaximumAggregateAttachmentBytes)
                    throw Invalid("Provider attachments exceed the aggregate payload limit.");
                var fileName = Text(item.FileName, true)!;
                var contentType = Text(item.ContentType, true)!;
                var contentId = Text(item.MimeMetadata.ContentId, false);
                var disposition = Text(item.MimeMetadata.Disposition, false);
                if (string.IsNullOrWhiteSpace(contentType))
                    throw Invalid("A provider attachment media type is required.");
                ValidateMimeMetadata(contentId, disposition, ct);
                var hash = HashText(item.Sha256);
                ct.ThrowIfCancellationRequested();
                var bytes = new byte[content.Length];
                buffers[index] = bytes;
                content.Span.CopyTo(bytes);
                VerifyHash(bytes, hash, ct);
                copied[index] = new ProviderContentAttachmentPayload(index, fileName, contentType,
                    bytes, hash, new AttachmentMimeMetadata(contentId, disposition));
            }
            UnchangedCount(attachmentSource, attachmentCount);
            ct.ThrowIfCancellationRequested();
            var snapshotPayload = new ProviderContentPayload(raw, rawHash, status,
                Array.AsReadOnly(diagnostics), projection, Array.AsReadOnly(copied));
            var result = new ProviderContentPayloadSnapshot(snapshotPayload, raw, buffers);
            transferred = true;
            return result;
        }
        finally
        {
            if (!transferred)
            {
                if (raw is not null) CryptographicOperations.ZeroMemory(raw);
                foreach (var bytes in buffers)
                    if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            }
        }

        string? Text(string? text, bool required)
        {
            ct.ThrowIfCancellationRequested();
            if (text is null)
            {
                if (required) throw Invalid("A required provider projection value is absent.");
                return null;
            }
            if (text.Length > ProviderContentPayloadLimits.MaximumProjectedTextCharacters - textCharacters)
                throw Invalid("Provider projected text exceeds the payload limit.");
            textCharacters += text.Length;
            // Reject lossy serialization of malformed UTF-16, without normalizing
            // MIME content, CID case, whitespace, filenames or body line endings.
            for (var index = 0; index < text.Length; index++)
            {
                if ((index & 4095) == 0) ct.ThrowIfCancellationRequested();
                if (char.IsHighSurrogate(text[index]))
                {
                    if (++index >= text.Length || !char.IsLowSurrogate(text[index]))
                        throw Invalid("Provider projected text contains invalid Unicode.");
                }
                else if (char.IsLowSurrogate(text[index])) throw Invalid("Provider projected text contains invalid Unicode.");
            }
            return text;
        }

        void ValidateImportanceProof(ProviderMimeProjection source)
        {
            ct.ThrowIfCancellationRequested();
            var observed = source.ObservedImportance;
            if (observed == MailImportance.Unknown) return;
            if (!MailImportancePolicy.IsKnown(observed) || !source.HasImportanceProofForRaw(rawHash))
                throw Invalid("Provider MIME Importance proof belongs to different raw content.");
        }

        void ValidateListProof(ProviderMimeProjection source)
        {
            ct.ThrowIfCancellationRequested();
            var evidence = source.MailingListEvidence;
            if (evidence.Source == InboxClassificationSource.Unknown && evidence.ObservedListId is null)
                return;
            // RawSha256 is checked against copied bytes before this snapshot is
            // published. A public record `with` cannot transplant positive proof
            // to unrelated raw MIME and retain a valid store admission.
            if (evidence.Source != InboxClassificationSource.VerifiedMimeListId ||
                !source.HasListIdProofForRaw(rawHash))
                throw Invalid("Provider MIME List-ID proof belongs to different raw content.");
            var id = evidence.ObservedListId;
            if (!ObservedMailingListIdentity.IsSupported(id))
                throw Invalid("Provider MIME List-ID proof is invalid.");
            _ = Text(id, true);
        }

        IReadOnlyList<string> Addresses(IReadOnlyList<string> source)
        {
            // The parser uses an aggregate text bound, not a 4096-recipient cap.
            var count = Count(source, ProviderContentPayloadLimits.MaximumProjectedTextCharacters);
            var copy = new string[count];
            for (var index = 0; index < count; index++) copy[index] = Text(source[index], true)!;
            UnchangedCount(source, count);
            return Array.AsReadOnly(copy);
        }
    }

    private static void ValidateMimeMetadata(string? contentId, string? disposition, CancellationToken ct)
    {
        if (contentId is not null)
        {
            var hasNonWhitespace = false;
            for (var index = 0; index < contentId.Length; index++)
            {
                if ((index & 4095) == 0) ct.ThrowIfCancellationRequested();
                if (char.IsControl(contentId[index])) throw Invalid("A provider attachment content ID is invalid.");
                hasNonWhitespace |= !char.IsWhiteSpace(contentId[index]);
            }
            if (!hasNonWhitespace) throw Invalid("A provider attachment content ID is invalid.");
        }
        if (disposition is not null)
        {
            if (disposition.Length == 0) throw Invalid("A provider attachment disposition is invalid.");
            for (var index = 0; index < disposition.Length; index++)
            {
                if ((index & 4095) == 0) ct.ThrowIfCancellationRequested();
                var character = disposition[index];
                if (character <= ' ' || character >= '\u007f' || "()<>@,;:\\\"/[]?=".IndexOf(character) >= 0)
                    throw Invalid("A provider attachment disposition is invalid.");
            }
        }
    }

    private static int Count<T>(IReadOnlyList<T>? values, int maximum)
    {
        if (values is null) throw Invalid("An explicit provider content collection is required.");
        var count = values.Count;
        if (count < 0 || count > maximum) throw Invalid("A provider content collection exceeds its limit.");
        return count;
    }

    private static void UnchangedCount<T>(IReadOnlyList<T> values, int expected)
    {
        if (values.Count != expected) throw Invalid("A provider content collection changed during capture.");
    }

    private static string HashText(string value)
    {
        if (value is null || value.Length != 64 || value.Any(character =>
                character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw Invalid("A provider content hash is invalid.");
        return value;
    }

    private static void VerifyHash(byte[] bytes, string expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
        ct.ThrowIfCancellationRequested();
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
            throw Invalid("Provider content does not match its declared hash.");
    }

    private static InvalidDataException Invalid(string message) => new(message);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CryptographicOperations.ZeroMemory(raw);
        foreach (var bytes in attachments) CryptographicOperations.ZeroMemory(bytes);
    }
}
