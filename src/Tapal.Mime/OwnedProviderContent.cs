using System.Security.Cryptography;
using Tapal.Core.Domain;

namespace Tapal.Mime;

/// <summary>
/// Single-consumer owned snapshot of one provider MIME payload. Incomplete
/// projection retains original bytes, but exposes neither partial display fields
/// nor actionable attachments. No local identity, storage keys, import ownership
/// or persistence receipt is created. Instances are not thread-safe; await copies
/// before further operations or disposal. Borrowed destination streams stay open.
/// </summary>
public sealed class OwnedProviderContent : IDisposable
{
    public const int MaximumRawBytes = 64 * 1024 * 1024;
    private static readonly MimeImportLimits Limits = new(
        MaximumRawBytes, 64, 4096, 64 * 1024 * 1024, 256 * 1024 * 1024, 4 * 1024 * 1024);

    private readonly OwnedMimeImportDocument? completeDocument;
    private readonly byte[]? retainedRaw;
    private readonly ProviderContentProjectionStatus status;
    private readonly IReadOnlyList<ProviderContentDiagnosticCode> diagnostics;
    private readonly long rawLength;
    private readonly string rawSha256;
    private bool disposed;

    private OwnedProviderContent(OwnedMimeImportDocument? completeDocument, byte[]? retainedRaw,
        long rawLength, string rawSha256, IReadOnlyList<ProviderContentDiagnosticCode> diagnostics)
    {
        this.completeDocument = completeDocument;
        this.retainedRaw = retainedRaw;
        this.rawLength = rawLength;
        this.rawSha256 = rawSha256;
        this.diagnostics = diagnostics;
        status = completeDocument is null
            ? ProviderContentProjectionStatus.RawRetained : ProviderContentProjectionStatus.Complete;
    }

    /// <summary>
    /// Captures input synchronously before returning its task. Input exceeding the
    /// raw limit is rejected without copying. Projection diagnostics or bounded
    /// parser InvalidDataException retain the original; cancellation and other
    /// failures propagate. Parsing temporarily owns a second bounded raw copy.
    /// This policy does not bound the provider's network buffering or certify MIME.
    /// </summary>
    public static Task<OwnedProviderContent> ParseAsync(
        ReadOnlyMemory<byte> rawMime, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (rawMime.Length > MaximumRawBytes)
            throw new InvalidDataException("The provider MIME payload exceeds the raw-byte limit.");
        return ParseOwnedAsync(rawMime.ToArray(), cancellationToken, includeCleaningEvidence: false);
    }

    public static Task<OwnedProviderContent> ParseWithCleaningEvidenceAsync(
        ReadOnlyMemory<byte> rawMime, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (rawMime.Length > MaximumRawBytes)
            throw new InvalidDataException("The provider MIME payload exceeds the raw-byte limit.");
        return ParseOwnedAsync(rawMime.ToArray(), cancellationToken, includeCleaningEvidence: true);
    }

