using System.Runtime.ExceptionServices;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private AsyncRelayCommand? undoOriginalRulesMovesCommand;
    public IAsyncRelayCommand UndoOriginalMailRulesMovesCommand => undoOriginalRulesMovesCommand ??= new(UndoSelectedOriginalMailRulesMovesAsync,CanUndoSelectedOriginalRulesMoves);
    public bool CanUndoOriginalMailRulesMoves => CanUndoSelectedOriginalRulesMoves();

    private sealed record OriginalRulesUndoCapture(MailRulesApplyOperationLease Operation,string UndoId,
        OriginalRulesResultCard Card,long ResultIntent,long StorageRevision,SelectedAccountFlight AccountFlight,
        RuleOriginalUndoSourceRequest Source,IRuleOriginalUndoContinuityIssuer Issuer,RuleContinuityProfileBinding Binding,
        NativeRulesOutcomeCapture? NativeOutcome);
    private sealed class OriginalRulesUndoProducer(MainWindowViewModel owner,OriginalRulesUndoCapture original)
    {
        internal MainWindowViewModel Owner {get;}=owner;
        internal OriginalRulesUndoCapture Original {get;}=original;
        internal IQueueCreationIdentityAdmission? AccountWriter;
        internal IDisposable? AccountOperation;
        internal Task<RuleOriginalUndoPreparation>? Preparation;
        internal Task<RuleOriginalUndoResult>? ActualWriter,Child;
        internal Task<OriginalMailRulesCloseSettlement>? Close;
        internal OriginalMailRulesCloseSettlement? CloseReceipt;
        internal MailRulesApplyResultLedger.OriginalUndoOutcomeSlot? Outcome;
        internal Exception? FirstFailure;
        internal bool PhysicalInvocationStarted,KnownNotInvoked;
        private readonly object knownGate=new();
        internal void RecordFailure(Exception error)
        {Interlocked.CompareExchange(ref FirstFailure,error,null);Outcome?.RecordFirstFailure(Volatile.Read(ref FirstFailure)!);}
        internal void RetainKnown(RuleOriginalUndoResult actual)
        {
            lock(knownGate)
            {
                var slot=Outcome??throw new InvalidOperationException("The whole Undo result was not retained before launch.");
                if(slot.KnownResult is null)slot.RetainActualKnown(actual);
                else if(!ReferenceEquals(slot.KnownResult,actual))throw new InvalidDataException("The same actual Undo writer returned another result.");
            }
        }
    }
    private OriginalRulesUndoProducer? lastOriginalRulesUndoProducer;

    // A verified closed history/readback is UI eligibility only. The actual
    // writer separately acquires the current bound native/marker/Data owners.
    private bool TryGetReviewedOriginalUndoSource(out RuleOriginalHistoryEntry? source,out string? previousHeld)
    {
        source=null;previousHeld=null;
        if(disposed || originalRulesResultReviewHeld!=0 || reviewedOriginalResultStorageRevision!=originalRulesResultStorageRevision ||
            originalRulesLatestHistoryReadHeld || selectedOriginalRulesResult is not { } card ||
            retainedOriginalRulesHistory is not {CompleteLocalListing:true,ContinuityVerified:true} history ||
            originalRulesContinuityIssuer is not IRuleOriginalUndoContinuityIssuer issuer || history.DatabaseEpoch!=issuer.Binding.DatabaseEpoch)return false;
        var selected=history.Originals.Where(row=>OriginalRulesResultText.HistoryKey(row)==card.SourceKey).Take(2).ToArray();
        if(selected.Length!=1 || selected[0].DatabaseEpoch!=issuer.Binding.DatabaseEpoch || selected[0].ProfileFingerprint!=issuer.Binding.ProfileFingerprint)return false;
        var row=selected[0];
        if(row.RosterFormatVersion==3)
        {
            if(row.Disposition!=RuleOriginalExecutionObservationDisposition.OriginalMovesUndoHeld || row.OriginalUndo is not { } prior)return false;
            previousHeld=row.ExecutionId;
            var matches=history.Originals.Where(x=>x.ExecutionId==prior.Request.SourceOriginal.ExecutionId &&
                x.ProfileFingerprint==row.ProfileFingerprint && x.DatabaseEpoch==row.DatabaseEpoch).Take(2).ToArray();
            if(matches.Length!=1)return false;source=matches[0];
        }
        else source=row;
        if(source.RosterFormatVersion!=1 || source.Disposition!=RuleOriginalExecutionObservationDisposition.OriginalAcknowledgedLocal ||
            source.EffectFacts is not { } facts || facts.HeldSources.Count!=0 || !facts.Groups.Any(g=>g.Actions.Any(a=>a.Kind==RuleApplyActionKind.MoveToFolder)) ||
            selectedAccount?.Id!=facts.RosterIdentity.AccountId)return false;
        var originalSource=source;var heldId=previousHeld;
        var attempts=history.Originals.Where(x=>x.OriginalUndo?.Request.SourceOriginal.ExecutionId==originalSource.ExecutionId &&
            x.ProfileFingerprint==originalSource.ProfileFingerprint && x.DatabaseEpoch==originalSource.DatabaseEpoch).ToArray();
        if(previousHeld is null)return attempts.Length==0;
        // Only the explicitly selected/reviewed last known Held attempt can be
        // named by a later explicit retry. A cached source card does not pick it.
        return attempts.Count(x=>x.ExecutionId==heldId && x.Disposition==RuleOriginalExecutionObservationDisposition.OriginalMovesUndoHeld)==1 &&
            !attempts.Any(x=>x.OriginalUndo?.Request.ReviewedPreviousHeldUndoId==heldId) &&
            !attempts.Any(x=>x.Disposition is RuleOriginalExecutionObservationDisposition.OriginalPending or RuleOriginalExecutionObservationDisposition.OriginalMovesUndoAcknowledgedLocal);
    }
    private bool CanUndoSelectedOriginalRulesMoves()=>TryGetReviewedOriginalUndoSource(out _,out _);
    private void NotifyOriginalRulesUndoAvailability(SelectedAccountFlight? flight=null,Func<bool>? continuation=null)
    {
        bool Owns()=>MayContinueSelectedAccountFlight(flight) && continuation?.Invoke()!=false;
        if(!Owns())return;OnPropertyChanged(nameof(CanUndoOriginalMailRulesMoves));if(!Owns())return;
        undoOriginalRulesMovesCommand?.NotifyCanExecuteChanged();
    }


    private OriginalRulesUndoCapture CaptureOriginalRulesUndoCaller(MailRulesApplyOperationLease operation,NativeRulesOutcomeCapture? native)
    {
        if(!OwnsOriginalRulesApplyLease(operation) || !CanInvokeOriginalRulesReviewedResultAction() || !TryGetReviewedOriginalUndoSource(out var row,out var previous))
            throw new InvalidOperationException("Review the exact original move result before explicit Undo.");
        var card=selectedOriginalRulesResult!;var facts=row!.EffectFacts!;
        var roster=RuleOriginalExecutionCodec.EncodeRoster(facts.RosterIdentity.DocumentGeneration,facts.RosterIdentity.DocumentFingerprint,
            facts.RosterIdentity.AccountIncarnationId,Array.AsReadOnly(facts.Groups.Select(g=>new RuleApplyMessagePlan(g.Message,g.SourceFolder,g.ProviderKind,g.Actions,g.CreationIdentity)).ToArray()),[]);
        var receipt=RuleOriginalExecutionCodec.EncodeAcknowledgedReceipt(row.ExecutionId,roster,facts.Receipts);
        if(roster.Sha256!=row.RosterSha256)throw new InvalidDataException("The whole original roster is not exact.");
        var undoId=Guid.NewGuid().ToString("N");
        var source=new RuleOriginalUndoSourceRequest(undoId,new(row.ExecutionId,row.ProfileFingerprint,row.RequestFingerprint,row.RosterSha256,
            row.DatabaseEpoch,row.MinimumOriginalJournalHeadRevision??0),facts.RosterIdentity,receipt.Sha256,previous);
        var issuer=(IRuleOriginalUndoContinuityIssuer)originalRulesContinuityIssuer!;
        var reservation=mailRulesApplyResultLedger.TryReserveOriginalPreparation(operation.Id);
        if(reservation is null)throw new InvalidOperationException("Original Undo result capacity is held.");
        operation.OriginalPreparation=reservation;
        var count=facts.Groups.Count(g=>g.Actions.Any(a=>a.Kind==RuleApplyActionKind.MoveToFolder));
        if(!reservation.TryReserveCompleteFactBudget(checked(count+1)))throw new InvalidOperationException("The whole Undo result budget is held; no move prefix is admitted.");
        return new(operation,undoId,card,originalRulesResultIntent,originalRulesResultStorageRevision,CaptureSelectedAccountFlight(),source,issuer,issuer.Binding,native);
    }
    private bool OwnsOriginalRulesUndoCaller(OriginalRulesUndoCapture original)=>OwnsOriginalRulesApplyLease(original.Operation) &&
        original.ResultIntent==originalRulesResultIntent && original.StorageRevision==originalRulesResultStorageRevision &&
        ReferenceEquals(selectedOriginalRulesResult,original.Card) && OwnsSelectedAccountFlight(original.AccountFlight) &&
        ReferenceEquals(originalRulesContinuityIssuer,original.Issuer) && original.Issuer.Binding==original.Binding;

    private bool OwnsOriginalRulesUndoPublication(OriginalRulesUndoCapture original)=>OwnsOriginalRulesApplyLease(original.Operation) &&
        original.ResultIntent==originalRulesResultIntent && OwnsSelectedAccountFlight(original.AccountFlight) &&
        ReferenceEquals(originalRulesContinuityIssuer,original.Issuer) && original.Issuer.Binding==original.Binding;

    // Required pending native wrapper conveys this closure and the same exact
    // sink under its already admitted Apply lease, before admission callbacks.
    private Func<Task> CaptureOriginalRulesUndoNativeAction(MailRulesApplyOperationLease operation,NativeRulesOutcomeCapture outcome)
    {var original=CaptureOriginalRulesUndoCaller(operation,outcome);return ()=>RunOriginalRulesUndoCallerCoreAsync(operation,original);}

    private async Task UndoSelectedOriginalMailRulesMovesAsync()
    {
        if(!CanUndoSelectedOriginalRulesMoves() || !TryBeginMailRulesAction())return;
        MailRulesApplyOperationLease? operation=null;Exception? first=null;
        try
        {operation=BeginMailRulesApplyOperation();var original=CaptureOriginalRulesUndoCaller(operation,null);await RunOriginalRulesUndoCallerCoreAsync(operation,original);}
        catch(Exception error){first=error;}
        finally
        {try{operation?.Dispose();}catch(Exception error){first??=error;}try{mailRulesActionGate.Release();}catch(Exception error){first??=error;}}
        if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();
    }

    private async Task RunOriginalRulesUndoCallerCoreAsync(MailRulesApplyOperationLease operation,OriginalRulesUndoCapture original)
    {
        if(!ReferenceEquals(operation,original.Operation))throw new InvalidOperationException("Undo has a different Apply owner.");
        var producer=new OriginalRulesUndoProducer(this,original);lock(mailRulesApplyOperationGate)lastOriginalRulesUndoProducer=producer;
        RuleOriginalUndoPreparation? prepared=null;
        try
        {
            if(!await ProbeOriginalUndoCallerAsync(original))return;
            var selected=await accountConfigurationStore.CaptureCurrentSelectionAsync(original.Source.SourceRosterIdentity.AccountId,CancellationToken.None);
            if(!await ProbeOriginalUndoCallerAsync(original))return;
            producer.AccountWriter=await accountConfigurationStore.AcquireSameSelectedAdmissionAsync(selected,CancellationToken.None);
            if(producer.AccountWriter.Identity!=selected.Identity || producer.AccountWriter.Identity.AccountIncarnationId!=original.Source.SourceRosterIdentity.AccountIncarnationId)
                throw new InvalidOperationException("Undo current account differs from the exact original lifetime.");
            try
            {
                _=await PublishOriginalRulesResultStepAsync(()=>
                {
                    if(!OwnsOriginalRulesUndoCaller(original) || !CanInvokeOriginalRulesReviewedResultAction())return false;
                    producer.Preparation=commandService.PrepareOriginalMailRuleUndoAsync(original.Source,producer.AccountWriter,CancellationToken.None);
                    return true;
                });
            }
            catch(Exception error){producer.RecordFailure(error);}
            finally{if(producer.Preparation is not null)try{prepared=await producer.Preparation;}catch(Exception error){producer.RecordFailure(error);}}
            if(prepared?.CompleteCurrentRoutes!=true || prepared.OriginalUndo is not { } undo ||
                !await ProbeOriginalUndoCallerAsync(original))
            {
                if(producer.FirstFailure is null)await PublishOriginalUndoHeldBeforeWriterAsync(original,prepared?.HeldReason??"The whole current restore source is held; no restore writer was invoked.");
                return;
            }
            producer.AccountOperation=((IRetainedQueueCreationIdentityIssuer)accountConfigurationStore).RetainOperation(producer.AccountWriter,original.Source.SourceRosterIdentity.AccountId);
            producer.Outcome=operation.OriginalPreparation?.TransferToOriginalUndo(undo)??throw new InvalidOperationException("Whole Undo slot transfer was refused before writer launch.");
            await RunHistoricalMailOwnershipMutationAsync(async historical=>
            {
                try
                {
                    producer.Child=historical.InvokeAsync(()=>RunOriginalUndoStoreWriterAsync(producer),source:
                        new HistoricalMutationEffectSource("RulesOriginalUndo",original.Source.SourceRosterIdentity.AccountId,null,
                            "Undo original moves only",OperationId:original.UndoId));
                    await producer.Child;
                }
                catch(HistoricalMutationNotInvokedException error){producer.KnownNotInvoked=!producer.PhysicalInvocationStarted;producer.RecordFailure(error);}
                catch(Exception error){producer.RecordFailure(error);}
                finally
                {
                    try
                    {
                        producer.Close=CloseOriginalMailRulesOwnersBeforePublicationAsync(operation,historical,producer.Child,
                            producer.AccountOperation,producer.AccountWriter,null,null,producer.FirstFailure);
                        producer.AccountOperation=null;producer.AccountWriter=null;
                        producer.CloseReceipt=await producer.Close;
                        if(producer.CloseReceipt.FirstFailure is { } error)producer.RecordFailure(error);
                        producer.Outcome.RecordOriginalM1Close(producer.CloseReceipt.ActualEndProducerJoined,producer.CloseReceipt.IsEndAcknowledged,
                            producer.CloseReceipt.AllOwnerRetirementsAttempted,producer.CloseReceipt.OwnerRetirementFailed);
                        if(producer.CloseReceipt.ActualEndProducerJoined && producer.CloseReceipt.AllOwnerRetirementsAttempted)
                            producer.Outcome.MarkOwnersSettled(producer.FirstFailure);
                    }
                    catch(Exception error){producer.RecordFailure(error);}
                }
            });
        }
        catch(HistoricalMutationNotInvokedException error){producer.KnownNotInvoked=!producer.PhysicalInvocationStarted;producer.RecordFailure(error);}
        catch(Exception error){producer.RecordFailure(error);}
        finally
        {
            if(producer.Preparation is not null)try{await producer.Preparation;}catch(Exception error){producer.RecordFailure(error);}
            if(producer.Child is not null)try{await producer.Child;}catch(Exception error){producer.RecordFailure(error);}
            await JoinOriginalUndoActualWriterAsync(producer);
            if(producer.Close is not null)try{producer.CloseReceipt=await producer.Close;}catch(Exception error){producer.RecordFailure(error);}
            var account=producer.AccountOperation;producer.AccountOperation=null;try{account?.Dispose();}catch(Exception error){producer.RecordFailure(error);}
            var writer=producer.AccountWriter;producer.AccountWriter=null;if(writer is not null)try{await writer.DisposeAsync();}catch(Exception error){producer.RecordFailure(error);}
            if(producer.Outcome is { } slot)
            {
                try{if(producer.KnownNotInvoked && !producer.PhysicalInvocationStarted)slot.MarkNotInvokedBeforePhysicalAdmission();slot.MarkActualCallerProducerComplete();}
                catch(Exception error){producer.RecordFailure(error);}
                // Preserve a private uncertain result if End registration or
                // owner retirement failed; completion is never forged here.
                try{await RetainAndPresentOriginalUndoResultAsync(producer);}catch(Exception error){producer.RecordFailure(error);}
            }
            if(producer.FirstFailure is not null)ExceptionDispatchInfo.Capture(producer.FirstFailure).Throw();
        }
    }
    private Task<bool> ProbeOriginalUndoCallerAsync(OriginalRulesUndoCapture original)=>
        PublishOriginalRulesResultStepAsync(()=>OwnsOriginalRulesUndoCaller(original) && CanInvokeOriginalRulesReviewedResultAction());

    private async Task<RuleOriginalUndoResult> RunOriginalUndoStoreWriterAsync(OriginalRulesUndoProducer producer)
    {
        if(!await ProbeOriginalUndoCallerAsync(producer.Original))
        {producer.KnownNotInvoked=true;throw new HistoricalMutationNotInvokedException(new(HistoricalMutationReceiptKind.Closed));}
        var account=producer.AccountOperation;producer.AccountOperation=null;
        try{account?.Dispose();}catch(Exception error){producer.KnownNotInvoked=true;producer.RecordFailure(error);throw;}
        var entered=false;
        try
        {
            _=await PublishOriginalRulesResultStepAsync(()=>
            {
                if(!OwnsOriginalRulesUndoCaller(producer.Original) || !CanInvokeOriginalRulesReviewedResultAction())return false;
                producer.Outcome!.MarkPhysicalInvocationStarted();producer.PhysicalInvocationStarted=true;entered=true;
                producer.ActualWriter=commandService.RestoreOriginalMailRuleMovesAsync(producer.Outcome.OriginalUndo.Request,producer.AccountWriter,CancellationToken.None);
                return true;
            });
        }
        catch(Exception error){producer.RecordFailure(error);}
        finally{await JoinOriginalUndoActualWriterAsync(producer);}
        if(!entered){producer.KnownNotInvoked=true;throw new HistoricalMutationNotInvokedException(new(HistoricalMutationReceiptKind.Closed));}
        if(producer.Outcome!.KnownResult is { } known)return known;
        if(producer.FirstFailure is not null)ExceptionDispatchInfo.Capture(producer.FirstFailure).Throw();
        throw new InvalidDataException("The actual original Undo writer returned no known result.");
    }
    private static async Task JoinOriginalUndoActualWriterAsync(OriginalRulesUndoProducer producer)
    {
        if(producer.ActualWriter is not { } actual)return;
        try
        {
            try{producer.RetainKnown(await actual);producer.Owner.RetainOriginalUndoNativeOutcome(producer);}
            catch(RuleOriginalUndoKnownException known){producer.RetainKnown(known.Result);producer.Owner.RetainOriginalUndoNativeOutcome(producer);producer.RecordFailure(known.InnerException??known);}
        }
        catch(Exception error){producer.RecordFailure(error);}
    }
    private Task<bool> PublishOriginalUndoHeldBeforeWriterAsync(OriginalRulesUndoCapture original,string reason)=>
        PublishOriginalRulesResultStepAsync(()=>SetOriginalRulesResultCards(BuildOriginalRulesResultCards(),reason,
            ()=>OwnsOriginalRulesUndoCaller(original)));
}
