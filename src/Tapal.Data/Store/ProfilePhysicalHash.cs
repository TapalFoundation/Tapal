using System.Security.Cryptography;

namespace Tapal.Data.Store;

// The ordinary framework route stays intact. Selected stream hashing retains its
// actual native helper before creation and its retirement before lower locks.
internal static class ProfilePhysicalHash
{
    internal static async Task<byte[]> HashDataAsync(Stream stream, CancellationToken cancellationToken,
        ProfilePhysicalResourceLoan? loan)
    {
        if (loan is null) return await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        using var hash = ProfilePhysicalResourceScope<IncrementalHash>.Create(
            () => IncrementalHash.CreateHash(HashAlgorithmName.SHA256), loan);
        try
        {
            using var bufferOwner = ProfilePhysicalResourceScope<HashReadBuffer>.Create(
                static () => new HashReadBuffer(), loan);
            try
            {
                // The exact private loan already owns this object before allocation.
                bufferOwner.Value.Allocate(81920);
                var buffer = bufferOwner.Value.Bytes;
                int read;
                while ((read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) != 0)
                    hash.Value.AppendData(buffer, 0, read);
                return hash.Value.GetHashAndReset();
            }
            catch (Exception bodyFailure) { bufferOwner.RecordBodyFailure(bodyFailure); throw; }
        }
        catch (Exception bodyFailure) { hash.RecordBodyFailure(bodyFailure); throw; }
    }

    private sealed class HashReadBuffer : IDisposable
    {
        private byte[]? bytes;
        internal byte[] Bytes => bytes ?? throw new InvalidOperationException("The physical hash buffer is not allocated.");

        internal void Allocate(int length)
        {
            if (bytes is not null) throw new InvalidOperationException("The physical hash buffer is already allocated.");
            bytes = new byte[length];
        }

        public void Dispose()
        {
            if (bytes is not { } actual) return;
            // The actual scope/loan caches this retirement. Keep its real array
            // on failed zero so an uncertain cleanup cannot release the owner.
            CryptographicOperations.ZeroMemory(actual);
            bytes = null;
        }
    }
}
