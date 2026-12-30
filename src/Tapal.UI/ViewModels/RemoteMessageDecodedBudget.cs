using Avalonia.Media.Imaging;

namespace Tapal.App.ViewModels;

/// <summary>
/// Reserves logical BGRA pixels for decoded remote images owned by one mail view model.
/// An accepted candidate owns both its bitmap and logical-pixel charge until
/// bitmap disposal completes. Codec-private and framebuffer allocations are separate.
/// </summary>
internal sealed class RemoteMessageDecodedBudget
{
    internal const long MaximumRetainedLogicalBytes = 32L * 1024 * 1024;
    private const long MaximumSingleImageLogicalBytes = 8L * 1024 * 1024;

    private readonly object gate = new();
    private long reservedLogicalBytes;

    internal bool TryReserve(Bitmap candidate, out Candidate? custody)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        custody = null;
        var dimensions = candidate.PixelSize;
        if (dimensions.Width is <= 0 or > 2_048 ||
            dimensions.Height is <= 0 or > 2_048) return false;
        var logicalBytes = (long)dimensions.Width * dimensions.Height * 4;
        if (logicalBytes <= 0 || logicalBytes > MaximumSingleImageLogicalBytes)
            return false;

        lock (gate)
        {
            if (reservedLogicalBytes > MaximumRetainedLogicalBytes - logicalBytes)
                return false;
            var next = new Candidate(this, candidate, logicalBytes);
            reservedLogicalBytes += logicalBytes;
            custody = next;
            return true;
        }
    }

    private void Release(long logicalBytes)
    {
        lock (gate)
        {
            // Every reservation has one idempotent owner. A failed bitmap
            // disposal deliberately keeps that owner's reservation retained.
            reservedLogicalBytes = reservedLogicalBytes >= logicalBytes
                ? reservedLogicalBytes - logicalBytes
                : MaximumRetainedLogicalBytes;
        }
    }

    internal sealed class Candidate : IDisposable
    {
        private RemoteMessageDecodedBudget? owner;
        private readonly long logicalBytes;
        private readonly RemoteMessageDecodedBudget origin;

        internal Candidate(RemoteMessageDecodedBudget owner, Bitmap bitmap,
            long logicalBytes)
        {
            this.owner = owner;
            origin = owner;
            Bitmap = bitmap;
            this.logicalBytes = logicalBytes;
        }

        internal Bitmap Bitmap { get; }

        internal bool IsOwnedBy(RemoteMessageDecodedBudget expected) =>
            ReferenceEquals(origin, expected) && Volatile.Read(ref owner) is not null;

        public void Dispose()
        {
            var current = Interlocked.Exchange(ref owner, null);
            if (current is null) return;
            // Dispose once before releasing capacity. If native disposal fails,
            // retaining the charge is conservative even though retry is unsafe.
            Bitmap.Dispose();
            current.Release(logicalBytes);
        }
    }
}
