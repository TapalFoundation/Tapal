using System.Security.Cryptography;
using Tapal.Core.Domain;

namespace Tapal.Mime;

/// <summary>
/// Owns copied buffers borrowed by Payload. Await persistence before disposing;
/// a retained Payload becomes unusable after disposal. Single-consumer, with no
/// concurrent mutation/disposal of this owner or its source during creation.
/// No persistence or provider identity resolution happens here.
/// </summary>
public sealed class OwnedProviderContentWrite : IDisposable
{
    private readonly ProviderContentPayload payload;
    private readonly byte[] raw;
    private readonly byte[][] attachments;
    private bool disposed;

    private OwnedProviderContentWrite(ProviderContentPayload payload, byte[] raw, byte[][] attachments)
    {
        this.payload = payload;
        this.raw = raw;
        this.attachments = attachments;
    }

    public ProviderContentPayload Payload
    {
        get { ObjectDisposedException.ThrowIf(disposed, this); return payload; }
    }

    /// <summary>
    /// Snapshot immutable metadata before the first await and copy original bytes
    /// without MIME serialization. Keep source alive until completion. Metadata
    /// strings cannot be zeroed; all newly owned byte arrays are cleared on failure.
    /// </summary>
    public static Task<OwnedProviderContentWrite> CreateAsync(
        OwnedProviderContent source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();
        var status = source.Status;
        var rawLength = source.RawLength;
        if (rawLength < 0 || rawLength > ProviderContentPayloadLimits.MaximumRawBytes)
            throw Invalid("The provider original exceeds the payload limit.");
        var rawHash = ValidateHash(source.RawSha256);
        var sourceCodes = source.Diagnostics;
        var codeCount = sourceCodes.Count;
        if (codeCount < 0 || codeCount > ProviderContentPayloadLimits.MaximumDiagnostics)
            throw Invalid("The provider diagnostic count is invalid.");
        var codes = new ProviderContentDiagnosticCode[codeCount];
        var seen = new HashSet<ProviderContentDiagnosticCode>();
        for (var i = 0; i < codes.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var code = sourceCodes[i];
            if (!Enum.IsDefined(code) || !seen.Add(code)) throw Invalid("Provider diagnostic codes are invalid.");
            codes[i] = code;
        }

        var sourceProjection = source.Projection;
        var descriptors = source.Attachments;
        var count = descriptors.Count;
        if (count < 0 || count > ProviderContentPayloadLimits.MaximumAttachments)
            throw Invalid("The provider attachment count exceeds the payload limit.");
        if (status == ProviderContentProjectionStatus.Complete)
        {
            if (sourceProjection is null || codes.Length != 0)
                throw Invalid("Complete provider content requires a complete projection without diagnostics.");
        }
        else if (status == ProviderContentProjectionStatus.RawRetained)
        {
            if (sourceProjection is not null || count != 0 || codes.Length == 0)
                throw Invalid("Retained provider originals cannot expose a partial projection.");
        }
        else throw Invalid("A new provider payload requires an explicit projection observation.");

        var textCharacters = 0;
        ProviderMimeProjection? projection = null;
        if (sourceProjection is not null)
        {
            var projected = new ProviderMimeProjection(
                Text(sourceProjection.MessageId, false), Text(sourceProjection.From, true)!,
                Addresses(sourceProjection.To), Addresses(sourceProjection.Cc), Addresses(sourceProjection.Bcc),
                Text(sourceProjection.Subject, true)!, sourceProjection.Date,
                Text(sourceProjection.PlainTextBody, false), Text(sourceProjection.HtmlBody, false));
            projection = sourceProjection.ListIdentity is { } listId
                ? projected.WithParsedListId(listId.ObservedId, rawHash)
                : projected;
            if (sourceProjection.Importance is { } importance)
                projection = projection.WithParsedImportance(importance.Value, rawHash);
            // Independent optional header funding; never spend ordinary body
            // textCharacters or reject Complete content because it is unavailable.
            if (sourceProjection.IngestionCleaningProtectionHeaders is { } headers &&
                sourceProjection.ListIdentity is not null && headers.MatchesBoundedRaw(rawHash))
                projection = projection.WithParsedCleaningProtection(headers);
        }
        var captured = new MimeImportAttachment[count];
        long aggregate = 0;
        for (var i = 0; i < captured.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var descriptor = descriptors[i];
            if (descriptor is null || descriptor.Ordinal != i || descriptor.Length < 0 ||
                descriptor.Length > ProviderContentPayloadLimits.MaximumAttachmentBytes)
                throw Invalid("A provider attachment occurrence or length is invalid.");
            aggregate += descriptor.Length;
            if (aggregate > ProviderContentPayloadLimits.MaximumAggregateAttachmentBytes)
                throw Invalid("Provider attachments exceed the aggregate payload limit.");
            captured[i] = new MimeImportAttachment(i, Text(descriptor.FileName, true)!,
                Text(descriptor.MediaType, true)!, Text(descriptor.Disposition, false),
                Text(descriptor.ContentId, false), descriptor.Length, ValidateHash(descriptor.Sha256));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return CopyAsync(source, checked((int)rawLength), rawHash, status, Array.AsReadOnly(codes),
            projection, captured, cancellationToken);

        string? Text(string? value, bool required)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (value is null)
            {
                if (required) throw Invalid("A required MIME projection value is absent.");
                return null;
            }
            if (value.Length > ProviderContentPayloadLimits.MaximumProjectedTextCharacters - textCharacters)
                throw Invalid("Provider projection text exceeds the payload limit.");
            textCharacters += value.Length;
            return value;
        }

        IReadOnlyList<string> Addresses(IReadOnlyList<string> values)
        {
            if (values is null) throw Invalid("An explicit MIME address list is required.");
            // The parser bounds nonempty address text, not recipient count.
            // Use that same text ceiling as a defensive allocation bound.
            var addressCount = values.Count;
            if (addressCount < 0 || addressCount > ProviderContentPayloadLimits.MaximumProjectedTextCharacters)
                throw Invalid("A MIME address list exceeds the payload limit.");
            var snapshot = new string[addressCount];
            for (var i = 0; i < snapshot.Length; i++) snapshot[i] = Text(values[i], true)!;
            return Array.AsReadOnly(snapshot);
        }
    }

