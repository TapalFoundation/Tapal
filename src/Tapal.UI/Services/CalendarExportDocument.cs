using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Calendar;

namespace Tapal.App.Services;

public enum CalendarExportDocumentKind
{
    Publish,
    Reply
}

/// <summary>
/// Owns one complete, bounded iCalendar copy while a user selects a destination.
/// The source event is never reread after this document has been created.
/// </summary>
public sealed class CalendarExportDocument : IDisposable
{
    private readonly object lifetimeGate = new();
    private byte[]? content;
    private int activeOperations;
    private bool disposed;

    private CalendarExportDocument(byte[] content, string suggestedFileName,
        CalendarExportDocumentKind kind, string sourceOperationId)
    {
        this.content = content;
        SuggestedFileName = suggestedFileName;
        Kind = kind;
        SourceOperationId = sourceOperationId;
    }

    public string SuggestedFileName { get; }
    public CalendarExportDocumentKind Kind { get; }
    public string SourceOperationId { get; }

    public static CalendarExportDocument Create(string ics, string suggestedFileName,
        CalendarExportDocumentKind kind, string sourceOperationId)
    {
        ArgumentNullException.ThrowIfNull(ics);
        var maximumUtf8Bytes = kind switch
        {
            CalendarExportDocumentKind.Publish => IcsCalendarService.MaximumPublishUtf8Bytes,
            CalendarExportDocumentKind.Reply => IcsCalendarService.MaximumReplyUtf8Bytes,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        // Valid UTF-8 cannot use fewer bytes than the source UTF-16 code units.
        // Reject an oversized source before scanning it for an exact byte count.
        if (ics.Length > maximumUtf8Bytes)
            throw new InvalidDataException("The complete calendar export exceeds its size limit.");
        if (sourceOperationId is null || !Guid.TryParseExact(sourceOperationId, "N", out _))
            throw new ArgumentException("An opaque export operation is required.", nameof(sourceOperationId));
        if (string.IsNullOrWhiteSpace(suggestedFileName) || suggestedFileName.Length > 100 ||
            !suggestedFileName.EndsWith(".ics", StringComparison.OrdinalIgnoreCase) ||
            suggestedFileName.IndexOfAny(['/', '\\', ':', '\0']) >= 0)
            throw new ArgumentException("A safe iCalendar filename is required.", nameof(suggestedFileName));
        var stem = suggestedFileName.AsSpan(0, suggestedFileName.Length - 4);
        if (stem.IsEmpty)
            throw new ArgumentException("A safe iCalendar filename is required.", nameof(suggestedFileName));
        var hasVisibleStem = false;
        foreach (var character in stem)
        {
            if (char.IsLetterOrDigit(character) || character == '-') hasVisibleStem = true;
            else if (character is not ('_' or ' '))
                throw new ArgumentException("A safe iCalendar filename is required.", nameof(suggestedFileName));
        }
        if (!hasVisibleStem)
            throw new ArgumentException("A safe iCalendar filename is required.", nameof(suggestedFileName));

        var utf8 = new UTF8Encoding(false, true);
        var length = utf8.GetByteCount(ics);
        if (length > maximumUtf8Bytes)
            throw new InvalidDataException("The complete calendar export exceeds its size limit.");
        var bytes = new byte[length];
        try
        {
            utf8.GetBytes(ics.AsSpan(), bytes.AsSpan());
            return new CalendarExportDocument(bytes, suggestedFileName, kind, sourceOperationId);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw;
        }
    }

    public async Task WriteAsync(Stream destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("A writable destination is required.", nameof(destination));
        var bytes = AcquireContent();
        try
        {
            await destination.WriteAsync(bytes.AsMemory(), cancellationToken);
        }
        finally { ReleaseContent(); }
    }

    public async Task<bool> MatchesAsync(Stream source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead) throw new ArgumentException("A readable destination is required.", nameof(source));
        var buffer = new byte[32 * 1024];
        var bytes = AcquireContent();
        try
        {
            var offset = 0;
            while (offset < bytes.Length)
            {
                var requested = Math.Min(buffer.Length, bytes.Length - offset);
                var count = await source.ReadAsync(buffer.AsMemory(0, requested), cancellationToken);
                if (count == 0 || !buffer.AsSpan(0, count).SequenceEqual(bytes.AsSpan(offset, count)))
                    return false;
                offset += count;
            }
            return await source.ReadAsync(buffer.AsMemory(0, 1), cancellationToken) == 0;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            ReleaseContent();
        }
    }

    private byte[] AcquireContent()
    {
        lock (lifetimeGate)
        {
            if (disposed) throw new ObjectDisposedException(nameof(CalendarExportDocument));
            activeOperations++;
            return content!;
        }
    }

    private void ReleaseContent()
    {
        byte[]? toClear = null;
        lock (lifetimeGate)
        {
            activeOperations--;
            if (disposed && activeOperations == 0)
            {
                toClear = content;
                content = null;
            }
        }
        if (toClear is not null) CryptographicOperations.ZeroMemory(toClear);
    }

    public void Dispose()
    {
        byte[]? toClear = null;
        lock (lifetimeGate)
        {
            if (disposed) return;
            disposed = true;
            if (activeOperations == 0)
            {
                toClear = content;
                content = null;
            }
        }
        if (toClear is not null) CryptographicOperations.ZeroMemory(toClear);
    }
}
