using System.Security.Cryptography;
using Tapal.Core.Contracts;
using static Tapal.Platform.RuleContinuityMarkerFileSession;

namespace Tapal.Platform;

public static partial class RuleContinuityWholeMarkerCodec
{
    public static RuleContinuityMarkerOriginal CaptureOriginalUndo(RuleOriginalEncodedUndo undo,
        RuleContinuityAnchorStage stage,long timestamp,long head)
    {
        ArgumentNullException.ThrowIfNull(undo);var request=undo.Request;var source=request.SourceOriginal;var identity=request.SourceRosterIdentity;
        var header=new RuleContinuityMarkerRequest(request.UndoId,source.ProfileFingerprint,undo.Sha256,
            identity.DocumentGeneration,identity.DocumentFingerprint,identity.AccountId,identity.AccountIncarnationId,
            undo.Sha256,source.ExpectedDatabaseEpoch,source.MinimumJournalHeadRevision,undo.MoveGroupCount){RosterFormatVersion=3};
        var bytes=MarkerResourceContext.ProduceBuffer(() => undo.CopyBytes());try{return ValidateUndoOriginal(header,stage,timestamp,RuleOriginalExecutionObservationDisposition.OriginalPending,head,null,bytes,null);} catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
        finally{MarkerResourceContext.ZeroMemory(bytes);}
    }
    public static RuleContinuityMarkerOriginal CaptureKnownUndoOutcome(RuleContinuityMarkerOriginal prior,
        long timestamp,RuleOriginalUndoResult actual)
    {
        ArgumentNullException.ThrowIfNull(prior);ArgumentNullException.ThrowIfNull(actual);
        var undo=prior.OriginalUndo??throw Invalid();var source=undo.Request.SourceOriginal;
        if(actual.UndoId!=undo.Request.UndoId || actual.SourceExecutionId!=source.ExecutionId || actual.DatabaseEpoch!=source.ExpectedDatabaseEpoch || actual.UndoSha256!=undo.Sha256)throw Invalid();
        byte[]? receipt=null;
        try
        {
            RuleOriginalExecutionObservationDisposition disposition;
            if(actual.Disposition==RuleOriginalUndoDisposition.AcknowledgedLocal)
            {receipt=MarkerResourceContext.ProduceBuffer(() => RuleOriginalUndoCodec.EncodeReceipt(undo,actual.Moves).CopyBytes());disposition=RuleOriginalExecutionObservationDisposition.OriginalMovesUndoAcknowledgedLocal;}
            else if(actual.Disposition==RuleOriginalUndoDisposition.HeldAfterReservation && actual.Moves.Count==0)
            disposition=RuleOriginalExecutionObservationDisposition.OriginalMovesUndoHeld;
            else throw Invalid();
            return ValidateUndoOriginal(prior.Request,RuleContinuityAnchorStage.LocalOutcomeKnown,timestamp,disposition,
                actual.JournalHeadRevision,actual.HeldReason,prior.Roster,receipt);
        } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
        finally{if(receipt is not null)MarkerResourceContext.ZeroMemory(receipt);}
    }
    private static RuleContinuityMarkerOriginal ValidateUndoOriginal(RuleContinuityMarkerRequest request,
        RuleContinuityAnchorStage stage,long timestamp,RuleOriginalExecutionObservationDisposition disposition,long head,
        string? reason,byte[] roster,byte[]? receipt)
    {
        if(request.RosterFormatVersion!=3 || !Hex(request.ExecutionId,32) || !Hex(request.ProfileFingerprint,64) ||
            !Hex(request.RequestFingerprint,64) || request.RequestFingerprint!=request.RosterSha256 ||
            !Hex(request.DatabaseEpoch,32) || head<request.MinimumJournalHeadRevision || timestamp<0 ||
            request.CompletePreviewGroupCount is <1 or >256 ||
            stage is not (RuleContinuityAnchorStage.Prepared or RuleContinuityAnchorStage.Reserved or RuleContinuityAnchorStage.EffectMayHaveStarted or
            RuleContinuityAnchorStage.LocalOutcomeKnown or RuleContinuityAnchorStage.TerminalPublication or RuleContinuityAnchorStage.SupportedRestoreHeld) ||
            !RuleOriginalUndoCodec.TryDecode(Array.AsReadOnly(roster),request.RosterSha256,out var decoded))throw Invalid();
        var undo=decoded!;var value=undo.Request;
        if(value.UndoId!=request.ExecutionId || value.SourceOriginal.ProfileFingerprint!=request.ProfileFingerprint ||
            value.SourceOriginal.ExpectedDatabaseEpoch!=request.DatabaseEpoch || value.SourceOriginal.MinimumJournalHeadRevision!=request.MinimumJournalHeadRevision ||
            value.SourceRosterIdentity.DocumentGeneration!=request.DocumentGeneration || value.SourceRosterIdentity.DocumentFingerprint!=request.DocumentFingerprint ||
            value.SourceRosterIdentity.AccountId!=request.AccountId || value.SourceRosterIdentity.AccountIncarnationId!=request.AccountIncarnationId || undo.MoveGroupCount!=request.CompletePreviewGroupCount)throw Invalid();
        if(disposition==RuleOriginalExecutionObservationDisposition.OriginalPending)
        {if(receipt is not null || reason is not null || stage is RuleContinuityAnchorStage.LocalOutcomeKnown or RuleContinuityAnchorStage.TerminalPublication)throw Invalid();}
        else if(disposition==RuleOriginalExecutionObservationDisposition.OriginalMovesUndoHeld)
        {if(receipt is not null || string.IsNullOrWhiteSpace(reason) || Utf8.GetByteCount(reason)>MaximumHeldReasonUtf8Bytes || reason.IndexOf('\0')>=0 ||
                stage is not (RuleContinuityAnchorStage.LocalOutcomeKnown or RuleContinuityAnchorStage.TerminalPublication or RuleContinuityAnchorStage.SupportedRestoreHeld))throw Invalid();}
        else if(disposition==RuleOriginalExecutionObservationDisposition.OriginalMovesUndoAcknowledgedLocal)
        {if(receipt is null || reason is not null || !RuleOriginalUndoCodec.TryDecodeReceipt(undo,Array.AsReadOnly(receipt),Hash(receipt),out _) ||
                stage is not (RuleContinuityAnchorStage.LocalOutcomeKnown or RuleContinuityAnchorStage.TerminalPublication or RuleContinuityAnchorStage.SupportedRestoreHeld))throw Invalid();}
        else throw Invalid();
        return new(request,stage,timestamp,disposition,head,reason,MarkerResourceContext.ProduceBuffer(() => (byte[])roster.Clone()),receipt is null?null:MarkerResourceContext.ProduceBuffer(() => (byte[])receipt.Clone()),null,null,undo);
    }

