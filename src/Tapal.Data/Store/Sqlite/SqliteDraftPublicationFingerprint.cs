using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private const int DraftPublicationFingerprintVersion = 1;
    private sealed record DraftPublicationFingerprint(int Version, string Sha256, int SerializedPayloadBytes);

    /// <summary>
    /// Exact version-1 request identity over the private captured operation and
    /// destination. Original JSON spelling, nulls, timestamp offsets and all queue
    /// fields defined by v1 are significant. CreationIdentity is deliberately
    /// bound by the separate v2 journal digest; historical v1 hashes are unchanged.
    /// This hash is not proof of commit or publication authority.
    /// The single consumer keeps the captured owner alive throughout this call.
    /// </summary>
    private static DraftPublicationFingerprint ComputeDraftPublicationFingerprint(
        OwnedDraftPayload captured, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(captured);
        ct.ThrowIfCancellationRequested();
        var operation = captured.Operation;
        var utf8 = new UTF8Encoding(false, true);
        var scratch = new byte[4096];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            Text("Tapal.DraftPublication.Request");
            Number(DraftPublicationFingerprintVersion);
            Text(operation.Id);
            Number((int)operation.Kind);
            Text(operation.AccountId);
            Text(operation.MessageId);
            Instant(operation.CreatedAt);
            var payloadBytes = Text(operation.SerializedPayload);
            Number(operation.AttemptCount);
            Instant(operation.LastAttemptAt);
            Text(operation.LastError);
            Instant(operation.AvailableAt);
            Instant(operation.ReplayLeaseExpiresAt);
            Number(operation.RequiresReview ? 1 : 0);
            Number(operation.HasConflict ? 1 : 0);
            Number(operation.IsPaused ? 1 : 0);
            Number(operation.IsAwaitingUndoWindow ? 1 : 0);
            Text(operation.UndoPresentationGeneration);
            Text(operation.QueueStatus);
            Text(captured.FolderId);
            ct.ThrowIfCancellationRequested();
            var digest = hash.GetHashAndReset();
            try { return new(DraftPublicationFingerprintVersion, Convert.ToHexStringLower(digest), payloadBytes); }
            finally { CryptographicOperations.ZeroMemory(digest); }
        }
        finally { CryptographicOperations.ZeroMemory(scratch); }

        void Number(int value)
        {
            ct.ThrowIfCancellationRequested();
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            hash.AppendData(bytes);
        }

        void Long(long value)
        {
            ct.ThrowIfCancellationRequested();
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(bytes, value);
            hash.AppendData(bytes);
        }

        void Instant(DateTimeOffset? value)
        {
            Number(value.HasValue ? 1 : 0);
            if (value is not { } instant) return;
            Long(instant.Ticks);
            Long(instant.Offset.Ticks);
        }

        int Text(string? value)
        {
            ct.ThrowIfCancellationRequested();
            if (value is null) { Number(-1); return -1; }
            // Two bounded passes avoid either a whole-JSON byte allocation or a
            // long uncancellable encoding scan merely to prefix its byte count.
            var byteCount = 0;
            for (var offset = 0; offset < value.Length;)
            {
                ct.ThrowIfCancellationRequested();
                var characters = ChunkLength(value, offset);
                byteCount = checked(byteCount + utf8.GetByteCount(value.AsSpan(offset, characters)));
                offset += characters;
            }
            Number(byteCount);
            for (var offset = 0; offset < value.Length;)
            {
                ct.ThrowIfCancellationRequested();
                var characters = ChunkLength(value, offset);
                var count = utf8.GetBytes(value.AsSpan(offset, characters), scratch);
                hash.AppendData(scratch.AsSpan(0, count));
                offset += characters;
            }
            return byteCount;
        }

        static int ChunkLength(string value, int offset)
        {
            var count = Math.Min(1024, value.Length - offset);
            if (offset + count < value.Length && char.IsHighSurrogate(value[offset + count - 1])) count--;
            return count;
        }
    }
}
