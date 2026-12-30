using System.Text;
using System.Security.Cryptography;
using Tapal.Core.Domain;
using Tapal.Core.Mime;
using Tapal.Mime;
using Tapal.Platform;

namespace Tapal.Import.AppleMail;

public sealed class AppleEmlxParser
{
    /// <summary>
    /// Reads and fingerprints the complete original EMLX container through the
    /// same admitted handle. The caller owns the returned bounded MIME-range
    /// buffer and must dispose it after durable observation and projection.
    /// Trailer bytes are recorded as opaque evidence, never message flags.
    /// </summary>
    public async Task<OwnedAppleEmlxSource> ParseWithContainerEvidenceAsync(
        string path,
        MimeImportLimits limits,
        int maximumTrailerBytes,
        SourceDirectoryLinkPolicy directoryLinks,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(limits);
        if (limits.MaximumRawBytes <= 0 || limits.MaximumRawBytes > Array.MaxLength)
            throw new ArgumentOutOfRangeException(nameof(limits));
        if (maximumTrailerBytes is < 0 or > 64 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(maximumTrailerBytes));
        OwnedAppleEmlxSource? parsed = null;
        try
        {
            var maximumContainerBytes = (long)limits.MaximumRawBytes +
                AppleEmlxContainerReader.MaximumEnvelopeBytes + maximumTrailerBytes;
            await using (var source = RegularFileSource.OpenRead(path, maximumContainerBytes,
                cancellationToken, directoryLinks))
            {
                parsed = await AppleEmlxContainerReader.ReadAsync(source, limits,
                    maximumTrailerBytes, cancellationToken);
            }
            return parsed;
        }
        catch
        {
            parsed?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Owns the source stream until bounded EMLX extraction/parsing completes.
    /// The caller owns and must dispose the returned original-byte document.
    /// Trailing EMLX metadata is not treated as MIME or used to change message flags.
    /// </summary>
    public Task<OwnedMimeImportDocument> ParseBytesAsync(
        string path,
        MimeImportLimits limits,
        CancellationToken cancellationToken) =>
        ParseBytesAsync(path, limits, SourceDirectoryLinkPolicy.Follow, cancellationToken);

    public async Task<OwnedMimeImportDocument> ParseBytesAsync(
        string path,
        MimeImportLimits limits,
        SourceDirectoryLinkPolicy directoryLinks,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(limits);
        OwnedMimeImportDocument? document = null;
        try
        {
            // The EMLX MIME payload is bounded by its declared length below.
            // Trailing container metadata is not read or charged as MIME bytes.
            await using (var source = RegularFileSource.OpenRead(path, maximumLength: null, cancellationToken, directoryLinks))
            {
                document = await BoundedMimeInput.ReadEmlxAsync(source, limits, cancellationToken);
            }
            return document;
        }
        catch
        {
            // A source-disposal failure must not strand a completed document
            // before its ownership can be returned to the caller.
            document?.Dispose();
            throw;
        }
    }

    /// <summary>Legacy text compatibility projection; production import uses ParseBytesAsync.</summary>
    public async Task<AppleMailParsedMessage> ParseAsync(
        string path,
        string accountId,
        string folderId,
        CancellationToken cancellationToken)
    {
        var bytes = await ReadBoundedLegacyContainerAsync(path, cancellationToken);
        string rawMime;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var payload = AppleEmlxPayload.Extract(bytes);
            if (payload.Length > MimeImportLimits.LocalFileDefault.MaximumRawBytes)
                throw new InvalidDataException("The EMLX MIME payload exceeds the local import byte limit.");
            rawMime = DecodeMessageBytes(payload.Span);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
        var fallbackId = $"raw-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeRaw(rawMime)))).ToLowerInvariant()}";
        var parsed = SimpleMimeParser.Parse(rawMime, fallbackId);
        var providerMessageId = string.Equals(parsed.MessageId, fallbackId, StringComparison.Ordinal)
            ? null
            : parsed.MessageId;
        var storageMessageId = NamespacedMessageId(accountId, parsed.MessageId);
        var preview = FirstLine(parsed.PlainTextBody);
        var summary = new MailMessageSummary(
            Id: storageMessageId,
            AccountId: accountId,
            FolderId: folderId,
            From: parsed.From,
            To: parsed.To,
            Cc: parsed.Cc,
            Subject: parsed.Subject,
            BodyPreview: preview,
            Date: parsed.Date,
            IsRead: true,
            IsFlagged: false,
            HasAttachments: parsed.Attachments.Count > 0,
            ThreadId: providerMessageId,
            ProviderMessageId: providerMessageId);

        return new AppleMailParsedMessage(
            new MailMessage(
                summary,
                parsed.PlainTextBody,
                parsed.HtmlBody,
                [new MimePart("message/rfc822", null, rawMime.Length, $"apple-mail/{summary.Id}.eml")],
                [],
                IsBodyTruncated: false),
            rawMime,
            path,
            parsed.Attachments);
    }

    private static async Task<byte[]> ReadBoundedLegacyContainerAsync(string path,
        CancellationToken cancellationToken)
    {
        var maximum = (long)MimeImportLimits.LocalFileDefault.MaximumRawBytes +
            AppleEmlxContainerReader.MaximumEnvelopeBytes + 64 * 1024 * 1024;
        byte[]? bytes = null;
        try
        {
            await using (var source = RegularFileSource.OpenRead(path, maximum, cancellationToken))
            {
                var observedLength = source.Length;
                if (observedLength < 0 || observedLength > maximum)
                    throw new InvalidDataException("The EMLX container exceeds the local import byte limit.");
                bytes = new byte[checked((int)observedLength)];
                await source.ReadExactlyAsync(bytes.AsMemory(), cancellationToken);
                var probe = new byte[1];
                try
                {
                    if (await source.ReadAsync(probe.AsMemory(), cancellationToken) != 0)
                        throw new InvalidDataException("The EMLX container grew beyond its admitted length.");
                }
                finally { CryptographicOperations.ZeroMemory(probe); }
                cancellationToken.ThrowIfCancellationRequested();
            }
            cancellationToken.ThrowIfCancellationRequested();
            var result = bytes ?? throw new InvalidDataException("The EMLX container was not read.");
            bytes = null;
            return result;
        }
        finally
        {
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static string DecodeMessageBytes(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return Encoding.UTF8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    private static string NamespacedMessageId(string accountId, string sourceIdentity)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{accountId}\u001f{sourceIdentity}"));
        return $"apple-import-{Convert.ToHexString(bytes)[..24].ToLowerInvariant()}";
    }

    private static string NormalizeRaw(string raw) =>
        raw.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .TrimEnd('\n');

    private static string FirstLine(string value) =>
        value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
}
