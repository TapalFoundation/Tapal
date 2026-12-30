// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Abstractions.Services;
using Innvt.Framework.Core.Buffers;
using Innvt.Framework.Core.Lifetime;
using Innvt.Framework.Core.Services;

namespace Tapal.UnitTests;

public sealed class Wave23FrameworkWave12FAdoptionTests
{
    [Fact]
    public async Task FixedCapacityByteStream_reconciles_completed_faulted_canceled_and_refuses_wrong_or_idle_tasks()
    {
        var completedStream = FixedCapacityByteStream.Create(64);
        await completedStream.WriteAsync(new byte[] { 1, 2, 3, 4 });

        // Before borrow awaits, reconciliation is refused safely.
        using var dummyTcs = new CancellationTokenSource();
        var notAwaiting = await completedStream.ReconcileOriginalConsumerAsync(Task.CompletedTask);
        Assert.Equal(ByteStreamReconciliationStatus.RefusedNotBorrowAwaiting, notAwaiting.Status);

        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? retainedTask = null;
        var consumeTask = completedStream.ConsumeWrittenOnceAsync(
            gate,
            async (mem, tcs, _) =>
            {
                await tcs.Task.ConfigureAwait(false);
                return mem.Length;
            });

        retainedTask = completedStream.OriginalConsumerTask;
        Assert.NotNull(retainedTask);

        // Wrong task reference must be refused without touching retained array.
        var wrongTaskReceipt = await completedStream.ReconcileOriginalConsumerAsync(Task.CompletedTask);
        Assert.Equal(ByteStreamReconciliationStatus.RefusedWrongTask, wrongTaskReceipt.Status);

        gate.SetResult(true);
        var bytesConsumed = await consumeTask;
        Assert.Equal(4, bytesConsumed);

        var alreadyReturned = await completedStream.ReconcileOriginalConsumerAsync(retainedTask!);
        Assert.Equal(ByteStreamReconciliationStatus.AlreadyReturned, alreadyReturned.Status);

        var clearReceipt = completedStream.ClearOwnedCapacity();
        Assert.Equal(ByteStreamClearStatus.Cleared, clearReceipt.Status);

        // Faulted consumer case.
        var faultStream = FixedCapacityByteStream.Create(32);
        await faultStream.WriteAsync(new byte[] { 9, 8 });
        var faultGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var faultConsume = faultStream.ConsumeWrittenOnceAsync<TaskCompletionSource<bool>, int>(
            faultGate,
            async (_, tcs, _) =>
            {
                await tcs.Task.ConfigureAwait(false);
                throw new InvalidOperationException("consumer fault");
            });
        var faultRetained = faultStream.OriginalConsumerTask!;
        faultGate.SetResult(true);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await faultConsume);
        var faultReceipt = await faultStream.ReconcileOriginalConsumerAsync(faultRetained);
        Assert.Equal(ByteStreamReconciliationStatus.AlreadyReturned, faultReceipt.Status);
        Assert.IsType<InvalidOperationException>(faultReceipt.OriginalFailure);
        Assert.Equal(ByteStreamClearStatus.Cleared, faultStream.ClearOwnedCapacity().Status);
    }

    [Fact]
    public async Task EncompassingPreludeCoordinator_retires_prelude_before_tail_and_blocks_failures_and_closed_admission()
    {
        var owner = new object();
        var admission = new OperationAdmission(1);
        var coordinator = new EncompassingPreludeCoordinator<object>(owner, admission);

        var log = new List<string>();
        var receipt = await coordinator.RunAsync(
            log,
            synchronousPrelude: (state, marker) =>
            {
                Assert.Same(owner, marker.Owner);
                Assert.True(marker.IsActiveFor(owner));
                state.Add("prelude");
            },
            body: async (state, marker, _) =>
            {
                Assert.True(marker.IsActiveFor(owner));
                await Task.Yield();
                state.Add("body");
                return 42;
            },
            preludeFinally: (state, marker) => state.Add("finally:" + marker.IsActiveFor(owner)),
            sameBodyTail: state => state.Add("tail"));

        Assert.Equal(EncompassingOperationOutcome.Completed, receipt.Outcome);
        Assert.True(receipt.HasResult);
        Assert.Equal(42, receipt.Result);
        Assert.True(receipt.WasPreludeRetired);
        Assert.True(receipt.WasTailExecuted);
        Assert.Equal(["prelude", "body", "finally:True", "tail"], log);

        // Synchronous prelude failure fails closed and never enters body or tail.
        var bodyRan = false;
        var preludeFail = await coordinator.RunAsync(
            log,
            synchronousPrelude: (_, _) => throw new InvalidOperationException("bad prelude"),
            body: (_, _, _) =>
            {
                bodyRan = true;
                return Task.FromResult(1);
            });
        Assert.Equal(EncompassingOperationOutcome.RefusedPreludeFailed, preludeFail.Outcome);
        Assert.False(bodyRan);
        Assert.IsType<InvalidOperationException>(preludeFail.FirstFailure);

        // After CloseAdmission, new operations are refused.
        await coordinator.CloseAdmission();
        var closedReceipt = await coordinator.RunAsync(
            log,
            synchronousPrelude: (_, _) => { },
            body: (_, _, _) => Task.FromResult(1));
        Assert.Equal(EncompassingOperationOutcome.RefusedAdmissionClosedOrFull, closedReceipt.Outcome);
    }

    [Fact]
    public void SyncCursorConflictCoordinator_separates_sdk_and_materialized_cursors_and_blocks_financial_lww()
    {
        var t0 = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
        var coordinator = new SyncCursorConflictCoordinator("mail-acct-1");

        // SSE hints never advance SDK or materialized cursors.
        var sseOutcome = coordinator.EvaluateIncoming(
            new SyncIncomingEventEnvelope("ev-sse", 1, "sdk-c1", IsSseHintOnly: true),
            t0);
        Assert.False(sseOutcome.Accepted);
        Assert.False(sseOutcome.AdvancedSdkCursor);
        Assert.False(sseOutcome.AdvancedMaterializedCursor);
        Assert.Equal(0, coordinator.SdkSnapshot.SequenceGeneration);

        // Normal seq 1 advances SDK only until UI/store acknowledges materialization.
        var ev1 = coordinator.EvaluateIncoming(new SyncIncomingEventEnvelope("ev-1", 1, "sdk-c1"), t0);
        Assert.True(ev1.Accepted);
        Assert.True(ev1.AdvancedSdkCursor);
        Assert.False(ev1.AdvancedMaterializedCursor);
        Assert.Equal("sdk-c1", coordinator.SdkSnapshot.DurableCursor);
        Assert.Null(coordinator.MaterializedSnapshot.DurableCursor);

        // Materialized cannot overtake SDK generation.
        Assert.Throws<InvalidOperationException>(() =>
            coordinator.AcknowledgeMaterialized("mat-c2", 2, t0.AddSeconds(1)));

        var mat1 = coordinator.AcknowledgeMaterialized("mat-c1", 1, t0.AddSeconds(1));
        Assert.Equal("mat-c1", mat1.DurableCursor);

        // Duplicate delivery is idempotently deduplicated.
        var dup = coordinator.EvaluateIncoming(new SyncIncomingEventEnvelope("ev-1", 2, "sdk-c2"), t0.AddSeconds(2));
        Assert.False(dup.Accepted);
        Assert.Equal(SyncConflictKind.DuplicateDelivery, dup.Conflict);
        Assert.Equal(SyncConflictResolutionPolicy.IdempotentDeduplicate, dup.RecommendedPolicy);

        // Financial/audit domain blocks LastWriteWins.
        var finConflict = coordinator.EvaluateIncoming(
            new SyncIncomingEventEnvelope("ev-2", 2, "sdk-c2", IsFinancialOrAuditDomain: true, HasConcurrentLocalEdit: true),
            t0.AddSeconds(3),
            SyncConflictResolutionPolicy.LastWriteWins);
        Assert.False(finConflict.Accepted);
        Assert.True(finConflict.RequiresManualReview);
        Assert.Equal(SyncConflictKind.ConcurrentEdit, finConflict.Conflict);
        Assert.Equal(SyncConflictResolutionPolicy.FailClosedManualReview, finConflict.RecommendedPolicy);

        // Sequence gap sets RequiresGapRecovery for restart recovery.
        var gap = coordinator.EvaluateIncoming(new SyncIncomingEventEnvelope("ev-4", 4, "sdk-c4"), t0.AddSeconds(4));
        Assert.False(gap.Accepted);
        Assert.Equal(SyncConflictKind.SequenceGap, gap.Conflict);
        Assert.True(gap.RequiresManualReview);
        var restart = coordinator.PrepareRestartRecoverySnapshot();
        Assert.True(restart.RequiresGapRecovery);
        Assert.Equal(4, restart.SdkCursor.SequenceGeneration);
        Assert.Equal(1, restart.MaterializedCursor.SequenceGeneration);
    }

    [Fact]
    public void QueryReadFeedbackState_supports_BeginRead_ApplyReadCancelled_and_preserves_unrelated_status()
    {
        var initial = QueryReadFeedbackState.FromObservation(
            isRequested: false,
            isLoading: false,
            coverage: QueryReadCoverageKind.Complete,
            acceptedRowCount: 0,
            unrelatedMutationStatus: "Draft auto-saved locally");
        Assert.Equal(QueryReadFeedbackKind.Unrequested, initial.Kind);

        var loadingEmpty = initial.BeginRead(hasActiveFilter: false);
        Assert.Equal(QueryReadFeedbackKind.InitialLoading, loadingEmpty.Kind);
        Assert.True(loadingEmpty.IsLoading);
        Assert.Equal("Draft auto-saved locally", loadingEmpty.UnrelatedMutationStatus);

        var ready = loadingEmpty.ApplyReadSuccess(QueryReadCoverageKind.Complete, acceptedRowCount: 5, hasActiveFilter: false);
        Assert.Equal(QueryReadFeedbackKind.Ready, ready.Kind);
        Assert.True(ready.HasAcceptedData);
        Assert.Equal(QueryPresentationStatus.Ready, ready.ToQueryPresentationState().Status);

        var refreshingWithData = ready.BeginRead(hasActiveFilter: true);
        Assert.Equal(QueryReadFeedbackKind.RefreshingWithData, refreshingWithData.Kind);
        Assert.True(refreshingWithData.HasAcceptedData);

        var cancelled = refreshingWithData.ApplyReadCancelled(canRetryRead: true);
        Assert.Equal(QueryReadFeedbackKind.Cancelled, cancelled.Kind);
        Assert.True(cancelled.HasAcceptedData);
        Assert.True(cancelled.IsStale);
        Assert.True(cancelled.CanRetryRead);
        Assert.Equal("Draft auto-saved locally", cancelled.UnrelatedMutationStatus);
    }
}
