using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

internal static partial class OriginalRulesResultText
{
    internal static OriginalRulesResultCard FromUndo(OriginalUndoResultSnapshot slot)
    {
        var undo=slot.OriginalUndo;var actual=slot.KnownResult;var source=undo.Request.SourceOriginal;
        var exact=actual is not null && actual.UndoId==undo.Request.UndoId && actual.SourceExecutionId==source.ExecutionId &&
            actual.DatabaseEpoch==source.ExpectedDatabaseEpoch && actual.UndoSha256==undo.Sha256 &&
            actual.JournalHeadRevision>source.MinimumJournalHeadRevision;
        try
        {
            if(exact)
            {
                if(actual!.Disposition==RuleOriginalUndoDisposition.AcknowledgedLocal)
                {if(actual.HeldReason is not null)exact=false;else _=RuleOriginalUndoCodec.EncodeReceipt(undo,actual.Moves);}
                else if(actual.Disposition!=RuleOriginalUndoDisposition.HeldAfterReservation || actual.Moves.Count!=0 || string.IsNullOrWhiteSpace(actual.HeldReason))exact=false;
            }
        }
        catch(Exception error) when(error is InvalidDataException or ArgumentException or OverflowException){exact=false;}
        var status=exact?actual!.Disposition==RuleOriginalUndoDisposition.AcknowledgedLocal?"original moves locally restored":"whole original move Undo Held; no restore committed":
            slot.NotInvokedKnown?"restore writer not invoked":"original move Undo outcome unconfirmed";
        var text=new Text();text.Field("Undo ID",undo.Request.UndoId);text.Field("Outcome",status);
        Undo(text,undo,exact?actual!.Moves:null,actual?.HeldReason);
        text.Field("Actual writer entered",slot.PhysicalInvocationStarted);text.Field("Actual caller complete",slot.ActualCallerProducerComplete);
        text.Field("Owner joins / retirement attempts settled",slot.OwnersSettled);text.Field("M1 End producer joined",slot.ActualEndProducerJoined);
        text.Field("M1 End acknowledged",slot.EndAcknowledged);text.Field("All owner retirements attempted",slot.AllOwnerRetirementsAttempted);
        text.Field("Owner retirement failed",slot.OwnerRetirementFailed);text.Field("Earlier source or cleanup failure retained",slot.FirstFailure is not null);
        return new(undo.Request.UndoId,undo.Request.UndoId+" · "+status,text.ToString(),slot.OperationId,slot.Revision,true,exact,false,null)
            {SourceKey=source.ProfileFingerprint+"|"+source.ExpectedDatabaseEpoch+"|"+undo.Request.UndoId,IsOriginalUndo=true};
    }
    private static void Undo(Text text,RuleOriginalEncodedUndo undo,IReadOnlyList<RuleOriginalUndoMoveReceipt>? receipts,string? heldReason)
    {
        var request=undo.Request;text.Field("Source original ID",request.SourceOriginal.ExecutionId);text.Field("Source whole receipt SHA-256",request.SourceReceiptSha256);
        text.Field("Restore scope","Original moves only. Read, flag and label effects remain unchanged.");
        text.Field("Provider delivery","Not established by the local restore/queued result.");
        text.Field("Explicit reviewed prior Held attempt",request.ReviewedPreviousHeldUndoId);text.Field("Held reason",heldReason);
        text.Field("Retry","Pending or unconfirmed attempts cannot replay. A known Held attempt requires a new explicit action and current whole-history reconciliation.");
        foreach(var plan in request.Moves)
        {
            text.Section("Original move group "+plan.OriginalGroupOrdinal);text.Field("Account",plan.AccountId);text.Field("Account incarnation",request.SourceRosterIdentity.AccountIncarnationId);
            text.Field("Message",plan.MessageId);text.Field("Message incarnation",plan.MessageLocalIncarnationToken);
            text.Field("Expected final original placement",plan.ExpectedCommittedPlacementGeneration);text.Field("Provider kind",plan.ProviderKind);
            text.Section("Current folder");Folder(text,plan.CurrentFolder);text.Section("First previous folder to restore");Folder(text,plan.RestoreFolder);
            text.Field("Confirmed current provider ID",plan.ConfirmedProviderLocation?.ProviderMessageId);text.Field("Confirmed UIDVALIDITY",plan.ConfirmedProviderLocation?.UidValidity);
        }
        if(receipts is not null)foreach(var receipt in receipts)
        {
            text.Section("Actual local restore receipt");text.Field("Original group ordinal",receipt.OriginalGroupOrdinal);text.Field("Message",receipt.MessageId);
            text.Field("Message incarnation",receipt.MessageLocalIncarnationToken);text.Field("Account incarnation",receipt.AccountIncarnationId);
            text.Field("Previous folder",receipt.PreviousFolderId);text.Field("Restored folder",receipt.RestoredFolderId);
            text.Field("Previous committed placement",receipt.PreviousPlacementGeneration);text.Field("Fresh restored placement",receipt.RestoredPlacementGeneration);
            text.Field("Queued restore ID",receipt.RestoreOperationId);text.Field("Queued kind",receipt.RestoreOperationKind);
        }
    }
}
