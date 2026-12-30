namespace Tapal.Mime;

/// <summary>
/// Owns both the source wire record and its interpreted MIME document. The MIME
/// fingerprint describes decoded bytes under Policy; it is not a certificate of
/// pre-container bytes. Single consumer: await copies/store operations before
/// disposal. A source path or wire fingerprint alone is not an archived copy.
/// </summary>
public sealed class OwnedMboxImportDocument : IDisposable
{
    private readonly IDisposable record;
    private readonly Func<Stream, CancellationToken, Task> copyWire;
    private readonly OwnedMimeImportDocument mime;
    private bool disposed;

    internal OwnedMboxImportDocument(IDisposable record, Func<Stream, CancellationToken, Task> copyWire,
        OwnedMimeImportDocument mime, MboxImportPolicy policy, long sourceOffset, int encodedLength,
        string wireFingerprint, bool endedAtEof, IReadOnlyList<MboxImportWarning> warnings)
    {
        this.record = record;
        this.copyWire = copyWire;
        this.mime = mime;
        Policy = policy;
        SourceOffset = sourceOffset;
        EncodedLength = encodedLength;
        WireFingerprint = wireFingerprint;
        EndedAtEndOfFile = endedAtEof;
        Warnings = warnings;
    }

    public MboxImportPolicy Policy { get; }
    public long SourceOffset { get; }
    public int EncodedLength { get; }
    public string WireFingerprint { get; }
    public bool EndedAtEndOfFile { get; }
    public IReadOnlyList<MboxImportWarning> Warnings { get; }
    public OwnedMimeImportDocument MimeDocument
    {
        get { ObjectDisposedException.ThrowIf(disposed, this); return mime; }
    }

    public Task CopyOriginalRecordToAsync(Stream destination, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return copyWire(destination, cancellationToken);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { mime.Dispose(); }
        finally { record.Dispose(); }
    }
}
