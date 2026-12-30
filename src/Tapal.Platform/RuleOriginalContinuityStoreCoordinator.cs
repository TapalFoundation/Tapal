using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

/// <summary>
/// Explicit trusted composition for an already established Rules profile only.
/// Data calls Acquire after its document/account/lifecycle admission. This
/// coordinator never acquires Data lifecycle, creates a key/directory/profile,
/// imports replay authority or selects itself as a current application service.
/// </summary>
public sealed partial class RuleOriginalContinuityStoreCoordinator : IRuleOriginalUndoContinuityIssuer, IRuleOriginalHistoryReviewIssuer
{
    private readonly IRuleContinuityNativeBacking backing;
    private readonly string existingPrivateRulesRoot;

    public RuleOriginalContinuityStoreCoordinator(RuleContinuityProfileBinding binding,
        IRuleContinuityNativeBacking actualBacking, string existingPrivateRulesRoot)
    {
        RuleContinuityNativeLeaseOwner.RequireBinding(binding);
        ArgumentNullException.ThrowIfNull(actualBacking);
        Binding = binding;
        backing = actualBacking;
        this.existingPrivateRulesRoot = Path.GetFullPath(existingPrivateRulesRoot);
    }

    public RuleContinuityProfileBinding Binding { get; }

    public async Task<MailFutureOriginalLocator> LocateFutureOriginalAsync(string activationId,uint observedUid,CancellationToken token)
    {
        if(!Tapal.Core.Domain.MailFutureRoutingLedgerStorageFormat.Identity(activationId) || observedUid==0)
            throw new ArgumentException("Choose one exact future arrival.");
        RuleContinuityNativeLease? native=null;RuleContinuityMarkerFileSession? marker=null;
        MailFutureOriginalLocator? result=null;Exception? first=null;
        // These are the existing genuine native/backing Tasks. This logical
        // read-only purpose does not claim cold/nonmigrating initialization.
        // It creates no publication and owns all actual acquisition/retirement.
        var cleanup=new List<Exception>(2);
        RuleContinuityNativeItemReceipt RequireRead(RuleContinuityNativeOperationResult actual,RuleContinuityNativeItem item)
        {
            if(actual.Failure is { } error)ExceptionDispatchInfo.Capture(error).Throw();
            if(actual.HeldReason is not null || actual.Operation!=RuleContinuityNativeOperation.ExistingRead ||
                actual.NativeWriteState!=RuleContinuityNativeWriteState.NotAttempted || actual.Receipt is not { } receipt ||
                receipt.Item!=item || receipt.Kind!=RuleContinuityNativeReceiptKind.ExistingRead || !native!.OwnsReceipt(receipt))throw Held();
            return receipt;
        }

        try
        {
            native=await backing.AcquireAsync(Binding,token).ConfigureAwait(false);
            if(native is null || native.Binding!=Binding || !native.IsCurrentlyOwned)throw Held();
            marker=new(existingPrivateRulesRoot,native);
            var anchor=RequireRead(await native.ReadExistingAsync(RuleContinuityNativeItem.Anchor,token).ConfigureAwait(false),RuleContinuityNativeItem.Anchor);
            var key=RequireRead(await native.ReadExistingAsync(RuleContinuityNativeItem.MarkerKey,token).ConfigureAwait(false),RuleContinuityNativeItem.MarkerKey);
            if(!native.OwnsReceipt(anchor) || !native.OwnsReceipt(key))throw Held();
            var actual=await marker.ReadExistingAsync(anchor,key,token).ConfigureAwait(false);
            if(actual.Failure is { } error)ExceptionDispatchInfo.Capture(error).Throw();
            if(actual.HeldReason is not null || actual.WriteState!=RuleContinuityMarkerWriteState.NotAttempted ||
                actual.Acknowledgement is not { } acknowledged || !marker.OwnsAcknowledgement(acknowledged))throw Held();
            var bytes=native.CopyExistingBytes(anchor);
            try
            {
                if(!RuleContinuityAnchorCodec.TryDecode(bytes,out var header) || !RetainedLease.Matches(acknowledged.Marker,header!))throw Held();
                string? found=null;var unfinished=header!.PublicationPending;
                foreach(var original in acknowledged.Marker.Originals)
                {
                    if(original.Request.ProfileFingerprint!=Binding.ProfileFingerprint || original.Request.DatabaseEpoch!=Binding.DatabaseEpoch)throw Held();
                    if(original.Stage is not (RuleContinuityAnchorStage.LocalOutcomeKnown or RuleContinuityAnchorStage.TerminalPublication))unfinished=true;
                    if(original.Request.RosterFormatVersion!=4)continue;
                    if(!RuleOriginalExecutionCodec.TryDecodeFutureOrigin(Array.AsReadOnly(original.Roster),original.Request.RosterSha256,out var origin))throw Held();
                    if(origin!.ActivationId!=activationId || origin.ObservedUid!=observedUid)continue;
                    if(found is not null && found!=original.Request.ExecutionId)throw Held();
                    found=original.Request.ExecutionId;
                }
                result=found is not null ? new(MailFutureOriginalLocatorDisposition.ExistingOriginal,found):
                    new(unfinished?MailFutureOriginalLocatorDisposition.UnfinishedOriginalHeld:MailFutureOriginalLocatorDisposition.NoMatchingOriginal);
            }
            finally{CryptographicOperations.ZeroMemory(bytes);}
            if(!native.IsCurrentlyOwned || !marker.OwnsAcknowledgement(acknowledged))throw Held();
        }
        catch(Exception error){first=error;}
        finally
        {
            try{if(marker is not null)await marker.DisposeAsync().ConfigureAwait(false);}catch(Exception error){cleanup.Add(error);}
            try{if(native is not null)await native.DisposeAsync().ConfigureAwait(false);}catch(Exception error){cleanup.Add(error);}
        }
        if(first is not null && cleanup.Count==0)ExceptionDispatchInfo.Capture(first).Throw();
        if(first is not null || cleanup.Count!=0)
        {
            if(first is null && cleanup.Count==1)ExceptionDispatchInfo.Capture(cleanup[0]).Throw();
            var errors=new List<Exception>(cleanup.Count+(first is null?0:1));if(first is not null)errors.Add(first);errors.AddRange(cleanup);
            throw new AggregateException(errors);
        }
        return result??throw Held();
    }

