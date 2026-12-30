using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

public sealed partial class RuleOriginalContinuityStoreCoordinator
{
    public bool OwnsReviewLease(RuleOriginalHistoryReviewLease lease) =>
        lease is HistoryReviewLease actual && ReferenceEquals(actual.Owner, this) && actual.IsCurrentlyOwned;

    public async Task<RuleOriginalHistoryReviewLease> AcquireHistoryReviewAsync(
        RuleOriginalHistoryReviewContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context); ArgumentNullException.ThrowIfNull(context.JournalReader);
        if (context.DatabaseEpoch != Binding.DatabaseEpoch || context.ObservedJournalHeadRevision < 0 ||
            context.CompleteJournalRowCount is < 0 or > 1024) throw Held();
        RuleContinuityNativeLease? native = null; RuleContinuityMarkerFileSession? marker = null;
        HistoryReviewLease? lease = null; Exception? first = null; var transferred = false;
        try
        {
            // The real Data lifecycle/connection/reader already own the outer
            // domain. No Data/lifecycle acquisition occurs inside native work.
            native = await backing.AcquireAsync(Binding, cancellationToken).ConfigureAwait(false);
            if (native is null || native.Binding != Binding || !native.IsCurrentlyOwned) throw Held();
            marker = new(existingPrivateRulesRoot, native);
            lease = new(this, context, native, marker);
            await lease.OpenAsync(cancellationToken).ConfigureAwait(false);
            transferred = true;
        }
        catch (Exception error) { first = error; }
        finally
        {
            if (!transferred)
            {
                if (lease is not null) try { await lease.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                else
                {
                    if (marker is not null) try { await marker.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                    if (native is not null) try { await native.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                }
            }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return lease!;
    }

    private sealed class HistoryReviewLease : RuleOriginalHistoryReviewLease
    {
        internal RuleOriginalContinuityStoreCoordinator Owner { get; }
        private readonly RuleContinuityNativeLease native;
        private readonly RuleContinuityMarkerFileSession marker;
        private readonly SemaphoreSlim reads = new(1, 1);
        private readonly object gate = new();
        private int active, closing, poisoned, refreshing;
        private TaskCompletionSource<bool>? drain;
        private Task? close;
        private Exception? firstFailure;
        private RuleContinuityNativeItemReceipt? anchor, key;
        private RuleContinuityMarkerAcknowledgement? file;
        private RuleOriginalHistoryListing? known;
        internal HistoryReviewLease(RuleOriginalContinuityStoreCoordinator owner,
            RuleOriginalHistoryReviewContext context, RuleContinuityNativeLease native,
            RuleContinuityMarkerFileSession marker) : base(owner, context)
        { Owner = owner; this.native = native; this.marker = marker; }
        public override bool IsCurrentlyOwned => Volatile.Read(ref closing) == 0 && Volatile.Read(ref poisoned) == 0 && Volatile.Read(ref refreshing) == 0 &&
            native.IsCurrentlyOwned && (anchor is null || native.OwnsReceipt(anchor)) &&
            (key is null || native.OwnsReceipt(key)) && (file is null || marker.OwnsAcknowledgement(file));
        private void RequireCurrent() { if (!IsCurrentlyOwned) throw Held(); }
        private void RequireReadCurrent(bool fresh)
        {
            if (!fresh) { RequireCurrent(); return; }
            // A fresh read intentionally retired its old lower receipts. Physical
            // exclusion remains owned, while no public old checkpoint is live.
            if (Volatile.Read(ref closing) != 0 || Volatile.Read(ref poisoned) != 0 ||
                !native.IsCurrentlyOwned) throw Held();
        }
        private void Record(Exception error) { Interlocked.CompareExchange(ref firstFailure, error, null); Interlocked.Exchange(ref poisoned, 1); }

        internal Task<bool> OpenAsync(CancellationToken cancellationToken) => Admit(async () =>
        {
            known = await ReadActualHistoryAsync(Context, false, null).ConfigureAwait(false);
            return true;
        }, cancellationToken);

        private async Task<RuleOriginalHistoryListing> ReadActualHistoryAsync(
            RuleOriginalHistoryReviewContext context, bool fresh, byte[]? canonicalPreimage)
        {
            anchor = RequireNative(await native.ReadExistingAsync(RuleContinuityNativeItem.Anchor, CancellationToken.None).ConfigureAwait(false), RuleContinuityNativeItem.Anchor);
            key = RequireNative(await native.ReadExistingAsync(RuleContinuityNativeItem.MarkerKey, CancellationToken.None).ConfigureAwait(false), RuleContinuityNativeItem.MarkerKey);
            var actualFile = await marker.ReadExistingAsync(anchor, key, CancellationToken.None).ConfigureAwait(false);
            if (actualFile.Failure is { } error) ExceptionDispatchInfo.Capture(error).Throw();
            if (actualFile.HeldReason is not null || actualFile.WriteState != RuleContinuityMarkerWriteState.NotAttempted ||
                actualFile.Acknowledgement is not { } receipt || !marker.OwnsAcknowledgement(receipt)) throw Held();
            file = receipt; var history = receipt.Marker;
            if (fresh && (canonicalPreimage is null || !history.Bytes.AsSpan().SequenceEqual(canonicalPreimage))) throw Held();
            var anchorBytes = native.CopyExistingBytes(anchor);
            try
            {
                if (!RuleContinuityAnchorCodec.TryDecode(anchorBytes, out var header) ||
                    !RetainedLease.Matches(history, header!) || header!.PublicationPending ||
                    header.JournalHeadFloor != context.ObservedJournalHeadRevision ||
                    !(history.Originals.Count == 0 && context.CompleteJournalRowCount == 0 && header.Stage == RuleContinuityAnchorStage.Ready ||
                      history.Originals.Count > 0 && (header.Stage is RuleContinuityAnchorStage.LocalOutcomeKnown or RuleContinuityAnchorStage.TerminalPublication))) throw Held();
            }
            finally { CryptographicOperations.ZeroMemory(anchorBytes); }
            if (history.Originals.Count != context.CompleteJournalRowCount) throw Held();
            var entries = new List<RuleOriginalHistoryEntry>(history.Originals.Count);
            // Count is a maximum, not new-entry capacity. A full retained 1024
            // history remains readable; no prefix is selected/evicted/adopted.
            foreach (var original in history.Originals)
            {
                var request = original.Request;
                if (request.ProfileFingerprint != Owner.Binding.ProfileFingerprint || request.DatabaseEpoch != Owner.Binding.DatabaseEpoch ||
                    original.Stage is not (RuleContinuityAnchorStage.LocalOutcomeKnown or RuleContinuityAnchorStage.TerminalPublication) ||
                    !(request.RosterFormatVersion is 1 or 4 && (original.Disposition is RuleOriginalExecutionObservationDisposition.OriginalHeld or
                        RuleOriginalExecutionObservationDisposition.OriginalAcknowledgedLocal) ||
                      RuleOriginalExecutionCodec.IsPreviewCaptureFormat(request.RosterFormatVersion) && original.Disposition == RuleOriginalExecutionObservationDisposition.OriginalCapturedNoEffect ||
                      request.RosterFormatVersion == 3 && (original.Disposition is RuleOriginalExecutionObservationDisposition.OriginalMovesUndoHeld or
                        RuleOriginalExecutionObservationDisposition.OriginalMovesUndoAcknowledgedLocal))) throw Held();
                var actual = await context.JournalReader.ObserveAsync(new(request.ExecutionId, request.ProfileFingerprint,
                    request.RequestFingerprint, request.RosterSha256, request.DatabaseEpoch, request.MinimumJournalHeadRevision), CancellationToken.None).ConfigureAwait(false);
                if (actual.DatabaseEpoch != Owner.Binding.DatabaseEpoch || actual.JournalHeadRevision != context.ObservedJournalHeadRevision ||
                    actual.CompleteJournalRowCount != history.Originals.Count) throw Held();
                var compared = RuleContinuityWholeMarkerCodec.CaptureObservedOutcome(original, original.Stage,
                    original.RecordedAtUnixMilliseconds, actual, original.HeldReason);
                if (fresh && request.RosterFormatVersion == 3 && actual.OriginalUndoHeldReason != original.HeldReason) throw Held();
                if (compared.Disposition != original.Disposition || !compared.Roster.AsSpan().SequenceEqual(original.Roster) ||
                    (compared.Receipt is null) != (original.Receipt is null) || compared.Receipt is not null &&
                    !compared.Receipt.AsSpan().SequenceEqual(original.Receipt)) throw Held();
                RuleOriginalHistoricalFacts? facts = null; RuleOriginalEncodedPreviewCapture? capture = null;
                var expected = new RuleOriginalExecutionObservationRequest(request.ExecutionId, request.ProfileFingerprint,
                    request.RequestFingerprint, request.RosterSha256, request.DatabaseEpoch, request.MinimumJournalHeadRevision);
                if (request.RosterFormatVersion is 1 or 4)
                { if (!RuleOriginalExecutionCodec.TryDecodeHistorical(expected, actual, out facts)) throw Held(); }
                else if (RuleOriginalExecutionCodec.IsPreviewCaptureFormat(request.RosterFormatVersion) && !RuleOriginalExecutionCodec.TryDecodePreviewCapture(Array.AsReadOnly(original.Roster), request.RosterSha256, out capture)) throw Held();
                entries.Add(new(request.ExecutionId, request.ProfileFingerprint, request.RequestFingerprint,
                    request.RosterSha256, request.RosterFormatVersion, request.DatabaseEpoch, original.Disposition,
                    facts, capture, original.HeldReason)
                { MinimumOriginalJournalHeadRevision = request.MinimumJournalHeadRevision,
                    OriginalOutcomeJournalHeadRevision = original.ObservedJournalHead,
                    OriginalUndo = actual.OriginalUndo, OriginalUndoMoves = actual.OriginalUndoMoves,
                    RecordedAtUnixMilliseconds = original.RecordedAtUnixMilliseconds, ContinuityStageAtRead = original.Stage });
                RequireReadCurrent(fresh);
            }
            RequireReadCurrent(fresh);
            if (!native.OwnsReceipt(anchor) || !native.OwnsReceipt(key) || !marker.OwnsAcknowledgement(file)) throw Held();
            return new(context.DatabaseEpoch, context.ObservedJournalHeadRevision, Array.AsReadOnly(entries.ToArray()),
                true, true, history.Header.Sequence, history.Sha256, null)
            { ArchivedSourceHistory = RuleContinuityWholeMarkerCodec.ReadInertArchivedHistory(history),
                ArchivedSourceSnapshots = RuleContinuityWholeMarkerCodec.ReadInertArchivedSourceSnapshots(history) };
        }

        public override async Task<RuleOriginalHistoryListing> ReadFreshUnchangedHistoryAsync(
            RuleOriginalHistoryListing exactPrior, RuleOriginalHistoryReviewContext actualPostSqlSnapshot,
            CancellationToken cancellationToken)
        {
            RuleOriginalHistoryListing? actualKnown = null;
            try
            {
                return await Admit(async () =>
                {
                    ArgumentNullException.ThrowIfNull(exactPrior);
                    ArgumentNullException.ThrowIfNull(actualPostSqlSnapshot);
                    if (!ReferenceEquals(known, exactPrior) || !ReferenceEquals(actualPostSqlSnapshot.JournalReader, Context.JournalReader) ||
                        actualPostSqlSnapshot.DatabaseEpoch != Context.DatabaseEpoch ||
                        actualPostSqlSnapshot.ObservedJournalHeadRevision != Context.ObservedJournalHeadRevision ||
                        actualPostSqlSnapshot.CompleteJournalRowCount != Context.CompleteJournalRowCount ||
                        !exactPrior.CompleteLocalListing || !exactPrior.ContinuityVerified || file is null ||
                        !marker.OwnsAcknowledgement(file)) throw Held();
                    byte[]? preimage = null; Exception? first = null;
                    try
                    {
                        preimage = file.Marker.Bytes.ToArray();
                        // Revoke the public old checkpoint BEFORE any actual read
                        // replaces/zeros the old native or marker item receipt.
                        Interlocked.Exchange(ref refreshing, 1);
                        known = null;
                        actualKnown = await ReadActualHistoryAsync(actualPostSqlSnapshot, true, preimage).ConfigureAwait(false);
                        known = actualKnown;
                    }
                    catch (Exception error) { first = error; Record(error); }
                    finally
                    {
                        try { if (preimage is not null) CryptographicOperations.ZeroMemory(preimage); }
                        catch (Exception error) { first ??= error; Record(error); }
                        finally { Interlocked.Exchange(ref refreshing, 0); }
                    }
                    if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                    return actualKnown!;
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                if (actualKnown is not null) throw new RuleOriginalHistoryReadKnownException(actualKnown, error);
                throw;
            }
        }

        public override Task<RuleOriginalHistoryListing> ReadKnownHistoryAsync(CancellationToken cancellationToken) =>
            Admit(() => Task.FromResult(known ?? throw Held()), cancellationToken);
        private RuleContinuityNativeItemReceipt RequireNative(RuleContinuityNativeOperationResult actual, RuleContinuityNativeItem item)
        {
            if (actual.Failure is { } error) ExceptionDispatchInfo.Capture(error).Throw();
            if (actual.HeldReason is not null || actual.Operation != RuleContinuityNativeOperation.ExistingRead ||
                actual.NativeWriteState != RuleContinuityNativeWriteState.NotAttempted || actual.Receipt is not { } receipt ||
                receipt.Kind != RuleContinuityNativeReceiptKind.ExistingRead || receipt.Item != item || !native.OwnsReceipt(receipt)) throw Held();
            return receipt;
        }
        private Task<T> Admit<T>(Func<Task<T>> producer, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                cancellationToken.ThrowIfCancellationRequested(); RequireCurrent();
                if (active == 0) drain = new(TaskCreationOptions.RunContinuationsAsynchronously);
                checked { active++; }
                try { return RunActualAsync(producer); } catch { Complete(); throw; }
            }
        }
        private async Task<T> RunActualAsync<T>(Func<Task<T>> producer)
        {
            try
            {
                return await native.RunRetainedAsync(async () =>
                {
                    await reads.WaitAsync().ConfigureAwait(false);
                    T? result = default; Exception? first = null;
                    try { RequireCurrent(); result = await producer().ConfigureAwait(false); }
                    catch (Exception error) { first = error; Record(error); }
                    finally
                    {
                        // One release attempt. Record A before cleanup can throw
                        // B; retirement never replaces the first producer error.
                        try { reads.Release(); } catch (Exception error) { first ??= error; Record(error); }
                    }
                    if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                    return result!;
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) { Record(error); throw; }
            finally { lock (gate) Complete(); }
        }
        private void Complete() { if (--active == 0) drain!.TrySetResult(true); }
        public override ValueTask DisposeAsync()
        {
            lock (gate) { closing = 1; return new(close ??= CloseAsync(active == 0 ? Task.CompletedTask : drain!.Task)); }
        }
        private async Task CloseAsync(Task admitted)
        {
            Exception? first = null;
            try { await admitted.ConfigureAwait(false); first = Volatile.Read(ref firstFailure); } catch (Exception error) { first = error; }
            finally
            {
                try { await marker.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                try { await native.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                known = null; file = null; anchor = null; key = null;
                try { reads.Dispose(); } catch (Exception error) { first ??= error; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
    }
}
