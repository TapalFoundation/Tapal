using System.Security.Cryptography;
using Tapal.Mime;

namespace Tapal.Import.AppleMail;

/// <summary>Offsets and hashes of the entire observed original EMLX byte stream.</summary>
public sealed record AppleEmlxContainerEvidence(
    int EnvelopeLength,
    long MimeOffset,
    long MimeLength,
    long TrailerOffset,
    long TrailerLength,
    long ContainerLength,
    string EnvelopeFingerprint,
    string MimeFingerprint,
    string TrailerFingerprint,
    string ContainerFingerprint);

/// <summary>
/// Owns the original MIME range until projection is attempted after the source
/// observation is committed. The evidence contains no source content.
/// </summary>
public sealed class OwnedAppleEmlxSource : IDisposable
{
    private byte[]? raw;

    internal OwnedAppleEmlxSource(byte[] rawMime, AppleEmlxContainerEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(rawMime);
        ArgumentNullException.ThrowIfNull(evidence);
        raw = rawMime;
        Evidence = evidence;
    }

    public AppleEmlxContainerEvidence Evidence { get; }

    /// <summary>Await projection before another parse or disposal; this owner is not thread-safe.</summary>
    public Task<OwnedMimeImportDocument> ParseMimeAsync(MimeImportLimits limits,
        CancellationToken cancellationToken) =>
        ParseMimeAsync(limits, cancellationToken, includeCleaningEvidence: false);

    /// <summary>Explicit ingestion opt-in; the same observed MIME range and parser remain owned until completion.</summary>
    public async Task<OwnedMimeImportDocument> ParseMimeAsync(MimeImportLimits limits,
        CancellationToken cancellationToken, bool includeCleaningEvidence)
    {
        var bytes = raw ?? throw new ObjectDisposedException(nameof(OwnedAppleEmlxSource));
        var document = await (includeCleaningEvidence
            ? ByteMimeParser.ParseWithIngestionCleaningEvidenceAsync(bytes, limits, cancellationToken)
            : ByteMimeParser.ParseAsync(bytes, limits, cancellationToken));
        if (string.Equals(document.RawFingerprint, Evidence.MimeFingerprint, StringComparison.Ordinal))
            return document;
        document.Dispose();
        throw new InvalidDataException("The parsed MIME bytes differ from the observed EMLX MIME range.");
    }

    public void Dispose()
    {
        var bytes = Interlocked.Exchange(ref raw, null);
        if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
    }
}

/// <summary>
/// Reads one admitted, borrowed EMLX stream to EOF. The decimal envelope, exact
/// MIME range and uninterpreted trailer each have separate byte evidence; the
/// whole-container hash also covers their exact concatenation. No source byte is
/// interpreted as MBOX framing or Apple Mail state/flags.
/// </summary>
internal static class AppleEmlxContainerReader
{
    internal const int MaximumEnvelopeBytes = 12; // ten digits plus CRLF
    private const int ChunkBytes = 32 * 1024;

    public static async Task<OwnedAppleEmlxSource> ReadAsync(Stream source, MimeImportLimits limits,
        int maximumTrailerBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(limits);
        if (limits.MaximumRawBytes <= 0 || limits.MaximumRawBytes > Array.MaxLength)
            throw new ArgumentOutOfRangeException(nameof(limits));
        if (!source.CanRead) throw new ArgumentException("The EMLX source must be readable.", nameof(source));
        if (maximumTrailerBytes is < 0 or > 64 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(maximumTrailerBytes));
        cancellationToken.ThrowIfCancellationRequested();

        var envelope = new byte[MaximumEnvelopeBytes];
        var one = new byte[1];
        var trailerChunk = new byte[ChunkBytes];
        byte[]? raw = null;
        using var containerHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var trailerHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            var digits = 0;
            var declared = 0;
            var envelopeLength = 0;
            var sawCr = false;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = await source.ReadAsync(one.AsMemory(), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (read == 0) throw new InvalidDataException("The EMLX length envelope is incomplete.");
                if (envelopeLength == envelope.Length)
                    throw new InvalidDataException("The EMLX length envelope exceeds its byte limit.");
                var next = one[0];
                envelope[envelopeLength++] = next;
                if (sawCr)
                {
                    if (next != (byte)'\n')
                        throw new InvalidDataException("The EMLX length-envelope CR must be followed by LF.");
                    break;
                }
                if (next == (byte)'\n')
                {
                    if (digits == 0) throw new InvalidDataException("The EMLX length envelope is empty.");
                    break;
                }
                if (next == (byte)'\r')
                {
                    if (digits == 0) throw new InvalidDataException("The EMLX length envelope is empty.");
                    sawCr = true;
                    continue;
                }
                if (next is < (byte)'0' or > (byte)'9')
                    throw new InvalidDataException("The EMLX length envelope contains a nondecimal byte.");
                if (digits == 10)
                    throw new InvalidDataException("The EMLX length envelope exceeds ten digits.");
                digits++;
                var digit = next - (byte)'0';
                if (declared > limits.MaximumRawBytes / 10 ||
                    (declared == limits.MaximumRawBytes / 10 && digit > limits.MaximumRawBytes % 10))
                    throw new InvalidDataException("The declared EMLX MIME bytes exceed the raw-byte limit.");
                declared = declared * 10 + digit;
            }

            containerHash.AppendData(envelope.AsSpan(0, envelopeLength));
            var envelopeFingerprint = Fingerprint("emlx-envelope-v1:sha256:",
                SHA256.HashData(envelope.AsSpan(0, envelopeLength)));
            raw = new byte[declared];
            try { await source.ReadExactlyAsync(raw.AsMemory(), cancellationToken); }
            catch (EndOfStreamException error)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidDataException("The EMLX MIME range is shorter than its declared length.", error);
            }
            cancellationToken.ThrowIfCancellationRequested();
            containerHash.AppendData(raw);
            var mimeFingerprint = "mime-bytes-v2:sha256:" + Convert.ToHexStringLower(SHA256.HashData(raw));
            long trailerLength = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var allowed = Math.Min(trailerChunk.Length, maximumTrailerBytes - (int)trailerLength + 1);
                var count = await source.ReadAsync(trailerChunk.AsMemory(0, allowed), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (count == 0) break;
                if (trailerLength + count > maximumTrailerBytes)
                    throw new InvalidDataException("The EMLX trailer exceeds its configured byte limit.");
                trailerHash.AppendData(trailerChunk.AsSpan(0, count));
                containerHash.AppendData(trailerChunk.AsSpan(0, count));
                trailerLength += count;
            }

            var trailerOffset = (long)envelopeLength + declared;
            var evidence = new AppleEmlxContainerEvidence(envelopeLength, envelopeLength,
                declared, trailerOffset, trailerLength, trailerOffset + trailerLength,
                envelopeFingerprint, mimeFingerprint,
                Fingerprint("emlx-trailer-v1:sha256:", trailerHash.GetHashAndReset()),
                Fingerprint("emlx-container-v1:sha256:", containerHash.GetHashAndReset()));
            var result = new OwnedAppleEmlxSource(raw, evidence);
            raw = null;
            return result;
        }
        finally
        {
            if (raw is not null) CryptographicOperations.ZeroMemory(raw);
            CryptographicOperations.ZeroMemory(envelope);
            CryptographicOperations.ZeroMemory(one);
            CryptographicOperations.ZeroMemory(trailerChunk);
        }
    }

    private static string Fingerprint(string prefix, byte[] hash) =>
        prefix + Convert.ToHexStringLower(hash);
}
