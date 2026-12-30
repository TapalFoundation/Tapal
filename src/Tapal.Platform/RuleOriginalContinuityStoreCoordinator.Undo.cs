using Tapal.Core.Contracts;

namespace Tapal.Platform;

public sealed partial class RuleOriginalContinuityStoreCoordinator
{
    public async Task<RuleOriginalContinuityStoreLease> AcquireUndoAsync(
        RuleOriginalUndoStoreContext context,CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);ArgumentNullException.ThrowIfNull(context.JournalReader);
        var undo=context.OriginalUndo;var source=undo.Request.SourceOriginal;
        if(source.ProfileFingerprint!=Binding.ProfileFingerprint || source.ExpectedDatabaseEpoch!=Binding.DatabaseEpoch ||
            context.ObservedJournalHeadRevision<source.MinimumJournalHeadRevision ||
            !RuleOriginalUndoCodec.TryDecode(undo.Bytes,undo.Sha256,out _))throw Held();
        // The same actual existing native/key/marker owner, not an authority
        // invented from source receipt data. Open reconciles every prior actual
        // SQL row/count/head before testing the explicit retry/source chain.
        return await AcquireActualAsync(null,null,context,cancellationToken).ConfigureAwait(false);
    }

    private sealed partial class RetainedLease
    {
        internal RetainedLease(RuleOriginalContinuityStoreCoordinator owner,RuleOriginalUndoStoreContext context,
            RuleContinuityNativeLease native,RuleContinuityMarkerFileSession marker,ActualAuthority authority)
            :base(owner,context,authority,marker)
        {Owner=owner;this.native=native;this.marker=marker;this.authority=authority;}

        private static void RequireUndoSourceAndExplicitRetry(RuleContinuityWholeMarker history,RuleOriginalEncodedUndo undo)
        {
            var expected=undo.Request.SourceOriginal;
            var source=history.Originals.SingleOrDefault(x=>x.Request.ExecutionId==expected.ExecutionId);
            if(source is null || source.Request.RosterFormatVersion!=1 ||
                source.Disposition!=RuleOriginalExecutionObservationDisposition.OriginalAcknowledgedLocal ||
                source.Request.ProfileFingerprint!=expected.ProfileFingerprint || source.Request.DatabaseEpoch!=expected.ExpectedDatabaseEpoch ||
                source.Request.RequestFingerprint!=expected.RequestFingerprint || source.Request.RosterSha256!=expected.ExpectedRosterSha256 ||
                source.Receipt is null || RuleContinuityWholeMarkerCodec.Hash(source.Receipt)!=undo.Request.SourceReceiptSha256)throw Held();
            RuleOriginalUndoCodec.RequireWholeOriginal(undo,source.Facts);
            var previous=history.Originals.LastOrDefault(x=>x.OriginalUndo?.Request.SourceOriginal.ExecutionId==expected.ExecutionId);
            if(previous is null)
            {if(undo.Request.ReviewedPreviousHeldUndoId is not null)throw Held();}
            else if(previous.Disposition!=RuleOriginalExecutionObservationDisposition.OriginalMovesUndoHeld ||
                previous.Stage is not (RuleContinuityAnchorStage.LocalOutcomeKnown or RuleContinuityAnchorStage.TerminalPublication) ||
                previous.Request.ExecutionId!=undo.Request.ReviewedPreviousHeldUndoId)throw Held();
            // This is reached only after complete actual existing SQL/native/
            // marker reconciliation. Parsed/cached Held is never sufficient.
        }

        public override Task<RuleOriginalContinuityStoreCheckpoint> RecordOriginalUndoOutcomeAsync(
            RuleOriginalUndoResult known,CancellationToken cancellationToken)=>Admit(async()=>
        {
            ArgumentNullException.ThrowIfNull(known);
            if(UndoContext is null || history?.Header.Stage is not (RuleContinuityAnchorStage.Reserved or RuleContinuityAnchorStage.EffectMayHaveStarted) ||
                known.JournalHeadRevision<=history.Header.JournalHeadFloor ||
                known.Disposition==RuleOriginalUndoDisposition.AcknowledgedLocal && history.Header.Stage!=RuleContinuityAnchorStage.EffectMayHaveStarted)throw Held();
            var original=RuleContinuityWholeMarkerCodec.CaptureKnownUndoOutcome(CurrentOriginal(),Timestamp(),known);
            var observed=await ObserveAsync(original.Request,known.JournalHeadRevision,history.Originals.Count).ConfigureAwait(false);
            RequireExactFacts(original,observed);
            return await PublishAsync(BuildCandidate(original,known.JournalHeadRevision,append:false)).ConfigureAwait(false);
        },cancellationToken);
    }
}
