// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Core.Buffers;

namespace Tapal.App.Services;

/// <summary>
/// Receipt from reconciling the retained original bounded-stream consumer task via
/// Innvt Framework <see cref="FixedCapacityByteStream.ReconcileOriginalConsumerAsync"/> (Wave 12F).
/// </summary>
public sealed record TapalBoundedStreamReconciliationOutcome(
    ByteStreamReconciliationStatus Status,
    bool IsSettled,
    bool IsSafeToReleaseMemory,
    Exception? OriginalFailure,
    Exception? FirstFailure,
    string Summary);

/// <summary>
/// Result of staging a bounded payload through <see cref="FixedCapacityByteStream"/> and clearing owned capacity.
/// </summary>
public sealed record TapalBoundedStagingResult<TResult>(
    TResult Result,
    ByteStreamClearReceipt ClearReceipt);

/// <summary>
/// Tapal production host for <see cref="FixedCapacityByteStream"/> bounded buffer consumption
/// and same-original-task reconciliation (<c>C1337</c>–<c>C1341</c>).
/// </summary>
public sealed class TapalBoundedStreamReconciliationService
{
    public FixedCapacityByteStream CreateBoundedStream(int capacity) =>
        FixedCapacityByteStream.Create(capacity);

    public async Task<TapalBoundedStreamReconciliationOutcome> ReconcileObservedConsumerAsync(
        FixedCapacityByteStream stream,
        Task observedOriginalTask,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var receipt = await stream
            .ReconcileOriginalConsumerAsync(observedOriginalTask, cancellationToken)
            .ConfigureAwait(false);

        var isSettled = receipt.Status is
            ByteStreamReconciliationStatus.ReconciledCompleted or
            ByteStreamReconciliationStatus.ReconciledCanceled or
            ByteStreamReconciliationStatus.ReconciledFaulted or
            ByteStreamReconciliationStatus.AlreadyReturned;

        var summary = receipt.Status switch
        {
            ByteStreamReconciliationStatus.ReconciledCompleted =>
                "Reconciled original bounded stream consumer completion; memory safe to clear.",
            ByteStreamReconciliationStatus.ReconciledCanceled =>
                "Reconciled original bounded stream consumer cancellation; memory safe to clear.",
            ByteStreamReconciliationStatus.ReconciledFaulted =>
                "Reconciled original bounded stream consumer fault; memory safe to clear.",
            ByteStreamReconciliationStatus.AlreadyReturned =>
                "Original bounded stream consumer had already returned.",
            ByteStreamReconciliationStatus.RefusedWrongTask =>
                "Refused reconciliation: task reference does not match retained original consumer.",
            ByteStreamReconciliationStatus.RefusedNotBorrowAwaiting =>
                "Refused reconciliation: bounded stream is not currently awaiting an active consumer borrow.",
            ByteStreamReconciliationStatus.RefusedReconciliationInProgress =>
                "Refused reconciliation: another reconciliation is already in progress.",
            _ => "Bounded stream reconciliation did not run."
        };

        return new TapalBoundedStreamReconciliationOutcome(
            receipt.Status,
            isSettled,
            isSettled,
            receipt.OriginalFailure,
            receipt.FirstFailure,
            summary);
    }

    public async Task<TapalBoundedStagingResult<TResult>> StageAndConsumeOnceAsync<TResult>(
        ReadOnlyMemory<byte> payload,
        int capacity,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task<TResult>> consumer,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        var stream = FixedCapacityByteStream.Create(capacity);
        try
        {
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            var result = await stream.ConsumeWrittenOnceAsync(
                consumer,
                static (memory, callback, token) => callback(memory, token),
                cancellationToken).ConfigureAwait(false);
            var clearReceipt = stream.ClearOwnedCapacity();
            return new TapalBoundedStagingResult<TResult>(result, clearReceipt);
        }
        finally
        {
            var cleanup = stream.ClearOwnedCapacity();
            if (cleanup.Status is ByteStreamClearStatus.Cleared or ByteStreamClearStatus.AlreadyCleared)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
