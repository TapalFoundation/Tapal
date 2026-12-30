using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Domain;

namespace Tapal.Data.Store;

/// <summary>
/// Versioned identity of the validated content-only publication request. Ticket
/// scope is bound separately by the immutable journal. This does not fingerprint
/// a live database row, prove MIME derivation, or grant publication authority.
/// Adding selectable state/labels or changing framing requires a new version.
/// </summary>
internal static class ProviderContentPayloadFingerprint
{
    internal const int Version = 1;
    internal const int ListEvidenceVersion = 2;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    internal static string ComputeImportanceEvidenceV1(
        ProviderContentPayloadSnapshot snapshot, string contentFingerprint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ct.ThrowIfCancellationRequested();
        var observed = snapshot.Payload.Projection?.ObservedImportance ?? MailImportance.Unknown;
        if (observed != MailImportance.Unknown && !MailImportancePolicy.IsKnown(observed))
            throw new InvalidDataException("Provider MIME Importance is unsupported.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("Tapal.ProviderContent.ImportanceEvidence"u8);
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, 1); hash.AppendData(number);
        var contentBytes = Convert.FromHexString(contentFingerprint);
        try { hash.AppendData(contentBytes); }
        finally { CryptographicOperations.ZeroMemory(contentBytes); }
        BinaryPrimitives.WriteInt32BigEndian(number, (int)observed); hash.AppendData(number);
        ct.ThrowIfCancellationRequested();
        var digest = hash.GetHashAndReset();
        try { return Convert.ToHexStringLower(digest); }
        finally { CryptographicOperations.ZeroMemory(digest); }
    }

