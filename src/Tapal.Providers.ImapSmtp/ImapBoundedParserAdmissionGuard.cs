// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Text;

namespace Tapal.Providers.ImapSmtp;

public enum ImapParserAdmissionVerdict
{
    Admitted = 0,
    BudgetExhausted = 1,
    DepthExceeded = 2,
    FolderIdentityOversized = 3,
    LiteralOversized = 4,
    EnvelopeLimitExceeded = 5,
    InvalidInput = 6
}

public sealed record ImapParserAdmissionResult(
    ImapParserAdmissionVerdict Verdict,
    int PricedBytes,
    string? RefusalReason = null)
{
    public bool IsAdmitted => Verdict == ImapParserAdmissionVerdict.Admitted;
}

/// <summary>
/// Pre-allocation pricing, recursion-depth custody, and localized UTF-8 folder-name
/// admission guard for bounded IMAP state-reader execution.
/// </summary>
public sealed class ImapBoundedParserAdmissionGuard
{
    public const int DefaultAggregateBytes = 16 * 1024 * 1024;
    public const int DefaultMaxRecursionDepth = 32;
    public const int DefaultMaxFolderNameUtf8Bytes = 4096;
    public const int DefaultMaxLiteralBytes = 1024 * 1024;
    public const int DefaultMaxEnvelopeAddresses = 2048;

    private readonly object gate = new();
    private readonly int maxAggregateBytes;
    private readonly int maxRecursionDepth;
    private readonly int maxFolderNameUtf8Bytes;
    private readonly int maxLiteralBytes;
    private readonly int maxEnvelopeAddresses;
    private int allocatedBytes;
    private int currentDepth;

    public ImapBoundedParserAdmissionGuard(
        int maxAggregateBytes = DefaultAggregateBytes,
        int maxRecursionDepth = DefaultMaxRecursionDepth,
        int maxFolderNameUtf8Bytes = DefaultMaxFolderNameUtf8Bytes,
        int maxLiteralBytes = DefaultMaxLiteralBytes,
        int maxEnvelopeAddresses = DefaultMaxEnvelopeAddresses)
    {
        if (maxAggregateBytes <= 0 || maxRecursionDepth <= 0 ||
            maxFolderNameUtf8Bytes <= 0 || maxLiteralBytes <= 0 || maxEnvelopeAddresses <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAggregateBytes), "All parser admission bounds must be positive.");
        }

        this.maxAggregateBytes = maxAggregateBytes;
        this.maxRecursionDepth = maxRecursionDepth;
        this.maxFolderNameUtf8Bytes = maxFolderNameUtf8Bytes;
        this.maxLiteralBytes = maxLiteralBytes;
        this.maxEnvelopeAddresses = maxEnvelopeAddresses;
    }

    public int AllocatedBytes { get { lock (gate) return allocatedBytes; } }
    public int RemainingBytes { get { lock (gate) return Math.Max(0, maxAggregateBytes - allocatedBytes); } }
    public int CurrentDepth { get { lock (gate) return currentDepth; } }

    public ImapParserAdmissionResult TryAdmitFolderName(ReadOnlySpan<char> folderName)
    {
        if (folderName.IsEmpty)
            return new(ImapParserAdmissionVerdict.InvalidInput, 0, "IMAP folder identity cannot be empty.");

        for (var i = 0; i < folderName.Length; i++)
        {
            if (char.IsControl(folderName[i]))
                return new(ImapParserAdmissionVerdict.InvalidInput, 0, "IMAP folder identity contains control characters.");
        }

        var utf8Bytes = Encoding.UTF8.GetByteCount(folderName);
        if (utf8Bytes > maxFolderNameUtf8Bytes)
        {
            return new(
                ImapParserAdmissionVerdict.FolderIdentityOversized,
                utf8Bytes,
                $"IMAP folder name exceeds {maxFolderNameUtf8Bytes} UTF-8 byte ceiling without truncation.");
        }

        var priced = checked(utf8Bytes + (folderName.Length * 2) + 32);
        return TryConsumeBudget(priced, "folder identity");
    }

    public ImapParserAdmissionResult TryAdmitLiteral(int declaredByteLength)
    {
        if (declaredByteLength < 0)
            return new(ImapParserAdmissionVerdict.InvalidInput, 0, "Declared IMAP literal length cannot be negative.");

        if (declaredByteLength > maxLiteralBytes)
        {
            return new(
                ImapParserAdmissionVerdict.LiteralOversized,
                declaredByteLength,
                $"Declared IMAP literal {declaredByteLength} bytes exceeds {maxLiteralBytes}-byte limit.");
        }

        var priced = checked(declaredByteLength + (declaredByteLength * 2) + 64);
        return TryConsumeBudget(priced, "literal");
    }

    public ImapParserAdmissionResult TryAdmitEnvelopeAddressBatch(int addressCount, int estimatedCharacters)
    {
        if (addressCount < 0 || estimatedCharacters < 0)
            return new(ImapParserAdmissionVerdict.InvalidInput, 0, "Envelope address batch metrics cannot be negative.");

        if (addressCount > maxEnvelopeAddresses)
        {
            return new(
                ImapParserAdmissionVerdict.EnvelopeLimitExceeded,
                0,
                $"Envelope address count {addressCount} exceeds limit {maxEnvelopeAddresses}.");
        }

        var priced = checked((addressCount * 96) + (estimatedCharacters * 2) + 64);
        return TryConsumeBudget(priced, "envelope address batch");
    }

    public bool TryEnterRecursionFrame(out IDisposable? scope, out ImapParserAdmissionResult result)
    {
        lock (gate)
        {
            if (currentDepth >= maxRecursionDepth)
            {
                scope = null;
                result = new(
                    ImapParserAdmissionVerdict.DepthExceeded,
                    0,
                    $"IMAP response nesting depth {currentDepth + 1} exceeds limit {maxRecursionDepth}.");
                return false;
            }

            const int frameOverhead = 128;
            if (allocatedBytes + frameOverhead > maxAggregateBytes)
            {
                scope = null;
                result = new(
                    ImapParserAdmissionVerdict.BudgetExhausted,
                    frameOverhead,
                    "Aggregate IMAP parser allocation budget exhausted before recursion frame.");
                return false;
            }

            currentDepth++;
            allocatedBytes += frameOverhead;
            scope = new RecursionScope(this);
            result = new(ImapParserAdmissionVerdict.Admitted, frameOverhead);
            return true;
        }
    }

    public void Reset()
    {
        lock (gate)
        {
            if (currentDepth != 0)
                throw new InvalidOperationException("Cannot reset IMAP parser guard while recursion frames remain active.");
            allocatedBytes = 0;
        }
    }

    private ImapParserAdmissionResult TryConsumeBudget(int pricedBytes, string bucketName)
    {
        lock (gate)
        {
            if (allocatedBytes + pricedBytes > maxAggregateBytes)
            {
                return new(
                    ImapParserAdmissionVerdict.BudgetExhausted,
                    pricedBytes,
                    $"IMAP parser budget exhausted reserving {pricedBytes} bytes for {bucketName}.");
            }

            allocatedBytes += pricedBytes;
            return new(ImapParserAdmissionVerdict.Admitted, pricedBytes);
        }
    }

    private void ExitRecursionFrame()
    {
        lock (gate)
        {
            if (currentDepth > 0)
                currentDepth--;
        }
    }

    private sealed class RecursionScope(ImapBoundedParserAdmissionGuard owner) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
                owner.ExitRecursionFrame();
        }
    }
}
