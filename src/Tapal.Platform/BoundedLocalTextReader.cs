using System.Security.Cryptography;
using System.Text;

namespace Tapal.Platform;

/// <summary>Byte and UTF-16 text limits for one admitted local source.</summary>
public sealed record LocalSourceTextLimits(
    int MaximumBytes, int MaximumCharacters, int MaximumLineCharacters, int MaximumLines)
{
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumBytes);
        // One extra byte detects growth beyond the admitted initial length.
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(MaximumBytes, Array.MaxLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumCharacters);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumCharacters, Array.MaxLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumLineCharacters);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumLineCharacters, MaximumCharacters);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumLines);
    }
}

public enum LocalSourceTextLimitReason { Bytes, Characters, LineCharacters, Lines }

public sealed class LocalSourceTextLimitException(LocalSourceTextLimitReason reason)
    : IOException($"The local text source exceeds its {reason} limit.")
{
    public LocalSourceTextLimitReason Reason { get; } = reason;
}

/// <summary>
/// Owns a path-admitted regular-file handle, or borrows a caller's readable stream.
/// Reads a bounded byte snapshot and then decodes with StreamReader's legacy
/// UTF-8/BOM-aware replacement behavior.
/// This is not a claim that another process could not change the source mid-read.
/// Returned managed strings cannot be explicitly cleared by this reader.
/// </summary>
public static class BoundedLocalTextReader
{
    public static Task<string> ReadAsync(string path, LocalSourceTextLimits limits,
        SourceDirectoryLinkPolicy directoryLinks, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        if (!Enum.IsDefined(directoryLinks)) throw new ArgumentOutOfRangeException(nameof(directoryLinks));
        cancellationToken.ThrowIfCancellationRequested();
        return ReadPathCoreAsync(path, limits with { }, directoryLinks, strictUtf8: false, cancellationToken);
    }

    /// <summary>
    /// Reads a granted readable stream without seeking or inspecting its length.
    /// The caller retains ownership and must dispose the stream, including after
    /// cancellation or failure. This overload does not perform path admission.
    /// </summary>
    public static Task<string> ReadAsync(Stream source, LocalSourceTextLimits limits,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        if (!source.CanRead) throw new ArgumentException("A readable stream is required.", nameof(source));
        return ReadStreamCoreAsync(source, limits with { }, strictUtf8: false,
            admittedLength: null, cancellationToken);
    }

    /// <summary>
    /// Reads strict UTF-8 without replacement or automatic UTF-16/32 detection.
    /// A UTF-8 BOM remains a leading U+FEFF for the format parser to handle.
    /// </summary>
    public static Task<string> ReadUtf8Async(string path, LocalSourceTextLimits limits,
        SourceDirectoryLinkPolicy directoryLinks, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        if (!Enum.IsDefined(directoryLinks)) throw new ArgumentOutOfRangeException(nameof(directoryLinks));
        cancellationToken.ThrowIfCancellationRequested();
        return ReadPathCoreAsync(path, limits with { }, directoryLinks, strictUtf8: true, cancellationToken);
    }

    private static async Task<string> ReadPathCoreAsync(string path, LocalSourceTextLimits limits,
        SourceDirectoryLinkPolicy directoryLinks, bool strictUtf8, CancellationToken cancellationToken)
    {
        var source = RegularFileSource.OpenRead(path, limits.MaximumBytes, cancellationToken, directoryLinks);
        var primaryFailure = false;
        try
        {
            return await ReadStreamCoreAsync(source, limits, strictUtf8, source.Length, cancellationToken);
        }
        catch { primaryFailure = true; throw; }
        finally
        {
            try { await source.DisposeAsync(); }
            catch (Exception) when (primaryFailure) { }
        }
    }

    private static async Task<string> ReadStreamCoreAsync(Stream source, LocalSourceTextLimits limits,
        bool strictUtf8, long? admittedLength, CancellationToken cancellationToken)
    {
        byte[]? bytes = null;
        char[]? characters = null;
        try
        {
            var maximumObservedBytes = checked(limits.MaximumBytes + 1);
            // Admit only a small initial buffer. A custom large limit must not
            // allocate gigabytes merely to read an empty or short source.
            var initialCapacity = admittedLength is { } lengthHint
                ? (int)Math.Min(maximumObservedBytes,
                    Math.Max(4096L, Math.Min(lengthHint + 1, 32 * 1024L)))
                : (int)Math.Min(maximumObservedBytes, 32 * 1024L);
            bytes = new byte[initialCapacity];
            var length = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (length == bytes.Length)
                {
                    // Retain one byte beyond the requested ceiling to detect
                    // growth after native source-length admission.
                    var nextCapacity = (int)Math.Min((long)maximumObservedBytes,
                        Math.Max((long)bytes.Length + 1, (long)bytes.Length * 2));
                    var grown = new byte[nextCapacity];
                    bytes.AsSpan(0, length).CopyTo(grown);
                    CryptographicOperations.ZeroMemory(bytes);
                    bytes = grown;
                }
                var read = await source.ReadAsync(bytes.AsMemory(length, Math.Min(32 * 1024, bytes.Length - length)), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (read == 0) break;
                length += read;
                if (length > limits.MaximumBytes)
                    throw new LocalSourceTextLimitException(LocalSourceTextLimitReason.Bytes);
            }

            using var snapshot = new MemoryStream(bytes, 0, length, writable: false);
            using var reader = new StreamReader(snapshot, strictUtf8 ? new UTF8Encoding(false, true) : Encoding.UTF8,
                detectEncodingFromByteOrderMarks: !strictUtf8, bufferSize: 4096, leaveOpen: true);
            characters = new char[4096];
            var text = new StringBuilder(Math.Min(length, 4096));
            var lineCharacters = 0;
            var lines = 0;
            var atLineStart = true;
            var previousCr = false;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = await reader.ReadAsync(characters.AsMemory(), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (count == 0) break;
                if (count > limits.MaximumCharacters - text.Length)
                    throw new LocalSourceTextLimitException(LocalSourceTextLimitReason.Characters);
                for (var index = 0; index < count; index++)
                {
                    if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var value = characters[index];
                    if (previousCr && value == '\n') { previousCr = false; continue; }
                    previousCr = false;
                    if (atLineStart)
                    {
                        if (lines == limits.MaximumLines)
                            throw new LocalSourceTextLimitException(LocalSourceTextLimitReason.Lines);
                        lines++;
                        atLineStart = false;
                    }
                    if (value is '\r' or '\n')
                    {
                        lineCharacters = 0;
                        atLineStart = true;
                        previousCr = value == '\r';
                    }
                    else
                    {
                        if (lineCharacters == limits.MaximumLineCharacters)
                            throw new LocalSourceTextLimitException(LocalSourceTextLimitReason.LineCharacters);
                        lineCharacters++;
                    }
                }
                text.Append(characters, 0, count);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return text.ToString();
        }
        finally
        {
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            if (characters is not null) Array.Clear(characters);
        }
    }
}
