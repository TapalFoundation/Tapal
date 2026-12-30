using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

// A distinct real Undo outcome retained by the existing Apply owner and bounded
// ledger. It never reuses an Apply receipt, arms the legacy stack or issues SQL truth.
internal sealed partial class MailRulesApplyResultLedger
{
    internal sealed class OriginalUndoOutcomeSlot
    {
        private readonly MailRulesApplyResultLedger owner;
        internal OriginalUndoOutcomeSlot(MailRulesApplyResultLedger owner,long operation,RuleOriginalEncodedUndo undo)
        {this.owner=owner;OperationId=operation;OriginalUndo=undo;}
        internal long OperationId {get;}
        internal RuleOriginalEncodedUndo OriginalUndo {get;}
        internal RuleOriginalUndoResult? KnownResult;
        internal Exception? FirstFailure;
        internal long Revision=1,ObservedRevision;
        internal bool PhysicalInvocationStarted,NotInvokedKnown,ActualCallerProducerComplete,OwnersSettled;
        internal bool ActualEndProducerJoined,EndAcknowledged,AllOwnerRetirementsAttempted,OwnerRetirementFailed;
        private bool closeRetained;
        internal void RetainActualKnown(RuleOriginalUndoResult actual)
        {
            ArgumentNullException.ThrowIfNull(actual);lock(owner.gate)
            {if(KnownResult is not null)throw new InvalidOperationException("The exact Undo result is already retained.");
             KnownResult=actual;Changed();}
        }
        internal void RecordFirstFailure(Exception error)
        {ArgumentNullException.ThrowIfNull(error);lock(owner.gate){FirstFailure??=error;Changed();}}
        private void Changed(){ObservedRevision=0;Revision=checked(Revision+1);}
        internal void MarkPhysicalInvocationStarted()
        {lock(owner.gate){if(PhysicalInvocationStarted||NotInvokedKnown||OwnersSettled)throw new InvalidOperationException("Undo invocation is already decided.");PhysicalInvocationStarted=true;}}
        internal void MarkNotInvokedBeforePhysicalAdmission()
        {lock(owner.gate){if(PhysicalInvocationStarted||KnownResult is not null)throw new InvalidOperationException("An entered Undo is not a no-call outcome.");NotInvokedKnown=true;}}
        internal void MarkActualCallerProducerComplete(){lock(owner.gate){ActualCallerProducerComplete=true;}}
        internal void RecordOriginalM1Close(bool joined,bool acknowledged,bool attempted,bool failed)
        {lock(owner.gate){if(closeRetained)throw new InvalidOperationException("Undo M1 close is already retained.");
            ActualEndProducerJoined=joined;EndAcknowledged=acknowledged;AllOwnerRetirementsAttempted=attempted;OwnerRetirementFailed=failed;closeRetained=true;Changed();}}
        internal void MarkOwnersSettled(Exception? first=null)
        {lock(owner.gate){FirstFailure??=first;if(!OwnersSettled){OwnersSettled=true;Changed();}}}
    }

    private OriginalUndoOutcomeSlot? TransferToOriginalUndo(OriginalPreparationReservation reservation,RuleOriginalEncodedUndo undo)
    {
        ArgumentNullException.ThrowIfNull(undo);lock(gate)
        {
            if(!byOperation.TryGetValue(reservation.OperationId,out var entry) || !ReferenceEquals(entry.OriginalPreparation,reservation) ||
                !reservation.CompleteBudgetReserved || entry.Receipt is not null || entry.OriginalCapture is not null || entry.OriginalEffect is not null ||
                entry.OriginalUndo is not null || entry.Facts.Count!=0 || entry.Progress.Count!=0 || entry.ProducerSettled ||
                reservation.RequestedFactSlots<undo.MoveGroupCount+1)return null;
            var slot=new OriginalUndoOutcomeSlot(this,reservation.OperationId,undo);entry.OriginalUndo=slot;return slot;
        }
    }
    internal OriginalUndoResultSnapshot? ReadOriginalUndo(long operation)
    {lock(gate)return byOperation.GetValueOrDefault(operation)?.OriginalUndo is { } slot?SnapshotUndo(slot):null;}
    internal IReadOnlyList<OriginalUndoResultSnapshot> ReadOriginalUndos()
    {lock(gate)return Array.AsReadOnly(byOperation.Values.Select(e=>e.OriginalUndo).OfType<OriginalUndoOutcomeSlot>()
        .OrderBy(s=>s.OperationId).Select(SnapshotUndo).ToArray());}
    private static OriginalUndoResultSnapshot SnapshotUndo(OriginalUndoOutcomeSlot slot)=>new(slot.OperationId,slot.Revision,slot.OriginalUndo,
        slot.KnownResult,slot.FirstFailure,slot.PhysicalInvocationStarted,slot.NotInvokedKnown,slot.ActualCallerProducerComplete,slot.OwnersSettled,
        slot.ActualEndProducerJoined,slot.EndAcknowledged,slot.AllOwnerRetirementsAttempted,slot.OwnerRetirementFailed,slot.ObservedRevision==slot.Revision);

