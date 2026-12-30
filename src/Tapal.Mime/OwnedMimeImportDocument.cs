using System.Security.Cryptography;
using Tapal.Core.Domain;

namespace Tapal.Mime;

/// <summary>
/// Owns original MIME and decoded attachment buffers for a single consumer.
/// Instances are not thread-safe: await each copy before another operation or
/// disposal. Copy destinations are borrowed and remain open. Disposal clears
/// owned byte buffers; immutable projection strings cannot be explicitly erased.
/// </summary>
public sealed class OwnedMimeImportDocument : IDisposable
{
    private readonly byte[] raw;
    private readonly byte[][] content;
    private readonly string rawFingerprint;
    private readonly MimeImportProjection projection;
    private readonly IReadOnlyList<MimeImportAttachment> attachments;
    private readonly IReadOnlyList<MimeImportDiagnostic> diagnostics;
    private readonly MimeBodySecurityObservation bodySecurityObservation;
    private bool disposed;

    /// <summary>
    /// Transfers buffer ownership only when construction succeeds. On failure,
    /// the caller remains responsible for clearing every supplied buffer.
    /// The caller must relinquish buffer access after a successful transfer.
    /// </summary>
    internal OwnedMimeImportDocument(
        byte[] raw,
        MimeImportProjection projection,
        IReadOnlyList<MimeImportAttachment> descriptors,
        List<byte[]> content,
        IReadOnlyList<MimeImportDiagnostic> diagnostics,
        MimeBodySecurityObservation bodySecurityObservation)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(projection);
        ArgumentNullException.ThrowIfNull(descriptors);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(projection.To);
        ArgumentNullException.ThrowIfNull(projection.Cc);
        ArgumentNullException.ThrowIfNull(projection.Bcc);
        if (!Enum.IsDefined(bodySecurityObservation))
            throw new ArgumentOutOfRangeException(nameof(bodySecurityObservation));

        var descriptorSnapshot = descriptors.ToArray();
        var contentSnapshot = content.ToArray();
        var diagnosticSnapshot = diagnostics.ToArray();
        if (descriptorSnapshot.Length != contentSnapshot.Length)
            throw new ArgumentException("Each attachment must have one content buffer.", nameof(content));
        for (var ordinal = 0; ordinal < descriptorSnapshot.Length; ordinal++)
        {
            var descriptor = descriptorSnapshot[ordinal];
            ArgumentNullException.ThrowIfNull(descriptor);
            ArgumentNullException.ThrowIfNull(contentSnapshot[ordinal]);
            if (descriptor.Ordinal != ordinal || descriptor.Length != contentSnapshot[ordinal].LongLength)
                throw new ArgumentException("Attachment ordinals and lengths must match their content buffers.", nameof(descriptors));
        }
        foreach (var diagnostic in diagnosticSnapshot)
            ArgumentNullException.ThrowIfNull(diagnostic);

        var projectionSnapshot = projection with
        {
            To = Array.AsReadOnly(projection.To.ToArray()),
            Cc = Array.AsReadOnly(projection.Cc.ToArray()),
            Bcc = Array.AsReadOnly(projection.Bcc.ToArray())
        };
        var attachmentSnapshot = Array.AsReadOnly(descriptorSnapshot);
        var readOnlyDiagnostics = Array.AsReadOnly(diagnosticSnapshot);
        var fingerprint = LocalImportFingerprint.ForMessageRawBytes(raw);

        this.raw = raw;
        this.content = contentSnapshot;
        this.projection = projectionSnapshot;
        attachments = attachmentSnapshot;
        this.diagnostics = readOnlyDiagnostics;
        this.bodySecurityObservation = bodySecurityObservation;
        rawFingerprint = fingerprint;
    }

    public long RawLength
    {
        get { ThrowIfDisposed(); return raw.LongLength; }
    }

    public string RawFingerprint
    {
        get { ThrowIfDisposed(); return rawFingerprint; }
    }

    public MimeImportProjection Projection
    {
        get { ThrowIfDisposed(); return projection; }
    }

    public IReadOnlyList<MimeImportAttachment> Attachments
    {
        get { ThrowIfDisposed(); return attachments; }
    }

    public IReadOnlyList<MimeImportDiagnostic> Diagnostics
    {
        get { ThrowIfDisposed(); return diagnostics; }
    }

    /// <summary>
    /// Parser observation of top-level MIME packaging. A declared encrypted
    /// container is not decrypted, authenticated, or a provider browser route.
    /// </summary>
    public MimeBodySecurityObservation BodySecurityObservation
    {
        get { ThrowIfDisposed(); return bodySecurityObservation; }
    }

    /// <summary>
    /// No known omission was reported by this projection. This is not a MIME
    /// conformance, signature, content-safety or import-ownership certification.
    /// </summary>
    public bool HasCompleteProjection
    {
        get { ThrowIfDisposed(); return diagnostics.Count == 0; }
    }

    /// <summary>Copies original bytes without decoding, normalization, or stream ownership transfer.</summary>
    public Task CopyRawToAsync(Stream destination, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(destination);
        cancellationToken.ThrowIfCancellationRequested();
        return destination.WriteAsync(raw.AsMemory(), cancellationToken).AsTask();
    }

    /// <summary>Copies the decoded bytes for a zero-based attachment ordinal.</summary>
    public Task CopyAttachmentToAsync(int ordinal, Stream destination, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(ordinal, content.Length);
        cancellationToken.ThrowIfCancellationRequested();
        return destination.WriteAsync(content[ordinal].AsMemory(), cancellationToken).AsTask();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CryptographicOperations.ZeroMemory(raw);
        foreach (var bytes in content)
            CryptographicOperations.ZeroMemory(bytes);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(disposed, this);
}
