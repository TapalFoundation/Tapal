using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store;

/// <summary>
/// Pure request-metadata capture only: no file/key/SQL/stream operations and no
/// ownership admission. Not selected by current generic SaveRawMime/Attachment.
/// </summary>
internal static class GenericBlobPublicationCapture
{
    internal const int RequestVersion = 1;
    internal const int MaximumTextCharacters = 4096;
    internal const long MaximumStreamBytes = 256L * 1024 * 1024;
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    internal sealed record Captured(GenericBlobPublicationRequest Request,
        GenericBlobPublicationIdentity Identity);

    internal static Captured Capture(GenericBlobPublicationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        Identity(request.OperationId); Identity(request.AccountId); Identity(request.MessageId);
        if (!Enum.IsDefined(request.Kind) || request.MaximumPlaintextBytes is < 0 or > MaximumStreamBytes ||
            request.TargetWitnessSha256 is null || request.TargetWitnessSha256.Length != 64 ||
            request.TargetWitnessSha256.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw Invalid();
        if (request.Kind == GenericBlobPublicationKind.RawMime)
        {
            if (request.FileName is not null || request.ContentType is not null) throw Invalid();
        }
        else
        {
            Text(request.FileName); Text(request.ContentType);
            if (string.IsNullOrWhiteSpace(request.ContentType)) throw Invalid();
        }

        // Records/strings/scalars are immutable. Copy the record to make the
        // request snapshot explicit; no borrowed list, buffer or stream escapes.
        var copy = request with { };
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Add("Tapal.GenericBlobPublication.Request.v1");
        Add(copy.OperationId); Add(copy.AccountId); Add(copy.MessageId);
        Add(copy.Kind.ToString()); Add(copy.TargetWitnessSha256);
        Span<byte> maximum = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(maximum, copy.MaximumPlaintextBytes);
        hash.AppendData(maximum);
        Add(copy.FileName); Add(copy.ContentType);
        cancellationToken.ThrowIfCancellationRequested();
        var digest = Convert.ToHexStringLower(hash.GetHashAndReset());
        return new(copy, new(copy.AccountId, copy.OperationId, copy.MessageId,
            copy.Kind, RequestVersion, digest));

        void Identity(string? value)
        {
            Text(value);
            if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl)) throw Invalid();
        }
        void Text(string? value)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (value is null || value.Length > MaximumTextCharacters) throw Invalid();
            try { _ = StrictUtf8.GetByteCount(value); }
            catch (EncoderFallbackException) { throw Invalid(); }
        }
        void Add(string? value)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Span<byte> length = stackalloc byte[4];
            if (value is null)
            {
                BinaryPrimitives.WriteInt32LittleEndian(length, -1);
                hash.AppendData(length);
                return;
            }
            var bytes = StrictUtf8.GetBytes(value);
            try
            {
                BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
                hash.AppendData(length); hash.AppendData(bytes);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
    }

    private static InvalidDataException Invalid() =>
        new("The generic blob publication request is unsupported or exceeds its metadata limits.");
}