    // Full-history data consistency. These comparisons alone never grant Undo;
    // the actual retained coordinator must reconcile every entry/count/head and
    // current account/row/placement before a separate restore transaction.
    private static void RequireCompleteUndoHistory(IReadOnlyList<RuleContinuityMarkerOriginal> history)
    {
        var last=new Dictionary<string,RuleContinuityMarkerOriginal>(StringComparer.Ordinal);
        for(var i=0;i<history.Count;i++)
        {
            var entry=history[i];if(entry.OriginalUndo is not { } undo)continue;
            var request=undo.Request;
            var source=history.Take(i).SingleOrDefault(x=>x.Request.ExecutionId==request.SourceOriginal.ExecutionId);
            if(source is null || source.Request.RosterFormatVersion!=1 || source.Disposition!=RuleOriginalExecutionObservationDisposition.OriginalAcknowledgedLocal ||
                source.Request.ProfileFingerprint!=request.SourceOriginal.ProfileFingerprint || source.Request.RequestFingerprint!=request.SourceOriginal.RequestFingerprint ||
                source.Request.DatabaseEpoch!=request.SourceOriginal.ExpectedDatabaseEpoch || source.Request.RosterSha256!=request.SourceOriginal.ExpectedRosterSha256 ||
                source.Receipt is null || Hash(source.Receipt)!=request.SourceReceiptSha256)throw Invalid();
            RuleOriginalUndoCodec.RequireWholeOriginal(undo,source.Facts);
            if(last.TryGetValue(source.Request.ExecutionId,out var previous))
            {
                if(previous.Disposition!=RuleOriginalExecutionObservationDisposition.OriginalMovesUndoHeld ||
                    request.ReviewedPreviousHeldUndoId!=previous.Request.ExecutionId)throw Invalid();
            }
            else if(request.ReviewedPreviousHeldUndoId is not null)throw Invalid();
            last[source.Request.ExecutionId]=entry;
        }
    }
}