    // Only actual complete restore ACK facts, validated before entry, can consume
    // the retained original movement facts. One atomic callback-free decision;
    // Held/uncertain restore leaves all source facts pending for explicit Review.
    internal bool ConsumeOriginalMovesAfterActualUndoAck(OriginalUndoOutcomeSlot slot)
    {
        lock(gate)
        {
            if(!ReferenceEquals(byOperation.GetValueOrDefault(slot.OperationId)?.OriginalUndo,slot) ||
                slot.KnownResult is not {Disposition:RuleOriginalUndoDisposition.AcknowledgedLocal} known)return false;
            var undo=slot.OriginalUndo;var request=undo.Request;
            if(known.UndoId!=request.UndoId || known.SourceExecutionId!=request.SourceOriginal.ExecutionId ||
                known.DatabaseEpoch!=request.SourceOriginal.ExpectedDatabaseEpoch || known.UndoSha256!=undo.Sha256 ||
                known.JournalHeadRevision<request.SourceOriginal.MinimumJournalHeadRevision || known.HeldReason is not null)return false;
            _=RuleOriginalUndoCodec.EncodeReceipt(undo,known.Moves);
            var sourceEntries=byOperation.Values.Where(e=>e.OriginalEffect?.Request.ExecutionId==request.SourceOriginal.ExecutionId).ToArray();
            if(sourceEntries.Length>1)return false;
            if(sourceEntries.Length==0)return true; // Restart history uses the durable source fence, not an invented private fact.
            var source=sourceEntries[0];var original=source.OriginalEffect!;
            if(original.Request.ProfileFingerprint!=request.SourceOriginal.ProfileFingerprint ||
                original.Request.ExpectedDatabaseEpoch!=request.SourceOriginal.ExpectedDatabaseEpoch || original.Roster.Sha256!=request.SourceOriginal.ExpectedRosterSha256 ||
                original.KnownResult is not {Disposition:RuleOriginalApplyDisposition.AcknowledgedLocal} originalKnown)return false;
            var expectedCount=originalKnown.Groups.Sum(g=>g.Actions.Count(a=>a.Kind==RuleApplyActionKind.MoveToFolder));
            var facts=source.Facts.OfType<MailRulesApplyOriginalUndoPublicationFact>().ToArray();
            if(facts.Length!=expectedCount)return false;
            foreach(var plan in request.Moves)
            {
                var chain=facts.Where(f=>f.MessageId==plan.MessageId).ToArray();
                if(chain.Length==0 || chain[0].PreviousFolderId!=plan.RestoreFolder.Id || chain[^1].DestinationFolderId!=plan.CurrentFolder.Id ||
                    chain[^1].CommittedPlacementGeneration!=plan.ExpectedCommittedPlacementGeneration ||
                    chain.Any(f=>f.ExecutionId!=request.SourceOriginal.ExecutionId || f.AccountId!=plan.AccountId ||
                        f.AccountIncarnationId!=request.SourceRosterIdentity.AccountIncarnationId || f.MessageLocalIncarnationToken!=plan.MessageLocalIncarnationToken))return false;
                for(var i=1;i<chain.Length;i++)if(chain[i].PreviousFolderId!=chain[i-1].DestinationFolderId ||
                    chain[i].PreviousPlacementGeneration!=chain[i-1].CommittedPlacementGeneration)return false;
            }
            if(facts.Any(f=>!request.Moves.Any(m=>m.MessageId==f.MessageId)))return false;
            for(var i=0;i<source.Facts.Count;i++)if(source.Facts[i] is MailRulesApplyOriginalUndoPublicationFact)
                source.Progress[i]=MailRulesApplyPublicationProgressKind.Committed;
            InvalidateOriginalEffectObservation(source);return true;
        }
    }