    private static async Task<OwnedProviderContentWrite> CopyAsync(OwnedProviderContent source,
        int rawLength, string rawHash, ProviderContentProjectionStatus status,
        IReadOnlyList<ProviderContentDiagnosticCode> diagnostics, ProviderMimeProjection? projection,
        MimeImportAttachment[] descriptors, CancellationToken ct)
    {
        byte[]? raw = null;
        var buffers = new byte[descriptors.Length][];
        var transferred = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            raw = new byte[rawLength];
            using (var destination = new MemoryStream(raw, writable: true))
            {
                await source.CopyRawToAsync(destination, ct).ConfigureAwait(false);
                if (destination.Position != raw.Length) throw Invalid("The provider original length changed during capture.");
            }
            VerifyHash(raw, rawHash, ct);
            var payloads = new ProviderContentAttachmentPayload[descriptors.Length];
            for (var ordinal = 0; ordinal < descriptors.Length; ordinal++)
            {
                ct.ThrowIfCancellationRequested();
                var descriptor = descriptors[ordinal];
                var bytes = new byte[checked((int)descriptor.Length)];
                buffers[ordinal] = bytes;
                using (var destination = new MemoryStream(bytes, writable: true))
                {
                    await source.CopyAttachmentToAsync(ordinal, destination, ct).ConfigureAwait(false);
                    if (destination.Position != bytes.Length) throw Invalid("A provider attachment length changed during capture.");
                }
                VerifyHash(bytes, descriptor.Sha256, ct);
                payloads[ordinal] = new ProviderContentAttachmentPayload(ordinal, descriptor.FileName,
                    descriptor.MediaType, bytes, descriptor.Sha256,
                    new AttachmentMimeMetadata(descriptor.ContentId, descriptor.Disposition));
            }
            ct.ThrowIfCancellationRequested();
            var payload = new ProviderContentPayload(raw, rawHash, status, diagnostics, projection,
                Array.AsReadOnly(payloads));
            var result = new OwnedProviderContentWrite(payload, raw, buffers);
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
    }

    private static string ValidateHash(string hash)
    {
        if (hash is null || hash.Length != 64 || hash.Any(character =>
                character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw Invalid("A provider content hash is invalid.");
        return hash;
    }

    private static void VerifyHash(byte[] bytes, string expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
        ct.ThrowIfCancellationRequested();
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
            throw Invalid("Provider bytes changed during capture.");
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