    /// <summary>
    /// Additive v2 List-ID binding. The v1 content digest remains byte-for-byte
    /// stable for historical journal receipts; new plans retain both digests.
    /// The snapshot has already validated the narrow MIME List-ID grammar.
    /// </summary>
    internal static string ComputeListEvidenceV2(
        ProviderContentPayloadSnapshot snapshot, string contentFingerprint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ct.ThrowIfCancellationRequested();
        var evidence = snapshot.Payload.Projection?.MailingListEvidence ?? InboxMailingListEvidence.Unknown;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("Tapal.ProviderContent.ListEvidence"u8);
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, ListEvidenceVersion);
        hash.AppendData(number);
        var contentBytes = Convert.FromHexString(contentFingerprint);
        try { hash.AppendData(contentBytes); }
        finally { CryptographicOperations.ZeroMemory(contentBytes); }
        BinaryPrimitives.WriteInt32BigEndian(number, (int)evidence.Source);
        hash.AppendData(number);
        if (evidence.ObservedListId is { } observed)
        {
            var bytes = Utf8.GetBytes(observed);
            try
            {
                BinaryPrimitives.WriteInt32BigEndian(number, bytes.Length);
                hash.AppendData(number);
                hash.AppendData(bytes);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        else
        {
            BinaryPrimitives.WriteInt32BigEndian(number, -1);
            hash.AppendData(number);
        }
        ct.ThrowIfCancellationRequested();
        var digest = hash.GetHashAndReset();
        try { return Convert.ToHexStringLower(digest); }
        finally { CryptographicOperations.ZeroMemory(digest); }
    }

    // Additive exact optional-input framing. Original payload/List-ID/Importance
    // digest methods stay literal. The fixed buffer is separately owned/cleared;
    // no encoded full-header allocation or body-policy credit is used.
    internal static string ComputeCleaningProtectionEvidenceV1(
        ProviderContentPayloadSnapshot snapshot, string contentFingerprint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ct.ThrowIfCancellationRequested();
        var headers = snapshot.Payload.Projection?.CleaningProtectionHeaders;
        if (headers is not null && !headers.MatchesBoundedRaw(snapshot.Payload.RawSha256))
            throw new InvalidDataException("Cleaning header evidence is not bound to the copied raw content.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[4096];
        try
        {
            hash.AppendData("Tapal.ProviderContent.CleaningProtectionInputs"u8);
            Number(MimeCleaningProtectionEvidenceFormat.ProviderDigest); Text(contentFingerprint); Number(headers is null ? 0 : 1);
            if (headers is not null) { Text(headers.RawSha256); Text(headers.ListId); Text(headers.ListUnsubscribe); }
            var digest = hash.GetHashAndReset();
            try { return Convert.ToHexStringLower(digest); }
            finally { CryptographicOperations.ZeroMemory(digest); }
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
        void Number(int value)
        { BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(0,4),value); hash.AppendData(buffer.AsSpan(0,4)); }
        void Text(string value)
        {
            Number(Utf8.GetByteCount(value));
            var position = 0;
            while (position < value.Length)
            {
                ct.ThrowIfCancellationRequested();
                var count = Math.Min(1024, value.Length-position);
                if (position+count < value.Length && char.IsHighSurrogate(value[position+count-1])) count--;
                var written = Utf8.GetBytes(value.AsSpan(position,count),buffer);
                hash.AppendData(buffer.AsSpan(0,written)); position += count;
            }
        }
    }

    /// <summary>
    /// Reads only a private snapshot. The owner must remain alive and unchanged
    /// throughout this synchronous call. Diagnostic order is canonicalized;
    /// attachment/address order, text case, whitespace, null/empty values and
    /// header date's original UTC offset are significant.
    /// </summary>
    internal static string Compute(ProviderContentPayloadSnapshot snapshot, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ct.ThrowIfCancellationRequested();
        var value = snapshot.Payload;
        var scratch = new byte[4096];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            Text("Tapal.ProviderContent.Payload");
            Number(Version);
            Number((int)value.Status);
            Number(value.RawMime.Length);
            Text(value.RawSha256);

            var diagnostics = value.Diagnostics.Select(code => (int)code).Order().ToArray();
            Number(diagnostics.Length);
            foreach (var code in diagnostics) Number(code);

            var projection = value.Projection;
            Number(projection is null ? 0 : 1);
            if (projection is not null)
            {
                Text(projection.HeaderMessageId);
                Text(projection.From);
                Addresses(projection.To);
                Addresses(projection.Cc);
                Addresses(projection.Bcc);
                Text(projection.Subject);
                Number(projection.HeaderDate.HasValue ? 1 : 0);
                if (projection.HeaderDate is { } date)
                {
                    Long(date.Ticks);
                    Long(date.Offset.Ticks);
                }
                Text(projection.PlainTextBody);
                Text(projection.HtmlBody);
            }

            Number(value.Attachments.Count);
            foreach (var attachment in value.Attachments)
            {
                ct.ThrowIfCancellationRequested();
                Number(attachment.Ordinal);
                Text(attachment.FileName);
                Text(attachment.ContentType);
                Number(attachment.Content.Length);
                Text(attachment.Sha256);
                Text(attachment.MimeMetadata.ContentId);
                Text(attachment.MimeMetadata.Disposition);
            }
            ct.ThrowIfCancellationRequested();
            var digest = hash.GetHashAndReset();
            try { return Convert.ToHexStringLower(digest); }
            finally { CryptographicOperations.ZeroMemory(digest); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(scratch);
        }

        void Number(int number)
        {
            ct.ThrowIfCancellationRequested();
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, number);
            hash.AppendData(bytes);
        }

        void Long(long number)
        {
            ct.ThrowIfCancellationRequested();
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(bytes, number);
            hash.AppendData(bytes);
        }

        void Addresses(IReadOnlyList<string> addresses)
        {
            Number(addresses.Count);
            foreach (var address in addresses) Text(address);
        }

        void Text(string? text)
        {
            ct.ThrowIfCancellationRequested();
            if (text is null)
            {
                Number(-1);
                return;
            }
            Number(Utf8.GetByteCount(text));
            for (var offset = 0; offset < text.Length;)
            {
                ct.ThrowIfCancellationRequested();
                var characters = Math.Min(1024, text.Length - offset);
                // Snapshot validation admits scalar Unicode; retain a complete
                // surrogate pair in one UTF-8 chunk without normalization.
                if (offset + characters < text.Length && char.IsHighSurrogate(text[offset + characters - 1]))
                    characters--;
                var count = Utf8.GetBytes(text.AsSpan(offset, characters), scratch);
                hash.AppendData(scratch.AsSpan(0, count));
                offset += characters;
            }
        }
    }
}