    internal bool RetainOriginalUndoAuditFacts(OriginalUndoOutcomeSlot slot,IReadOnlyList<MailRulesApplyAuditPublicationFact> facts)
    {
        ArgumentNullException.ThrowIfNull(facts);lock(gate)
        {
            if(!byOperation.TryGetValue(slot.OperationId,out var entry) || !ReferenceEquals(entry.OriginalUndo,slot) ||
                !slot.OwnersSettled || !slot.ActualCallerProducerComplete || entry.Facts.Count!=0 ||
                facts.Count>entry.ReservedFactSlots)return false;
            foreach(var fact in facts)ArgumentNullException.ThrowIfNull(fact);
            entry.Facts.AddRange(facts);for(var i=0;i<facts.Count;i++)entry.Progress.Add(MailRulesApplyPublicationProgressKind.Pending);
            entry.ReservedFactSlots-=facts.Count;retainedFactSlots-=entry.ReservedFactSlots;entry.ReservedFactSlots=0;
            InvalidateOriginalEffectObservation(entry);return true;
        }
    }
    internal IReadOnlyList<MailRulesApplyPublicationProgress> ReadOriginalUndoPublications(long operation)
    {lock(gate){if(byOperation.GetValueOrDefault(operation) is not {OriginalUndo:not null} entry)return [];
        return Array.AsReadOnly(entry.Facts.Select((f,i)=>new MailRulesApplyPublicationProgress(i+1,f,entry.Progress[i])).ToArray());}}
    internal bool HoldOriginalUndoObservation(long operation,long revision)
    {lock(gate){if(byOperation.GetValueOrDefault(operation)?.OriginalUndo is not { } slot || slot.Revision!=revision)return false;slot.ObservedRevision=0;return true;}}
    internal bool MarkOriginalUndoObserved(long operation,long revision)
    {lock(gate){if(byOperation.GetValueOrDefault(operation) is not {OriginalUndo:{ } slot} entry || slot.Revision!=revision ||
        slot.KnownResult is null || !slot.OwnersSettled || !slot.ActualCallerProducerComplete || !slot.ActualEndProducerJoined || !slot.EndAcknowledged ||
        !slot.AllOwnerRetirementsAttempted || slot.OwnerRetirementFailed || entry.ReservedFactSlots!=0 ||
        entry.Progress.Any(p=>p!=MailRulesApplyPublicationProgressKind.Committed))return false;slot.ObservedRevision=revision;return true;}}
    internal bool TryRetireObservedOriginalUndo(long operation,long revision)
    {lock(gate){if(!byOperation.TryGetValue(operation,out var entry) || entry.OriginalUndo is not { } slot || entry.OriginalPreparation is not null ||
        slot.KnownResult is null || !slot.OwnersSettled || !slot.ActualCallerProducerComplete || slot.Revision!=revision || slot.ObservedRevision!=revision ||
        entry.ReservedFactSlots!=0 || entry.Progress.Any(p=>p!=MailRulesApplyPublicationProgressKind.Committed))return false;
        retainedFactSlots-=entry.Facts.Count;byOperation.Remove(operation);return true;}}
}

internal sealed record OriginalUndoResultSnapshot(long OperationId,long Revision,RuleOriginalEncodedUndo OriginalUndo,
    RuleOriginalUndoResult? KnownResult,Exception? FirstFailure,bool PhysicalInvocationStarted,bool NotInvokedKnown,
    bool ActualCallerProducerComplete,bool OwnersSettled,bool ActualEndProducerJoined,bool EndAcknowledged,
    bool AllOwnerRetirementsAttempted,bool OwnerRetirementFailed,bool ResultObserved);
