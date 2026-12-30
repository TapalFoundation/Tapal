using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private void RetainOriginalUndoNativeOutcome(OriginalRulesUndoProducer producer)
    {
        // Called immediately after retention from the actual joined writer task,
        // before receipt formatting, audit allocation or observer publication.
        lock(nativeAccessibilityActionGate)
        {
        var capture=producer.Original.NativeOutcome;var actual=producer.Outcome?.KnownResult;
        if(capture is null || actual is null || capture.Closed || !ReferenceEquals(activeNativeRulesOutcome,capture))return;
        var undo=producer.Outcome!.OriginalUndo;var source=undo.Request.SourceOriginal;
        var exact=actual.UndoId==undo.Request.UndoId && actual.SourceExecutionId==source.ExecutionId &&
            actual.DatabaseEpoch==source.ExpectedDatabaseEpoch && actual.UndoSha256==undo.Sha256;
        capture.Outcome=!exact?NativeRulesDomainOutcome.OriginalUndoUnconfirmed:actual.Disposition==RuleOriginalUndoDisposition.AcknowledgedLocal?
            NativeRulesDomainOutcome.OriginalUndoLocalAcknowledged:actual.Disposition==RuleOriginalUndoDisposition.HeldAfterReservation?
            NativeRulesDomainOutcome.OriginalUndoHeld:NativeRulesDomainOutcome.OriginalUndoUnconfirmed;
        capture.ItemCount=exact && actual.Disposition==RuleOriginalUndoDisposition.AcknowledgedLocal?actual.Moves.Count:0;
        capture.HeldCount=exact && actual.Disposition==RuleOriginalUndoDisposition.HeldAfterReservation?undo.MoveGroupCount:0;
        // The actual producer, full receipt validation and final actor
        // publication have not all settled yet. This provisional bit is not
        // a report of a later fault; the finalizer below observes all three.
        capture.ReviewRequired=true;
        }
    }

    private async Task RetainAndPresentOriginalUndoResultAsync(OriginalRulesUndoProducer producer)
    {
        var slot=producer.Outcome!;var actual=slot.KnownResult;
        var audit=new List<MailRulesApplyAuditPublicationFact>();var now=DateTimeOffset.UtcNow;
        var exact=false;
        if(actual is not null)
        {
            var undo=slot.OriginalUndo;var source=undo.Request.SourceOriginal;
            exact=actual.UndoId==undo.Request.UndoId && actual.SourceExecutionId==source.ExecutionId &&
                actual.DatabaseEpoch==source.ExpectedDatabaseEpoch && actual.UndoSha256==undo.Sha256 && actual.JournalHeadRevision>source.MinimumJournalHeadRevision;
            if(exact && actual.Disposition==RuleOriginalUndoDisposition.AcknowledgedLocal)
            {
                if(actual.HeldReason is not null)exact=false;
                else
                {
                    _=RuleOriginalUndoCodec.EncodeReceipt(undo,actual.Moves);
                    if(!mailRulesApplyResultLedger.ConsumeOriginalMovesAfterActualUndoAck(slot))
                        producer.RecordFailure(new InvalidDataException("Exact original movement fact consumption requires review."));
                    foreach(var receipt in actual.Moves)audit.Add(MailRulesApplyAuditPublicationFact.Create(now,"user","rules.original.move.undo.local",
                        $"{actual.SourceExecutionId}:{receipt.MessageId}"));
                }
            }
            else if(exact && (actual.Disposition!=RuleOriginalUndoDisposition.HeldAfterReservation || actual.Moves.Count!=0 || string.IsNullOrWhiteSpace(actual.HeldReason)))exact=false;
        }
        audit.Add(MailRulesApplyAuditPublicationFact.Create(now,"user",exact && actual?.Disposition==RuleOriginalUndoDisposition.AcknowledgedLocal?
            "rules.original.undo.local.acknowledged":exact?"rules.original.undo.held":"rules.original.undo.unconfirmed",slot.OriginalUndo.Request.UndoId));
        // Retain facts privately after the actual producer/owners/End join.
        // Refused or faulty presentation cannot erase known SQL truth or replay.
        if(slot.OwnersSettled && slot.ActualCallerProducerComplete)
            if(!mailRulesApplyResultLedger.RetainOriginalUndoAuditFacts(slot,Array.AsReadOnly(audit.ToArray())))
                producer.RecordFailure(new InvalidOperationException("The whole Undo audit reservation requires review."));
        var original=producer.Original;
        bool Owns()=>OwnsOriginalRulesUndoPublication(original);
        var native=original.NativeOutcome;
        lock(nativeAccessibilityActionGate)
        {
            if(native is not null && !native.Closed && ReferenceEquals(activeNativeRulesOutcome,native))
            {
                native.Outcome=!exact?NativeRulesDomainOutcome.OriginalUndoUnconfirmed:actual!.Disposition==RuleOriginalUndoDisposition.AcknowledgedLocal?
                    NativeRulesDomainOutcome.OriginalUndoLocalAcknowledged:NativeRulesDomainOutcome.OriginalUndoHeld;
                native.ItemCount=exact && actual?.Disposition==RuleOriginalUndoDisposition.AcknowledgedLocal?actual.Moves.Count:0;
                native.HeldCount=exact && actual?.Disposition==RuleOriginalUndoDisposition.HeldAfterReservation?slot.OriginalUndo.MoveGroupCount:0;
                // Preserve uncertainty while the actual final actor turn is
                // pending; normal user Review is distinct from interruption.
                native.ReviewRequired=true;
            }
        }
        // M1 uncertainty remains separately visible; no result callback runs
        // before the exact real End producer and all owner attempts settle.
        if(producer.CloseReceipt?.ActualEndProducerJoined!=true || producer.CloseReceipt.AllOwnerRetirementsAttempted!=true)return;
        try
        {
        var presented=await PublishOriginalRulesResultStepAsync(()=>
        {
            if(!Owns())return false;
            foreach(var publication in mailRulesApplyResultLedger.ReadOriginalUndoPublications(slot.OperationId))
            {
                if(!Owns())return false;
                if(!mailRulesApplyResultLedger.TryClaim(slot.OperationId,publication.Sequence,out var fact))continue;
                var committed=false;
                try{committed=fact is MailRulesApplyAuditPublicationFact auditFact &&
                    PublishOriginalRulesEffectAudit(auditFact,Owns);}
                finally{mailRulesApplyResultLedger.Complete(slot.OperationId,publication.Sequence,committed);}
                if(!committed || !Owns())return false;
            }
            return SetOriginalRulesResultCards(BuildOriginalRulesResultCards(),exact && actual?.Disposition==RuleOriginalUndoDisposition.AcknowledgedLocal?
                $"Restored all {actual.Moves.Count} original move group(s) locally. Read, flag and label effects remain; provider delivery is unconfirmed.":
                exact?"The whole original move Undo is known Held. Review this exact attempt before an explicit retry.":
                "The original move Undo outcome is unconfirmed. Review this same attempt; no restore replay is granted.",Owns);
        });
        FinalizeOriginalUndoNativeInterruption(producer,exact,presented);
        }
        catch(Exception error)
        {
            // Record A before any later diagnostic/ledger attempt. The
            // producer's private first-error assignment precedes its fallible
            // ledger revision; a failed diagnostic cannot replace earlier A.
            try{producer.RecordFailure(error);}catch(Exception){/* Preserve A. */}
            try{MarkOriginalUndoNativeInterruption(producer);}catch(Exception){/* Preserve A. */}
            ExceptionDispatchInfo.Capture(producer.FirstFailure??error).Throw();
            throw;
        }
    }

    private void FinalizeOriginalUndoNativeInterruption(OriginalRulesUndoProducer producer,
        bool exactSourceValidated,bool presentationCompleted)
    {
        var slot=producer.Outcome;
        // Only joined actual facts decide this final interruption bit. A
        // normal explicit user Review remains required in the separate card
        // ledger even when the native attempt has no real interruption.
        var interrupted=!exactSourceValidated || !presentationCompleted || slot is null ||
            producer.FirstFailure is not null || slot.FirstFailure is not null ||
            !slot.OwnersSettled || !slot.ActualCallerProducerComplete ||
            !slot.ActualEndProducerJoined || !slot.EndAcknowledged ||
            !slot.AllOwnerRetirementsAttempted || slot.OwnerRetirementFailed ||
            producer.CloseReceipt?.ApplyLeaseRetained!=true;
        lock(nativeAccessibilityActionGate)
        {
            var sink=producer.Original.NativeOutcome;
            if(sink is null || sink.Closed || !ReferenceEquals(activeNativeRulesOutcome,sink))return;
            // Known domain/counts were retained before callbacks. Later
            // ObservedCore/runner faults may still monotonically require review.
            sink.ReviewRequired=interrupted;
        }
    }

    private void MarkOriginalUndoNativeInterruption(OriginalRulesUndoProducer producer)
    {
        lock(nativeAccessibilityActionGate)
        {
            var sink=producer.Original.NativeOutcome;
            if(sink is not null && !sink.Closed && ReferenceEquals(activeNativeRulesOutcome,sink))
                sink.ReviewRequired=true;
        }
    }
}
