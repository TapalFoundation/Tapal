using System.Security.Cryptography;
using Tapal.Core.Domain;

namespace Tapal.Mime;

/// <summary>
/// Owns the byte buffers borrowed by one persistence request. Await the store
/// operation before disposing this object. A retained Request is not usable
/// after disposal. This object is single-consumer and is not thread-safe.
/// </summary>
public sealed class OwnedMimeImportWrite : IDisposable
{
    private readonly LocalImportMessageWrite request;
    private readonly byte[] raw;
    private readonly byte[][] attachments;
    private bool disposed;

    private OwnedMimeImportWrite(LocalImportMessageWrite request, byte[] raw, byte[][] attachments)
    {
        this.request = request;
        this.raw = raw;
        this.attachments = attachments;
    }

    public LocalImportMessageWrite Request
    {
        get { ObjectDisposedException.ThrowIf(disposed, this); return request; }
    }

    /// <summary>
    /// Copies a complete document without reserializing MIME. The caller owns
    /// identity and missing-date policy: localId and legacy candidates must be
    /// derived by the source adapter, and missingDate must be a stable fallback,
    /// not the current import time. No store write or ownership grant occurs here.
    /// Keep document alive and unchanged until this task finishes.
    /// </summary>
    public static Task<OwnedMimeImportWrite> CreateAsync(
        OwnedMimeImportDocument document,
        string localId,
        string accountId,
        string folderId,
        DateTimeOffset missingDate,
        IReadOnlyList<string> legacyCandidateIds,
        string? runFingerprint,
        DateTimeOffset importedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(localId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
        ArgumentNullException.ThrowIfNull(legacyCandidateIds);
        if (runFingerprint is not null) ArgumentException.ThrowIfNullOrWhiteSpace(runFingerprint);
        cancellationToken.ThrowIfCancellationRequested();
        if (!document.HasCompleteProjection)
            throw new InvalidDataException("MIME projection diagnostics must be resolved before import.");
        if (document.RawLength <= 0 || document.RawLength > LocalImportByteResourcePolicy.MaximumRawBytes)
            throw new InvalidDataException("MIME content must be nonempty and fit the import buffer limit.");

        // Snapshot caller-controlled collections before returning a task.
        var candidateCount = legacyCandidateIds.Count;
        if (candidateCount < 0 || candidateCount > LocalImportLegacyMessageIds.MaximumCandidateCount)
            throw new ArgumentException("Too many legacy identity candidates.", nameof(legacyCandidateIds));
        var candidates = new string[candidateCount];
        for (var index = 0; index < candidateCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = legacyCandidateIds[index];
            ArgumentException.ThrowIfNullOrWhiteSpace(candidate);
            candidates[index] = candidate;
        }
        if (legacyCandidateIds.Count != candidateCount)
            throw new ArgumentException("The legacy candidate collection changed during capture.", nameof(legacyCandidateIds));
        candidates = candidates.Distinct(StringComparer.Ordinal).ToArray();
        if (candidates.Length > LocalImportLegacyMessageIds.MaximumCandidateCount)
            throw new ArgumentException("Too many legacy identity candidates.", nameof(legacyCandidateIds));
        return CreateCoreAsync(document, localId, accountId, folderId, missingDate,
            Array.AsReadOnly(candidates), runFingerprint, importedAtUtc, cancellationToken);
    }

    private static async Task<OwnedMimeImportWrite> CreateCoreAsync(
        OwnedMimeImportDocument document,
        string localId,
        string accountId,
        string folderId,
        DateTimeOffset missingDate,
        IReadOnlyList<string> legacyCandidateIds,
        string? runFingerprint,
        DateTimeOffset importedAtUtc,
        CancellationToken cancellationToken)
    {
        var projection = document.Projection;
        var descriptors = document.Attachments;
        if (descriptors.Count > LocalImportByteResourcePolicy.MaximumAttachmentCount)
            throw new InvalidDataException("The MIME attachment count exceeds the local byte store limit.");
        long aggregateAttachmentBytes = 0;
        foreach (var descriptor in descriptors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (descriptor is null || descriptor.Length < 0 ||
                descriptor.Length > LocalImportByteResourcePolicy.MaximumAttachmentBytes ||
                descriptor.Length > LocalImportByteResourcePolicy.MaximumAggregateAttachmentBytes - aggregateAttachmentBytes)
                throw new InvalidDataException("The MIME attachment bytes exceed the local byte store limit.");
            aggregateAttachmentBytes += descriptor.Length;
        }
        byte[]? raw = null;
        var buffers = new byte[descriptors.Count][];
        var transferred = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            raw = new byte[checked((int)document.RawLength)];
            using (var destination = new MemoryStream(raw, writable: true))
            {
                await document.CopyRawToAsync(destination, cancellationToken).ConfigureAwait(false);
                if (destination.Position != raw.Length)
                    throw new InvalidDataException("MIME content length changed during import preparation.");
            }

            var payloads = new LocalImportAttachmentPayload[descriptors.Count];
            for (var ordinal = 0; ordinal < descriptors.Count; ordinal++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var descriptor = descriptors[ordinal];
                if (descriptor.Ordinal != ordinal || descriptor.Length < 0 || descriptor.Length > Array.MaxLength)
                    throw new InvalidDataException("Attachment length or occurrence is invalid.");
                var bytes = new byte[checked((int)descriptor.Length)];
                buffers[ordinal] = bytes;
                using (var destination = new MemoryStream(bytes, writable: true))
                {
                    await document.CopyAttachmentToAsync(ordinal, destination, cancellationToken).ConfigureAwait(false);
                    if (destination.Position != bytes.Length)
                        throw new InvalidDataException("Attachment length changed during import preparation.");
                }
                payloads[ordinal] = new LocalImportAttachmentPayload(descriptor.FileName, descriptor.MediaType, bytes)
                {
                    MimeMetadata = new AttachmentMimeMetadata(descriptor.ContentId, descriptor.Disposition)
                };
            }

            cancellationToken.ThrowIfCancellationRequested();
            // Domain requires a plain-text string. HTML-only and attachment-only
            // documents have an empty plain projection; raw bytes remain intact.
            var plain = projection.PlainTextBody ?? string.Empty;
            var lineEnd = plain.AsSpan().IndexOfAny('\r', '\n');
            var preview = lineEnd < 0 ? plain : plain[..lineEnd];
            var summary = new MailMessageSummary(localId, accountId, folderId,
                projection.From, projection.To, projection.Cc, projection.Subject,
                preview, projection.Date ?? missingDate, IsRead: true, IsFlagged: false,
                HasAttachments: payloads.Length > 0, ThreadId: projection.MessageId,
                ProviderMessageId: projection.MessageId)
            {
                HasKnownDate = projection.Date is not null
            };
            var message = new MailMessage(summary, plain, projection.HtmlBody, [], [], IsBodyTruncated: false)
            {
                Bcc = projection.Bcc
            };
            var write = new LocalImportMessageWrite(message, raw, Array.AsReadOnly(payloads),
                legacyCandidateIds, runFingerprint, importedAtUtc);
            var copiedFingerprint = LocalImportFingerprint.ForMessageRawBytes(raw);
            if (projection.ListIdentity is { } listId &&
                string.Equals(copiedFingerprint, document.RawFingerprint, StringComparison.Ordinal))
                write = write.WithParsedListId(listId.ObservedId, copiedFingerprint[^64..]);
            if (projection.Importance is { } importance &&
                string.Equals(copiedFingerprint, document.RawFingerprint, StringComparison.Ordinal))
                write = write.WithParsedImportance(importance.Value, copiedFingerprint[^64..]);
            if (projection.IngestionCleaningProtectionHeaders is { } headers && projection.ListIdentity is not null &&
                headers.MatchesBoundedRaw(copiedFingerprint[^64..]) && copiedFingerprint == document.RawFingerprint)
                write = write.WithParsedCleaningProtection(headers);
            var result = new OwnedMimeImportWrite(write, raw, buffers);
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

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CryptographicOperations.ZeroMemory(raw);
        foreach (var bytes in attachments) CryptographicOperations.ZeroMemory(bytes);
    }
}