    private static async Task<OwnedProviderContent> ParseOwnedAsync(byte[] raw, CancellationToken ct,
        bool includeCleaningEvidence)
    {
        OwnedMimeImportDocument? parsed = null;
        var transferredRaw = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            var hash = Convert.ToHexStringLower(SHA256.HashData(raw));
            try
            {
                parsed = await (includeCleaningEvidence
                    ? ByteMimeParser.ParseWithIngestionCleaningEvidenceAsync(raw, Limits, ct)
                    : ByteMimeParser.ParseAsync(raw, Limits, ct)).ConfigureAwait(false);
            }
            catch (InvalidDataException)
            {
                // The accepted original remains usable when a projection limit
                // or parser data failure prevents a complete display projection.
                // Never classify arbitrary exceptions or cancellation as success.
            }
            ct.ThrowIfCancellationRequested();

            if (parsed is { HasCompleteProjection: true })
            {
                var complete = new OwnedProviderContent(parsed, null, raw.LongLength, hash,
                    Array.Empty<ProviderContentDiagnosticCode>());
                parsed = null;
                return complete;
            }

            var codes = parsed is null
                ? new[] { ProviderContentDiagnosticCode.ProjectionUnavailable }
                : parsed.Diagnostics.Select(diagnostic => Map(diagnostic.Code)).Distinct().ToArray();
            // Drop every partial decoded attachment before returning RawRetained.
            parsed?.Dispose();
            parsed = null;
            ct.ThrowIfCancellationRequested();
            var retained = new OwnedProviderContent(null, raw, raw.LongLength, hash, Array.AsReadOnly(codes));
            transferredRaw = true;
            return retained;
        }
        finally
        {
            parsed?.Dispose();
            if (!transferredRaw) CryptographicOperations.ZeroMemory(raw);
        }
    }

    public ProviderContentProjectionStatus Status { get { ThrowIfDisposed(); return status; } }
    public long RawLength { get { ThrowIfDisposed(); return rawLength; } }
    public string RawSha256 { get { ThrowIfDisposed(); return rawSha256; } }
    public IReadOnlyList<ProviderContentDiagnosticCode> Diagnostics { get { ThrowIfDisposed(); return diagnostics; } }

    /// <summary>Null means projection unavailable, not an empty message or known absent Bcc.</summary>
    public MimeImportProjection? Projection { get { ThrowIfDisposed(); return completeDocument?.Projection; } }

    /// <summary>
    /// Available only with Complete status. RawRetained returns no actionable
    /// descriptors; an empty list in that state does not establish absence.
    /// </summary>
    public IReadOnlyList<MimeImportAttachment> Attachments
    {
        get { ThrowIfDisposed(); return completeDocument?.Attachments ?? Array.Empty<MimeImportAttachment>(); }
    }

    public Task CopyRawToAsync(Stream destination, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(destination);
        cancellationToken.ThrowIfCancellationRequested();
        return completeDocument is not null
            ? completeDocument.CopyRawToAsync(destination, cancellationToken)
            : destination.WriteAsync(retainedRaw!.AsMemory(), cancellationToken).AsTask();
    }

    public Task CopyAttachmentToAsync(int ordinal, Stream destination, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(destination);
        cancellationToken.ThrowIfCancellationRequested();
        if (completeDocument is null)
            throw new InvalidOperationException("Attachments are unavailable for an incomplete provider MIME projection.");
        return completeDocument.CopyAttachmentToAsync(ordinal, destination, cancellationToken);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        completeDocument?.Dispose();
        if (retainedRaw is not null) CryptographicOperations.ZeroMemory(retainedRaw);
    }

    private static ProviderContentDiagnosticCode Map(MimeImportDiagnosticCode code) => code switch
    {
        MimeImportDiagnosticCode.InvalidMessage => ProviderContentDiagnosticCode.InvalidMessage,
        MimeImportDiagnosticCode.MissingBody => ProviderContentDiagnosticCode.MissingBody,
        MimeImportDiagnosticCode.UnsupportedEntity => ProviderContentDiagnosticCode.UnsupportedEntity,
        MimeImportDiagnosticCode.DepthLimit => ProviderContentDiagnosticCode.DepthLimit,
        MimeImportDiagnosticCode.UnsupportedCharset => ProviderContentDiagnosticCode.UnsupportedCharset,
        MimeImportDiagnosticCode.InvalidText => ProviderContentDiagnosticCode.InvalidText,
        MimeImportDiagnosticCode.AttachmentUnavailable => ProviderContentDiagnosticCode.AttachmentUnavailable,
        MimeImportDiagnosticCode.MalformedStructure => ProviderContentDiagnosticCode.MalformedStructure,
        MimeImportDiagnosticCode.InvalidTransferEncoding => ProviderContentDiagnosticCode.InvalidTransferEncoding,
        MimeImportDiagnosticCode.ProjectionLimit => ProviderContentDiagnosticCode.ProjectionLimit,
        _ => ProviderContentDiagnosticCode.ProjectionUnavailable
    };

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(disposed, this);
}