    public bool OwnsLease(RuleOriginalContinuityStoreLease lease) =>
        lease is RetainedLease actual && ReferenceEquals(actual.Owner, this) && actual.IsCurrentlyOwned;

    public async Task<RuleOriginalContinuityStoreLease> AcquireAsync(
        RuleOriginalContinuityStoreContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(context.JournalReader);
        if (context.Request.ProfileFingerprint != Binding.ProfileFingerprint ||
            context.Request.ExpectedDatabaseEpoch != Binding.DatabaseEpoch ||
            context.ObservedJournalHeadRevision < context.Request.MinimumJournalHeadRevision)
            throw Held();
        return await AcquireActualAsync(context, null, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RuleOriginalContinuityStoreLease> AcquireCapturedPreviewAsync(
        RuleOriginalPreviewCaptureStoreContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context); ArgumentNullException.ThrowIfNull(context.JournalReader);
        if (context.Request.ProfileFingerprint != Binding.ProfileFingerprint ||
            context.Request.ExpectedDatabaseEpoch != Binding.DatabaseEpoch ||
            context.ObservedJournalHeadRevision < context.Request.MinimumJournalHeadRevision ||
            !RuleOriginalExecutionCodec.TryDecodePreviewCapture(context.Request.Capture.Bytes,
                context.Request.Capture.Sha256, out _)) throw Held();
        return await AcquireActualAsync(null, context, null, cancellationToken).ConfigureAwait(false);
    }

    private async Task<RuleOriginalContinuityStoreLease> AcquireActualAsync(
        RuleOriginalContinuityStoreContext? context, RuleOriginalPreviewCaptureStoreContext? capturedContext,
        RuleOriginalUndoStoreContext? undoContext, CancellationToken cancellationToken)
    {
        RuleContinuityNativeLease? native = null;
        RuleContinuityMarkerFileSession? marker = null;
        RetainedLease? lease = null;
        Exception? firstFailure = null;
        var transferred = false;
        try
        {
            // No lifecycle acquisition here: the actual Data caller already owns
            // that outer domain before entering native then marker exclusion.
            native = await backing.AcquireAsync(Binding, cancellationToken).ConfigureAwait(false);
            if (native is null || native.Binding != Binding || !native.IsCurrentlyOwned) throw Held();
            marker = new(existingPrivateRulesRoot, native);
            var authority = new ActualAuthority(native, marker);
            lease = undoContext is not null ? new(this, undoContext, native, marker, authority) :
                capturedContext is null ? new(this, context!, native, marker, authority) : new(this, capturedContext, native, marker, authority);
            await lease.OpenExistingAsync(cancellationToken).ConfigureAwait(false);
            transferred = true;
        }
        catch (Exception error) { firstFailure = error; }
        finally
        {
            if (!transferred)
            {
                if (lease is not null)
                {
                    try { await lease.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { firstFailure ??= error; }
                }
                else
                {
                    if (marker is not null)
                        try { await marker.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception error) { firstFailure ??= error; }
                    if (native is not null)
                        try { await native.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception error) { firstFailure ??= error; }
                }
            }
        }
        if (firstFailure is not null) ExceptionDispatchInfo.Capture(firstFailure).Throw();
        return lease!;
    }

    private static InvalidOperationException Held() => new("Established Rules continuity is held.");

    private sealed partial class RetainedLease : RuleOriginalContinuityStoreLease
    {
        private readonly RuleContinuityNativeLease native;
        private readonly RuleContinuityMarkerFileSession marker;
        private readonly ActualAuthority authority;
        private readonly SemaphoreSlim stageGate = new(1, 1);
        private readonly object closeGate = new();
        private int active;
        private int closing;
        private int poisoned;
        private TaskCompletionSource<bool>? activeDrain;
        private Task? closeTask;
        private Exception? firstFailure;
        private RuleContinuityNativeItemReceipt? anchorReceipt;
        private RuleContinuityNativeItemReceipt? keyReceipt;
        private RuleContinuityMarkerAcknowledgement? markerReceipt;
        private RuleContinuityWholeMarker? history;
        private RuleContinuityMarkerOriginal? prospective;

        internal RetainedLease(RuleOriginalContinuityStoreCoordinator owner,
            RuleOriginalContinuityStoreContext context, RuleContinuityNativeLease native,
            RuleContinuityMarkerFileSession marker, ActualAuthority authority)
            : base(owner, context, authority, marker)
        { Owner = owner; this.native = native; this.marker = marker; this.authority = authority; }

        private readonly RuleOriginalPreviewCaptureStoreContext? capturedContext;
        internal RetainedLease(RuleOriginalContinuityStoreCoordinator owner,
            RuleOriginalPreviewCaptureStoreContext context, RuleContinuityNativeLease native,
            RuleContinuityMarkerFileSession marker, ActualAuthority authority)
            : base(owner, context, authority, marker)
        { Owner = owner; capturedContext = context; this.native = native; this.marker = marker; this.authority = authority; }
        private IRetainedRuleOriginalContinuityJournalReader JournalReader => UndoContext?.JournalReader ?? capturedContext?.JournalReader ?? Context.JournalReader;
        private long OriginalHead => UndoContext?.ObservedJournalHeadRevision ?? capturedContext?.ObservedJournalHeadRevision ?? Context.ObservedJournalHeadRevision;
        private string OriginalExecutionId => UndoContext?.OriginalUndo.Request.UndoId ?? capturedContext?.Request.ExecutionId ?? Context.Request.ExecutionId;
        private string OriginalProfile => UndoContext?.OriginalUndo.Request.SourceOriginal.ProfileFingerprint ?? capturedContext?.Request.ProfileFingerprint ?? Context.Request.ProfileFingerprint;
        private string OriginalRequestFingerprint => UndoContext?.OriginalUndo.Sha256 ?? capturedContext?.Request.RequestFingerprint ?? Context.Request.RequestFingerprint;
        private string OriginalEpoch => UndoContext?.OriginalUndo.Request.SourceOriginal.ExpectedDatabaseEpoch ?? capturedContext?.Request.ExpectedDatabaseEpoch ?? Context.Request.ExpectedDatabaseEpoch;
        private long OriginalMinimumHead => UndoContext?.OriginalUndo.Request.SourceOriginal.MinimumJournalHeadRevision ?? capturedContext?.Request.MinimumJournalHeadRevision ?? Context.Request.MinimumJournalHeadRevision;
        private string OriginalRosterSha256 => UndoContext?.OriginalUndo.Sha256 ?? capturedContext?.Request.Capture.Sha256 ?? Context.Request.ExpectedRosterSha256;
        internal RuleOriginalContinuityStoreCoordinator Owner { get; }
        public override bool IsCurrentlyOwned => Volatile.Read(ref closing) == 0 && PhysicalCurrent();
        private bool PhysicalCurrent() => Volatile.Read(ref poisoned) == 0 && native.IsCurrentlyOwned &&
            authority.PhysicalCurrent && (keyReceipt is null || native.OwnsReceipt(keyReceipt));
        private void RequireCurrent()
        { if (!IsCurrentlyOwned) throw Held(); }
        private void Record(Exception error) { Interlocked.CompareExchange(ref firstFailure, error, null); }

        internal Task<bool> OpenExistingAsync(CancellationToken cancellationToken) => Admit(async () =>
        {
            anchorReceipt = RequireNative(await native.ReadExistingAsync(
                RuleContinuityNativeItem.Anchor, CancellationToken.None).ConfigureAwait(false),
                RuleContinuityNativeItem.Anchor, RuleContinuityNativeOperation.ExistingRead);
            keyReceipt = RequireNative(await native.ReadExistingAsync(
                RuleContinuityNativeItem.MarkerKey, CancellationToken.None).ConfigureAwait(false),
                RuleContinuityNativeItem.MarkerKey, RuleContinuityNativeOperation.ExistingRead);
            var read = await marker.ReadExistingAsync(anchorReceipt, keyReceipt,
                CancellationToken.None).ConfigureAwait(false);
            markerReceipt = RequireMarker(read, publication: false);
            history = markerReceipt.Marker;
            var anchor = CopyAnchor(anchorReceipt);
            if (!Matches(history, anchor) || anchor.PublicationPending ||
                anchor.JournalHeadFloor != OriginalHead ||
                anchor.Stage is not (RuleContinuityAnchorStage.Ready or RuleContinuityAnchorStage.LocalOutcomeKnown or RuleContinuityAnchorStage.TerminalPublication) ||
                anchor.Stage == RuleContinuityAnchorStage.Ready && (anchor.Original is not null || history.Originals.Count != 0))
                throw Held();
            foreach (var original in history.Originals)
            {
                if (original.Request.ProfileFingerprint != Owner.Binding.ProfileFingerprint ||
                    original.Request.DatabaseEpoch != Owner.Binding.DatabaseEpoch ||
                    original.Stage is not (RuleContinuityAnchorStage.LocalOutcomeKnown or RuleContinuityAnchorStage.TerminalPublication) ||
                    !IsKnownOriginal(original)) throw Held();
                var observed = await ObserveAsync(original.Request, OriginalHead,
                    history.Originals.Count).ConfigureAwait(false);
                RequireExactFacts(original, observed);
            }
            if (history.Originals.Count >= RuleContinuityWholeMarkerCodec.MaximumOriginals ||
                history.Originals.Any(original => original.Request.ExecutionId == OriginalExecutionId)) throw Held();
            var missing = await JournalReader.ObserveAsync(RequestObservation(),
                CancellationToken.None).ConfigureAwait(false);
            if (missing.Disposition != RuleOriginalExecutionObservationDisposition.OriginalMissingHeld ||
                missing.DatabaseEpoch != Owner.Binding.DatabaseEpoch ||
                missing.JournalHeadRevision != OriginalHead ||
                missing.CompleteJournalRowCount != history.Originals.Count) throw Held();
            if (UndoContext is not null) RequireUndoSourceAndExplicitRetry(history, UndoContext.OriginalUndo);
            prospective = UndoContext is not null ? RuleContinuityWholeMarkerCodec.CaptureOriginalUndo(UndoContext.OriginalUndo,
                RuleContinuityAnchorStage.Prepared, Timestamp(), OriginalHead) : capturedContext is null ? RuleContinuityWholeMarkerCodec.CaptureOriginal(Context.Request, Context.Roster,
                RuleContinuityAnchorStage.Prepared, Timestamp(), RuleOriginalExecutionObservationDisposition.OriginalPending, OriginalHead) :
                RuleContinuityWholeMarkerCodec.CapturePreviewOriginal(capturedContext.Request, RuleContinuityAnchorStage.Prepared,
                    Timestamp(), RuleOriginalExecutionObservationDisposition.OriginalPending, OriginalHead);
            // Version 1 reserves its maximum future local receipt and reason.
            // Version 2 already contains the exact unchanged whole reason and
            // complete capture; it can never add an effect receipt. Capacity is
            // checked before Prepared/SQL reservation. A maximal entry may hold;
            // no old entry is evicted or eligible prefix accepted to make room.
            var prepared = BuildCandidate(prospective, OriginalHead, append: true);
            var futureExpansion = capturedContext is null ? RuleOriginalExecutionCodec.MaximumJsonBytes +
                RuleContinuityWholeMarkerCodec.MaximumHeldReasonUtf8Bytes : 0;
            if (prepared.CanonicalByteCount > RuleContinuityWholeMarkerCodec.MaximumPlaintextBytes - futureExpansion)
                throw Held();
            authority.RetainActualRead(anchorReceipt, anchor, markerReceipt);
            return true;
        }, cancellationToken);

        public override Task<RuleOriginalContinuityStoreCheckpoint> PrepareAsync(CancellationToken cancellationToken) =>
            Admit(async () =>
            {
                if (history is null || prospective is null || history.Header.Stage is not
                    (RuleContinuityAnchorStage.Ready or RuleContinuityAnchorStage.LocalOutcomeKnown or RuleContinuityAnchorStage.TerminalPublication)) throw Held();
                return await PublishAsync(BuildCandidate(prospective, OriginalHead,
                    append: true)).ConfigureAwait(false);
            }, cancellationToken);

        public override Task<RuleOriginalContinuityStoreCheckpoint> ConfirmReservationAsync(
            long acknowledgedJournalHeadRevision, CancellationToken cancellationToken) => Admit(async () =>
        {
            RequireStage(RuleContinuityAnchorStage.Prepared);
            if (acknowledgedJournalHeadRevision <= history!.Header.JournalHeadFloor) throw Held();
            var prior = CurrentOriginal();
            var observed = await ObserveAsync(prior.Request, acknowledgedJournalHeadRevision,
                history.Originals.Count).ConfigureAwait(false);
            if (observed.Disposition != RuleOriginalExecutionObservationDisposition.OriginalPending) throw Held();
            var reserved = RuleContinuityWholeMarkerCodec.CaptureObservedOutcome(prior,
                RuleContinuityAnchorStage.Reserved, Timestamp(), observed);
            return await PublishAsync(BuildCandidate(reserved, acknowledgedJournalHeadRevision,
                append: false)).ConfigureAwait(false);
        }, cancellationToken);

        public override Task<RuleOriginalContinuityStoreCheckpoint> ConfirmEffectsMayStartAsync(
            long acknowledgedJournalHeadRevision, CancellationToken cancellationToken) => Admit(async () =>
        {
            if (capturedContext is not null) throw Held(); // A v2 original has no MayStart/effect lane.
            RequireStage(RuleContinuityAnchorStage.Reserved);
            if (acknowledgedJournalHeadRevision != history!.Header.JournalHeadFloor) throw Held();
            var prior = CurrentOriginal();
            var observed = await ObserveAsync(prior.Request, acknowledgedJournalHeadRevision,
                history.Originals.Count).ConfigureAwait(false);
            if (observed.Disposition != RuleOriginalExecutionObservationDisposition.OriginalPending) throw Held();
            var mayStart = RuleContinuityWholeMarkerCodec.CaptureObservedOutcome(prior,
                RuleContinuityAnchorStage.EffectMayHaveStarted, Timestamp(), observed);
            return await PublishAsync(BuildCandidate(mayStart, acknowledgedJournalHeadRevision,
                append: false)).ConfigureAwait(false);
        }, cancellationToken);

        public override Task<RuleOriginalContinuityStoreCheckpoint> RecordKnownOutcomeAsync(
            RuleOriginalApplyResult knownResult, CancellationToken cancellationToken) => Admit(async () =>
        {
            ArgumentNullException.ThrowIfNull(knownResult);
            if (UndoContext is not null || capturedContext is not null || history is null || history.Header.Stage is not
                    (RuleContinuityAnchorStage.Reserved or RuleContinuityAnchorStage.EffectMayHaveStarted) ||
                knownResult.JournalHeadRevision <= history.Header.JournalHeadFloor ||
                knownResult.Disposition == RuleOriginalApplyDisposition.AcknowledgedLocal &&
                    history.Header.Stage != RuleContinuityAnchorStage.EffectMayHaveStarted) throw Held();
            var original = RuleContinuityWholeMarkerCodec.CaptureLocalOutcome(CurrentOriginal(),
                RuleContinuityAnchorStage.LocalOutcomeKnown, Timestamp(), knownResult);
            var observed = await ObserveAsync(original.Request, knownResult.JournalHeadRevision,
                history.Originals.Count).ConfigureAwait(false);
            RequireExactFacts(original, observed);
            var checkpoint = await PublishAsync(BuildCandidate(original, knownResult.JournalHeadRevision,
                append: false)).ConfigureAwait(false);
            return checkpoint;
        }, cancellationToken);

        public override Task<RuleOriginalContinuityStoreCheckpoint> RecordCapturedPreviewOutcomeAsync(
            RuleOriginalPreviewCaptureResult knownResult, CancellationToken cancellationToken) => Admit(async () =>
        {
            ArgumentNullException.ThrowIfNull(knownResult);
            if (capturedContext is null || history?.Header.Stage != RuleContinuityAnchorStage.Reserved ||
                knownResult.JournalHeadRevision <= history.Header.JournalHeadFloor) throw Held();
            var original = RuleContinuityWholeMarkerCodec.CaptureKnownPreviewOutcome(CurrentOriginal(), Timestamp(), knownResult);
            var observed = await ObserveAsync(original.Request, knownResult.JournalHeadRevision,
                history.Originals.Count).ConfigureAwait(false);
            RequireExactFacts(original, observed);
            return await PublishAsync(BuildCandidate(original, knownResult.JournalHeadRevision, append: false)).ConfigureAwait(false);
        }, cancellationToken);

        private static bool IsKnownOriginal(RuleContinuityMarkerOriginal original) => original.Request.RosterFormatVersion switch
        {
            1 or 4 => original.Disposition is RuleOriginalExecutionObservationDisposition.OriginalHeld or
                RuleOriginalExecutionObservationDisposition.OriginalAcknowledgedLocal,
            2 or 5 => original.Disposition == RuleOriginalExecutionObservationDisposition.OriginalCapturedNoEffect,
            3 => original.Disposition is RuleOriginalExecutionObservationDisposition.OriginalMovesUndoHeld or
                RuleOriginalExecutionObservationDisposition.OriginalMovesUndoAcknowledgedLocal,
            _ => false
        };
        private RuleOriginalExecutionObservationRequest RequestObservation() => new(
            OriginalExecutionId, OriginalProfile, OriginalRequestFingerprint, OriginalRosterSha256,
            OriginalEpoch, OriginalMinimumHead);
        private static RuleOriginalExecutionObservationRequest Observation(RuleContinuityMarkerRequest request) => new(
            request.ExecutionId, request.ProfileFingerprint, request.RequestFingerprint,
            request.RosterSha256, request.DatabaseEpoch, request.MinimumJournalHeadRevision);
        private async Task<RuleOriginalExecutionObservation> ObserveAsync(RuleContinuityMarkerRequest request,
            long actualHead, int completeRows)
        {
            var observed = await JournalReader.ObserveAsync(Observation(request),
                CancellationToken.None).ConfigureAwait(false);
            if (observed.DatabaseEpoch != Owner.Binding.DatabaseEpoch || observed.JournalHeadRevision != actualHead ||
                observed.CompleteJournalRowCount != completeRows) throw Held();
            return observed;
        }
        private static void RequireExactFacts(RuleContinuityMarkerOriginal retained,
            RuleOriginalExecutionObservation actual)
        {
            var captured = RuleContinuityWholeMarkerCodec.CaptureObservedOutcome(retained, retained.Stage,
                retained.RecordedAtUnixMilliseconds, actual, retained.HeldReason);
            if (captured.Disposition != retained.Disposition ||
                !captured.Roster.AsSpan().SequenceEqual(retained.Roster) ||
                (captured.Receipt is null) != (retained.Receipt is null) ||
                captured.Receipt is not null && !captured.Receipt.AsSpan().SequenceEqual(retained.Receipt)) throw Held();
        }
        private long Timestamp() => Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            history is null || history.Originals.Count == 0 ? 0 : history.Originals.Max(x => x.RecordedAtUnixMilliseconds));
        private void RequireStage(RuleContinuityAnchorStage stage)
        { if (history?.Header.Stage != stage || history.Header.PublicationPending ||
            history.Header.CurrentOriginalId != OriginalExecutionId) throw Held(); }
        private RuleContinuityMarkerOriginal CurrentOriginal() => history!.Originals.Single(
            original => original.Request.ExecutionId == OriginalExecutionId);
        private RuleContinuityWholeMarker BuildCandidate(RuleContinuityMarkerOriginal original, long actualHead, bool append)
        {
            var before = history ?? throw Held();
            if (before.Header.Sequence == long.MaxValue || actualHead < before.Header.JournalHeadFloor) throw Held();
            var entries = before.Originals.ToArray();
            if (append)
            {
                if (entries.Length >= RuleContinuityWholeMarkerCodec.MaximumOriginals ||
                    entries.Any(x => x.Request.ExecutionId == original.Request.ExecutionId)) throw Held();
                entries = entries.Append(original).ToArray();
            }
            else
            {
                var index = Array.FindIndex(entries, x => x.Request.ExecutionId == original.Request.ExecutionId);
                if (index < 0 || entries[index].Request != original.Request) throw Held();
                entries[index] = original;
            }
            var proposed = RuleContinuityWholeMarkerCodec.CaptureCarryingArchives(before.Header with
            {
                Sequence = before.Header.Sequence + 1, JournalHeadFloor = actualHead,
                Stage = original.Stage, PublicationPending = false, CurrentOriginalId = original.Request.ExecutionId
            }, entries, before);
            if (!RuleContinuityWholeMarkerCodec.PreservesHistory(before, proposed)) throw Held();
            return proposed;
        }

        private async Task<RuleOriginalContinuityStoreCheckpoint> PublishAsync(
            RuleContinuityWholeMarker proposed)
        {
            RequireCurrent();
            if (history is null || anchorReceipt is null || keyReceipt is null || markerReceipt is null ||
                !marker.OwnsAcknowledgement(markerReceipt) || !native.OwnsReceipt(anchorReceipt) ||
                !RuleContinuityWholeMarkerCodec.PreservesHistory(history, proposed)) throw Held();
            var current = proposed.Originals.Single(x => x.Request.ExecutionId == proposed.Header.CurrentOriginalId);
            var header = proposed.Header;
            var final = new RuleContinuityAnchorData(1, header.AuthorityGeneration, header.Binding,
                header.Sequence, header.JournalHeadFloor, proposed.Sha256, header.MarkerKeyBindingSha256,
                header.Stage, false, new(current.Request.ExecutionId,
                    current.Request.RequestFingerprint, current.Request.RosterSha256));
            if (!RuleContinuityAnchorCodec.TryEncode(final, out var finalEncoded) ||
                !RuleContinuityAnchorCodec.TryEncode(final with { PublicationPending = true }, out var intentEncoded)) throw Held();
            byte[]? intentBytes = null; byte[]? finalBytes = null;
            Exception? publicationFailure = null;
            RuleOriginalContinuityStoreCheckpoint? checkpoint = null;
            try
            {
                // Both finite complete candidates exist before the first native
                // intent write. Intent names the entire proposed whole marker.
                intentBytes = intentEncoded!.CopyUtf8Bytes(); finalBytes = finalEncoded!.CopyUtf8Bytes();
                authority.BeginPublication();
                anchorReceipt = RequireNative(await native.ReplaceExistingAsync(anchorReceipt,
                    intentBytes, CancellationToken.None).ConfigureAwait(false), RuleContinuityNativeItem.Anchor,
                    RuleContinuityNativeOperation.ReplaceExisting);
                var actualIntent = CopyAnchor(anchorReceipt);
                if (actualIntent != intentEncoded.Data) throw Held();
                RequireCurrent();
                var publication = await marker.PublishPendingExistingAsync(markerReceipt, anchorReceipt,
                    keyReceipt, proposed, CancellationToken.None).ConfigureAwait(false);
                markerReceipt = RequireMarker(publication, publication: true);
                if (!markerReceipt.Marker.Bytes.AsSpan().SequenceEqual(proposed.Bytes)) throw Held();
                RequireCurrent();
                anchorReceipt = RequireNative(await native.ReplaceExistingAsync(anchorReceipt,
                    finalBytes, CancellationToken.None).ConfigureAwait(false), RuleContinuityNativeItem.Anchor,
                    RuleContinuityNativeOperation.ReplaceExisting);
                var actual = authority.RetainActualPublication(anchorReceipt, finalEncoded.Data, markerReceipt);
                RequireCurrent();
                history = markerReceipt.Marker;
                checkpoint = RetainActualCheckpoint(actual, markerReceipt);
            }
            catch (Exception error) { publicationFailure = error; Record(error); Interlocked.Exchange(ref poisoned, 1); }
            finally
            {
                if (intentBytes is not null) CryptographicOperations.ZeroMemory(intentBytes);
                if (finalBytes is not null) CryptographicOperations.ZeroMemory(finalBytes);
            }
            if (publicationFailure is not null) ExceptionDispatchInfo.Capture(publicationFailure).Throw();
            return checkpoint!;
        }

        private RuleContinuityNativeItemReceipt RequireNative(RuleContinuityNativeOperationResult result,
            RuleContinuityNativeItem item, RuleContinuityNativeOperation operation)
        {
            if (result.Failure is { } failure) ExceptionDispatchInfo.Capture(failure).Throw();
            if (result.HeldReason is not null || result.Operation != operation || result.Receipt is null ||
                result.Receipt.Item != item || !native.OwnsReceipt(result.Receipt) ||
                (operation == RuleContinuityNativeOperation.ExistingRead ?
                    result.Receipt.Kind != RuleContinuityNativeReceiptKind.ExistingRead ||
                        result.NativeWriteState != RuleContinuityNativeWriteState.NotAttempted :
                    result.Receipt.Kind != RuleContinuityNativeReceiptKind.ReplacedAndReadBack ||
                        result.NativeWriteState != RuleContinuityNativeWriteState.Accepted)) throw Held();
            return result.Receipt;
        }
        private RuleContinuityMarkerAcknowledgement RequireMarker(RuleContinuityMarkerResult result, bool publication)
        {
            if (result.Failure is { } failure) ExceptionDispatchInfo.Capture(failure).Throw();
            if (result.HeldReason is not null || result.Acknowledgement is null ||
                !marker.OwnsAcknowledgement(result.Acknowledgement) ||
                result.WriteState != (publication ? RuleContinuityMarkerWriteState.Accepted : RuleContinuityMarkerWriteState.NotAttempted)) throw Held();
            return result.Acknowledgement;
        }
        private RuleContinuityAnchorData CopyAnchor(RuleContinuityNativeItemReceipt receipt)
        {
            var bytes = native.CopyExistingBytes(receipt);
            try { if (!RuleContinuityAnchorCodec.TryDecode(bytes, out var data) || data!.Binding != Owner.Binding) throw Held(); return data; }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        internal static bool Matches(RuleContinuityWholeMarker marker, RuleContinuityAnchorData anchor)
        {
            var header = marker.Header;
            var original = header.CurrentOriginalId is null ? null : marker.Originals.Single(x => x.Request.ExecutionId == header.CurrentOriginalId);
            var tuple = original is null ? null : new RuleContinuityOriginalData(original.Request.ExecutionId,
                original.Request.RequestFingerprint, original.Request.RosterSha256);
            return anchor.Binding == header.Binding && anchor.AuthorityGeneration == header.AuthorityGeneration &&
                anchor.Sequence == header.Sequence && anchor.JournalHeadFloor == header.JournalHeadFloor &&
                anchor.WholeMarkerSha256 == marker.Sha256 && anchor.MarkerKeyBindingSha256 == header.MarkerKeyBindingSha256 &&
                anchor.Stage == header.Stage && anchor.PublicationPending == header.PublicationPending && anchor.Original == tuple;
        }

        private Task<T> Admit<T>(Func<Task<T>> producer, CancellationToken cancellationToken)
        {
            lock (closeGate)
            {
                cancellationToken.ThrowIfCancellationRequested(); RequireCurrent();
                if (active == 0) activeDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
                checked { active++; }
                try { return RunActualAsync(producer, cancellationToken); }
                catch { CompleteAdmission(); throw; }
            }
        }
        private async Task<T> RunActualAsync<T>(Func<Task<T>> producer, CancellationToken cancellationToken)
        {
            try
            {
                return await native.RunRetainedAsync(async () =>
                {
                    await stageGate.WaitAsync().ConfigureAwait(false);
                    try { RequireCurrent(); return await producer().ConfigureAwait(false); }
                    finally { stageGate.Release(); }
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) { Record(error); Interlocked.Exchange(ref poisoned, 1); throw; }
            finally { lock (closeGate) CompleteAdmission(); }
        }
        private void CompleteAdmission() { if (--active == 0) activeDrain!.TrySetResult(true); }

        public override ValueTask DisposeAsync()
        {
            lock (closeGate)
            {
                Interlocked.Exchange(ref closing, 1);
                return new(closeTask ??= CloseActualAsync(active == 0 ? Task.CompletedTask : activeDrain!.Task));
            }
        }
        private async Task CloseActualAsync(Task drain)
        {
            Exception? failure = null;
            try
            {
                await drain.ConfigureAwait(false);
                failure = Volatile.Read(ref firstFailure);
            }
            catch (Exception error) { failure ??= error; }
            finally
            {
                // No encompassing Apply/SQL settlement is awaited here. Actual
                // marker close follows our producers; native close follows marker.
                try { await marker.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { failure ??= error; }
                try { await authority.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { failure ??= error; }
                try { await native.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { failure ??= error; }
                history = null; prospective = null; markerReceipt = null; anchorReceipt = null; keyReceipt = null;
            }
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    /// <summary>
    /// Private actual checkpoint adapter. Generic public enrollment/restore or
    /// cached observation routes stay unsupported. Only this coordinator can
    /// invoke its actual retained readback path after native and whole-file checks.
    /// </summary>
    private sealed class ActualAuthority(RuleContinuityNativeLease native,
        RuleContinuityMarkerFileSession marker) : RuleContinuityAuthorityLease
    {
        private int closing;
        private int publicationInProgress = 1;
        private RuleContinuityNativeItemReceipt? acknowledgedReceipt;
        private RuleContinuityMarkerAcknowledgement? acknowledgedMarker;
        internal bool PhysicalCurrent => Volatile.Read(ref closing) == 0 && native.IsCurrentlyOwned;
        public override bool IsCurrentlyOwned => PhysicalCurrent && Volatile.Read(ref publicationInProgress) == 0 &&
            native.OwnsReceipt(Volatile.Read(ref acknowledgedReceipt)) &&
            Volatile.Read(ref acknowledgedMarker) is { } actual && marker.OwnsAcknowledgement(actual);
        internal void BeginPublication()
        {
            if (!PhysicalCurrent) throw Held();
            // The old abstract acknowledgement cannot remain current while its
            // lower native/file predecessor is being physically replaced.
            Interlocked.Exchange(ref publicationInProgress, 1);
            RevokeActualAcknowledgement();
        }
        internal RuleContinuityNativeAcknowledgement RetainActualRead(RuleContinuityNativeItemReceipt receipt,
            RuleContinuityAnchorData expected, RuleContinuityMarkerAcknowledgement actualMarker) =>
            Retain(receipt, expected, actualMarker, RuleContinuityNativeAcknowledgementKind.ExistingRead);
        internal RuleContinuityNativeAcknowledgement RetainActualPublication(RuleContinuityNativeItemReceipt receipt,
            RuleContinuityAnchorData expected, RuleContinuityMarkerAcknowledgement actualMarker) =>
            Retain(receipt, expected, actualMarker, RuleContinuityNativeAcknowledgementKind.PublishedAndReadBack);
        private RuleContinuityNativeAcknowledgement Retain(RuleContinuityNativeItemReceipt receipt,
            RuleContinuityAnchorData expected, RuleContinuityMarkerAcknowledgement actualMarker,
            RuleContinuityNativeAcknowledgementKind kind)
        {
            if (!PhysicalCurrent || !native.OwnsReceipt(receipt) || receipt.Item != RuleContinuityNativeItem.Anchor ||
                receipt.Kind != (kind == RuleContinuityNativeAcknowledgementKind.ExistingRead ?
                    RuleContinuityNativeReceiptKind.ExistingRead : RuleContinuityNativeReceiptKind.ReplacedAndReadBack) ||
                !marker.OwnsAcknowledgement(actualMarker)) throw Held();
            var bytes = native.CopyExistingBytes(receipt);
            try
            {
                if (!RuleContinuityAnchorCodec.TryDecode(bytes, out var actual) || actual != expected ||
                    actual!.PublicationPending || !RetainedLease.Matches(actualMarker.Marker, actual) ||
                    !RuleContinuityAnchorCodec.TryEncode(actual, out var encoded)) throw Held();
                acknowledgedReceipt = receipt; acknowledgedMarker = actualMarker;
                Volatile.Write(ref publicationInProgress, 0);
                try { return RetainActualAcknowledgement(kind, encoded!); }
                catch { Interlocked.Exchange(ref publicationInProgress, 1); throw; }
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        private static Task<RuleContinuityAuthorityObservation> Unsupported() => Task.FromResult(
            new RuleContinuityAuthorityObservation(RuleContinuityAuthorityHeldReason.Unsupported, null, null));
        public override Task<RuleContinuityAuthorityObservation> ObserveExistingAsync(CancellationToken cancellationToken) => Unsupported();
        public override Task<RuleContinuityAuthorityObservation> PublishExistingAsync(RuleContinuityNativeAcknowledgement expected,
            RuleContinuityEncodedAnchor proposed, IRuleContinuityMarkerAcknowledgement actualMarker, CancellationToken cancellationToken) => Unsupported();
        public override Task<RuleContinuityAuthorityObservation> EnrollFreshAsync(IRuleFreshProfileCreationReceipt actualCreation,
            IRuleContinuityMarkerAcknowledgement actualInitialMarker, RuleContinuityEncodedAnchor proposed, CancellationToken cancellationToken) => Unsupported();
        public override Task<RuleContinuityAuthorityObservation> FenceSupportedRestoreAsync(RuleContinuityNativeAcknowledgement expected,
            IRuleSupportedRestoreFenceOwner actualRestoreOwner, RuleContinuityEncodedAnchor proposedHeldFence, CancellationToken cancellationToken) => Unsupported();
        public override ValueTask DisposeAsync() { Interlocked.Exchange(ref closing, 1); return ValueTask.CompletedTask; }
    }
}
