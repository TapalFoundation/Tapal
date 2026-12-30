// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace Tapal.Core.Mail;

public sealed class OutboundAttachmentMemoryLease : IDisposable
{
    private readonly OutboundAttachmentCustodyPool pool;
    private readonly int reservedBytes;
    private int disposed;

    internal OutboundAttachmentMemoryLease(
        OutboundAttachmentCustodyPool pool,
        ImmutableArray<byte> immutablePayload,
        string mediaType,
        string fileName)
    {
        this.pool = pool;
        ImmutablePayload = immutablePayload;
        MediaType = mediaType;
        FileName = fileName;
        reservedBytes = immutablePayload.Length;
    }

    public ImmutableArray<byte> ImmutablePayload { get; }
    public string MediaType { get; }
    public string FileName { get; }
    public int Length => ImmutablePayload.Length;
    public bool IsReleased => Volatile.Read(ref disposed) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            pool.ReleaseReserved(reservedBytes);
        }
    }
}

/// <summary>
/// Captures immutable caller-isolated outbound attachment snapshots under an explicit
/// aggregate process memory ceiling so concurrent caller mutation cannot alter MIME payloads.
/// </summary>
public sealed class OutboundAttachmentCustodyPool
{
    public const long DefaultAggregateBudgetBytes = 128L * 1024 * 1024;
    public const int DefaultMaxSinglePayloadBytes = 32 * 1024 * 1024;

    private long currentReservedBytes;

    public OutboundAttachmentCustodyPool(
        long aggregateBudgetBytes = DefaultAggregateBudgetBytes,
        int maxSinglePayloadBytes = DefaultMaxSinglePayloadBytes)
    {
        if (aggregateBudgetBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(aggregateBudgetBytes));
        if (maxSinglePayloadBytes <= 0 || maxSinglePayloadBytes > aggregateBudgetBytes)
            throw new ArgumentOutOfRangeException(nameof(maxSinglePayloadBytes));

        AggregateBudgetBytes = aggregateBudgetBytes;
        MaxSinglePayloadBytes = maxSinglePayloadBytes;
    }

    public long AggregateBudgetBytes { get; }
    public int MaxSinglePayloadBytes { get; }
    public long CurrentReservedBytes => Interlocked.Read(ref currentReservedBytes);

    public bool TryCaptureImmutableSnapshot(
        ReadOnlySpan<byte> sourceBytes,
        string mediaType,
        string fileName,
        out OutboundAttachmentMemoryLease? lease,
        out string? refusalReason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaType);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        var requested = sourceBytes.Length;
        if (requested > MaxSinglePayloadBytes)
        {
            lease = null;
            refusalReason = $"Outbound attachment {fileName} ({requested} bytes) exceeds {MaxSinglePayloadBytes}-byte single payload ceiling.";
            return false;
        }

        while (true)
        {
            var observed = Interlocked.Read(ref currentReservedBytes);
            var next = observed + requested;
            if (next > AggregateBudgetBytes)
            {
                lease = null;
                refusalReason = $"Aggregate outbound attachment memory ceiling ({AggregateBudgetBytes} bytes) exceeded.";
                return false;
            }

            if (Interlocked.CompareExchange(ref currentReservedBytes, next, observed) == observed)
                break;
        }

        try
        {
            var copy = requested == 0 ? [] : sourceBytes.ToArray();
            var immutable = ImmutableCollectionsMarshal.AsImmutableArray(copy);
            lease = new OutboundAttachmentMemoryLease(this, immutable, mediaType.Trim(), fileName.Trim());
            refusalReason = null;
            return true;
        }
        catch
        {
            ReleaseReserved(requested);
            throw;
        }
    }

    internal void ReleaseReserved(int bytes)
    {
        if (bytes > 0)
            Interlocked.Add(ref currentReservedBytes, -bytes);
    }
}
