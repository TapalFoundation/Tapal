using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Explicit composition supplies the actual established coordinator. Binding
    // is request metadata; only the configured Data writer can acquire authority.
    // No default/fresh-profile constructor or public Apply delegate uses this lane.
    private sealed record OriginalRulesEffectContext(
        IRuleOriginalContinuityStoreIssuer Issuer, RuleContinuityProfileBinding Binding,
        long RuleStatusIntent, long RuleSummaryIntent, NativeRulesOutcomeCapture? NativeOutcome);

    private sealed class OriginalRulesEffectOwners(
        MailRuleDocumentAdmission document, IRetainedMailRuleDocumentOperation documentOperation,
        IQueueCreationIdentityAdmission accountWriter, IDisposable accountOperation)
    {
        internal MailRuleDocumentAdmission? Document = document;
        internal IRetainedMailRuleDocumentOperation? DocumentOperation = documentOperation;
        internal IQueueCreationIdentityAdmission? AccountWriter = accountWriter;
        internal IDisposable? AccountOperation = accountOperation;
    }

    // Private retention, allocated before historical admission or any writer.
    // ActualWriter remains reachable even if the actor/child producer faults
    // after invocation. No completion flag substitutes for its actual join.
    private sealed class OriginalRulesEffectProducer(
        OriginalRulesCallerCapture original, OriginalRulesPreparedSource source,
        OriginalRulesEffectContext context, OriginalRulesEffectOwners owners,
        MailRulesApplyResultLedger.OriginalEffectOutcomeSlot outcome)
    {
        internal OriginalRulesCallerCapture Original { get; } = original;
        internal OriginalRulesPreparedSource Source { get; } = source;
        internal OriginalRulesEffectContext Context { get; } = context;
        internal OriginalRulesEffectOwners Owners { get; } = owners;
        internal MailRulesApplyResultLedger.OriginalEffectOutcomeSlot Outcome { get; } = outcome;
        internal Task<RuleOriginalApplyResult>? ActualWriter;
        internal Task<RuleOriginalApplyResult>? Child;
        internal Task<OriginalMailRulesCloseSettlement>? Close;
        internal OriginalMailRulesCloseSettlement? CloseReceipt;
        internal Exception? FirstFailure;
        private readonly object knownGate = new();
        internal bool PhysicalInvocationStarted;
        internal bool KnownNotInvoked;
        internal bool FactsRetained;
        internal bool KnownSourceValidated;
        internal DateTimeOffset? KnownObservedAt;
        internal int AcknowledgedActions;
        internal int QueuedActions;
        internal long ExpectedRuleStatusIntent = context.RuleStatusIntent;
        internal long ExpectedRuleSummaryIntent = context.RuleSummaryIntent;

        internal void RecordFailure(Exception error)
        {
            Interlocked.CompareExchange(ref FirstFailure, error, null);
            Outcome.RecordFirstFailure(Volatile.Read(ref FirstFailure)!);
        }

        internal void RetainKnown(RuleOriginalApplyResult known)
        {
            lock (knownGate)
            {
                if (Outcome.KnownResult is null)
                { Outcome.RetainActualKnown(known); KnownObservedAt = DateTimeOffset.UtcNow; }
                else if (!ReferenceEquals(Outcome.KnownResult, known))
                    throw new InvalidDataException("The same actual writer returned a different original result.");
            }
        }
    }

    private OriginalRulesEffectProducer? lastOriginalRulesEffectProducer;

    private OriginalRulesEffectProducer? ReadOriginalRulesEffectProducer(MailRulesApplyOperationLease operation)
    {
        lock (mailRulesApplyOperationGate)
            return lastOriginalRulesEffectProducer is { } current && ReferenceEquals(current.Original.Operation, operation)
                ? current : null;
    }

    // Dormant concrete consumer. The public Main/native Apply entry remains
    // byte-identical until the complete effect/no-effect Results/Review cutover.
    private async Task RunOriginalMailRulesEffectCallerStageAsync(
        IRuleOriginalContinuityStoreIssuer actualIssuer)
    {
        ArgumentNullException.ThrowIfNull(actualIssuer);
        if (!TryBeginMailRulesAction()) return;
        MailRulesApplyOperationLease? operation = null; Exception? first = null;
        try
        {
            operation = BeginMailRulesApplyOperation();
            // Capture/reserve the entire original source before any admission
            // status callback or document await; never recapture a later list.
            var original = CaptureOriginalRulesCaller(operation);
            var context = new OriginalRulesEffectContext(actualIssuer, actualIssuer.Binding,
                Interlocked.Read(ref mailRuleStatusAssignmentVersion), Interlocked.Read(ref mailRulePreviewSummaryAssignmentVersion),
                CaptureOriginalRulesEffectNativeOutcome());
            await PrepareOriginalMailRulesEffectCallerCoreAsync(operation, original, context);
        }
        catch (Exception error) { first = error; }
        finally
        {
            try { operation?.Dispose(); } catch (Exception error) { first ??= error; }
            try { mailRulesActionGate.Release(); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    // Native/public cutover must convey its existing exact Apply lease and the
    // context captured before admission callbacks. It never calls the Stage
    // wrapper to acquire a second Apply owner or rereads the original cohort.
    private async Task PrepareOriginalMailRulesEffectCallerCoreAsync(
        MailRulesApplyOperationLease operation, OriginalRulesCallerCapture original,
        OriginalRulesEffectContext context)
    {
        if (!ReferenceEquals(original.Operation, operation))
            throw new InvalidOperationException("The original effect caller has a different Apply owner.");
        var prepared = await PrepareOriginalRulesCallerAsync(operation, original, context);
        RetainOriginalRulesPreparedSource(prepared);
    }

    private bool OwnsOriginalRulesEffectAdmission(OriginalRulesCallerCapture original,
        OriginalRulesEffectContext context) => OwnsOriginalRulesCaller(original) &&
        context.Issuer.Binding == context.Binding;

    private static string FingerprintOriginalRulesEffectRequest(
        OriginalRulesCallerCapture original, OriginalRulesPreparedSource source,
        RuleContinuityProfileBinding binding, long observedHead)
    {
        // Fixed version and length-prefixed exact fields, computed once. This
        // digest identifies captured data and never proves independent authority.
        using var bytes = new MemoryStream();
        using (var writer = new BinaryWriter(bytes, new UTF8Encoding(false, true), leaveOpen: true))
        {
            writer.Write("Tapal.RuleOriginalApply.Request.v1");
            writer.Write(binding.InstallationId); writer.Write(binding.ProfileFingerprint);
            writer.Write(binding.DatabaseEpoch); writer.Write(original.ExecutionId);
            writer.Write(source.DocumentGeneration!); writer.Write(source.DocumentFingerprint!);
            writer.Write(source.OriginalAccountIdentity!.AccountIncarnationId);
            writer.Write(source.Roster!.Sha256); writer.Write(observedHead);
            writer.Write(source.CompleteGroups.Count); writer.Write(source.Roster.ActionCount);
        }
        return Convert.ToHexString(SHA256.HashData(bytes.ToArray())).ToLowerInvariant();
    }

    private async Task<OriginalRulesPreparedSource> RunPreparedOriginalRulesEffectAsync(
        OriginalRulesCallerCapture original, OriginalRulesPreparedSource source,
        OriginalRulesEffectContext context, OriginalRulesEffectOwners owners, MailRulesEditorOriginalAction? unfinished = null)
    {
        OriginalRulesEffectProducer? producer = null; Exception? first = null;
        try
        {
            if (source.State != OriginalRulesPreparationState.PreparedDataOnly || source.Roster is null ||
                source.Roster.HeldGroupCount != 0 || source.HeldSources.Count != 0 ||
                source.Plans.Count != original.OriginalRowCount || source.CompleteGroups.Count != original.OriginalRowCount ||
                source.CapacityPreflight?.CompleteBudgetReservedDuringPreparation != true ||
                !await ProbeOriginalRulesCallerAsync(original))
                return source with { State = OriginalRulesPreparationState.HeldDataOnly,
                    Reason = "The complete original effect admission is held; no action prefix was invoked." };
            var observed = await localStore.ObserveEstablishedOriginalRuleJournalIdentityAsync(
                new(context.Binding.ProfileFingerprint), CancellationToken.None);
            if (observed.Disposition != RuleOriginalJournalIdentityDisposition.Observed ||
                observed.DatabaseEpoch != context.Binding.DatabaseEpoch || observed.JournalHeadRevision is not { } head || head < 0 ||
                !await ProbeOriginalRulesCallerAsync(original))
                return source with { State = OriginalRulesPreparationState.HeldDataOnly,
                    Reason = "The established original history/source is unconfirmed; no Rules effect was invoked." };
            var request = new RuleOriginalApplyRequest(original.ExecutionId, context.Binding.ProfileFingerprint,
                FingerprintOriginalRulesEffectRequest(original, source, context.Binding, head),
                source.DocumentGeneration!, source.DocumentFingerprint!, source.OriginalAccountIdentity!.AccountIncarnationId,
                source.Roster.Sha256, context.Binding.DatabaseEpoch, head, source.Plans)
                { HeldSources = source.HeldSources, CompletePreviewGroupCount = source.CompleteGroups.Count };
            // Whole result slot and full facts budget are transferred before any
            // M1 admission callback or physical writer, under the same Apply ID.
            var outcome = original.Operation.OriginalPreparation?.TransferToOriginalEffect(request, source.Roster);
            if (outcome is null) return source with { State = OriginalRulesPreparationState.HeldDataOnly,
                Reason = "The whole original result reservation is unavailable; no effect was invoked." };
            producer = new(original, source, context, owners, outcome);
            lock (mailRulesApplyOperationGate) lastOriginalRulesEffectProducer = producer;
            unfinished?.ObserveApplyOwnerEntry();
            unfinished?.RetainOriginalEffectProducer(producer);
            var retained = producer;
            try
            {
                await RunHistoricalMailOwnershipMutationAsync(async historical =>
                {
                    try
                    {
                        // The existing real historical gate registers its child
                        // promise before release. A single child invokes the whole
                        // store request; there is no per-message/prefix fallback.
                        retained.Child = historical.InvokeAsync(
                            () => RunOriginalRulesStoreWriterAsync(retained, unfinished), source:
                            new HistoricalMutationEffectSource("RulesOriginal", source.Roster.Identity.AccountId,
                                null, "Complete original Rules batch", OperationId: original.ExecutionId));
                        await retained.Child;
                    }
                    catch (HistoricalMutationNotInvokedException error)
                    {
                        retained.KnownNotInvoked = !retained.PhysicalInvocationStarted;
                        retained.RecordFailure(error);
                    }
                    catch (Exception error) { retained.RecordFailure(error); }
                    finally
                    {
                        // Parent body is outside the child it joins. Request M1
                        // End only after real writer/child and reverse issuers;
                        // never await this Apply's or the body's settlement.
                        try
                        {
                            retained.Close = CloseOriginalMailRulesOwnersBeforePublicationAsync(original.Operation, historical,
                                retained.Child, owners.AccountOperation, owners.AccountWriter,
                                owners.DocumentOperation, owners.Document, retained.FirstFailure);
                            owners.AccountOperation = null; owners.AccountWriter = null;
                            owners.DocumentOperation = null; owners.Document = null;
                            unfinished?.RetainOriginalApplyCloseTask(retained.Close);
                            retained.CloseReceipt = await retained.Close;
                            unfinished?.ObserveOriginalApplyCloseReturn(retained.CloseReceipt);
                            if (retained.CloseReceipt.FirstFailure is { } failure) retained.RecordFailure(failure);
                            retained.Outcome.RecordOriginalM1Close(retained.CloseReceipt.ActualEndProducerJoined,
                                retained.CloseReceipt.IsEndAcknowledged, retained.CloseReceipt.AllOwnerRetirementsAttempted,
                                retained.CloseReceipt.OwnerRetirementFailed);
                            if (retained.CloseReceipt.AllOwnerRetirementsAttempted && retained.CloseReceipt.ActualEndProducerJoined)
                                retained.Outcome.MarkOwnersSettled(retained.FirstFailure);
                        }
                        catch (Exception error) { retained.RecordFailure(error); }
                    }
                });
            }
            catch (HistoricalMutationNotInvokedException error)
            { retained.KnownNotInvoked = !retained.PhysicalInvocationStarted; retained.RecordFailure(error); }
            catch (Exception error) { retained.RecordFailure(error); }
        }
        catch (Exception error) { first ??= error; producer?.RecordFailure(error); }
        finally
        {
            // Historical refusal or close registration failure leaves original
            // owners here. Each is attempted once; transferred owners are null.
            if (producer is not null)
            {
                if (producer.Child is not null)
                    try { await producer.Child; } catch (Exception error) { producer.RecordFailure(error); }
                // Join physical work BEFORE any remaining physical issuer can
                // retire, including an actor/close-registration fault after start.
                await JoinOriginalRulesActualWriterAsync(producer);
                if (producer.Close is not null)
                    try { producer.CloseReceipt = await producer.Close; }
                    catch (Exception error) { producer.RecordFailure(error); }
            }
            first = await RetireOriginalRulesEffectOwnersAsync(owners, producer?.FirstFailure ?? first, unfinished);
            if (producer is not null)
            {
                if (first is not null) producer.RecordFailure(first);
                try
                {
                    if (producer.KnownNotInvoked && !producer.PhysicalInvocationStarted)
                        producer.Outcome.MarkNotInvokedBeforePhysicalAdmission();
                    producer.Outcome.MarkActualCallerProducerComplete();
                }
                catch (Exception error) { producer.RecordFailure(error); }
            }
            else if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        if (producer is null)
        {
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return source with { State = OriginalRulesPreparationState.HeldDataOnly,
                Reason = "The original whole effect did not acquire its result slot." };
        }
        // Local typed SQL truth has already been retained. Presentation, fact
        // encoding and observer faults cannot replace or invent that result.
        try { await RetainAndPresentOriginalRulesEffectAsync(producer); }
        catch (Exception error) { producer.RecordFailure(error); }
        var actual = producer.Outcome.KnownResult;
        try { return source with { State = actual is null || !producer.KnownSourceValidated ? OriginalRulesPreparationState.UnconfirmedOriginalEffect :
            OriginalRulesPreparationState.KnownOriginalEffect, KnownOriginalEffect = actual, FirstFailure = producer.FirstFailure,
            Reason = actual is not null && !producer.KnownSourceValidated
                ? "The actual result is retained, but its captured original identity could not be validated; matching outcome remains unconfirmed."
                : actual is { Disposition: RuleOriginalApplyDisposition.AcknowledgedLocal }
                ? "The complete original local result is known; provider delivery, current placement and UI readback remain separate."
                : actual is { Disposition: RuleOriginalApplyDisposition.HeldAfterReservation }
                    ? "The complete original is known Held after reservation; no effect prefix was committed."
                    : producer.KnownNotInvoked ? "The actual original delegate was held before invocation; no fresh ID/replay is granted."
                    : "The original writer outcome is unconfirmed; review this same original before any retry." }; }
        catch (Exception error)
        {
            producer.RecordFailure(error);
            ExceptionDispatchInfo.Capture(producer.FirstFailure!).Throw();
            throw;
        }
    }

    private async Task<RuleOriginalApplyResult> RunOriginalRulesStoreWriterAsync(OriginalRulesEffectProducer producer, MailRulesEditorOriginalAction? unfinished = null)
    {
        var owners = producer.Owners;
        if (!OwnsOriginalRulesEffectAdmission(producer.Original, producer.Context))
        { producer.KnownNotInvoked = true; throw new HistoricalMutationNotInvokedException(new(HistoricalMutationReceiptKind.Closed)); }
        Exception? transferFailure = null;
        // Only operation lanes transfer; the same physical admissions remain
        // retained by M1 through writer/native/marker retirement and actual End.
        var accountOperation = owners.AccountOperation; owners.AccountOperation = null;
        transferFailure = RetireOriginalRulesOperationForRecovery(accountOperation, isAccount: true, unfinished, transferFailure);
        var documentOperation = owners.DocumentOperation; owners.DocumentOperation = null;
        transferFailure = RetireOriginalRulesOperationForRecovery(documentOperation, isAccount: false, unfinished, transferFailure);
        if (transferFailure is not null) { producer.KnownNotInvoked = true; producer.RecordFailure(transferFailure); ExceptionDispatchInfo.Capture(transferFailure).Throw(); }
        if (!OwnsOriginalRulesEffectAdmission(producer.Original, producer.Context))
        { producer.KnownNotInvoked = true; throw new HistoricalMutationNotInvokedException(new(HistoricalMutationReceiptKind.Closed)); }
        producer.PhysicalInvocationStarted = true;
        producer.Outcome.MarkPhysicalInvocationStarted();
        try
        {
            producer.ActualWriter = commandService.ApplyOriginalMailRuleExecutionAsync(owners.Document!,
                producer.Outcome.Request, owners.AccountWriter, CancellationToken.None);
            // Known exception results are admitted only from this retained
            // actual writer task. A synchronous API/admission fault or another
            // callback exception cannot nominally supply SQL commit truth.
            try
            {
                var known = await producer.ActualWriter;
                producer.RetainKnown(known);
                unfinished?.ObserveOriginalApplyReturn(known);
                return known;
            }
            catch (RuleOriginalApplyAcknowledgedException known)
            { producer.RetainKnown(known.Result); unfinished?.ObserveOriginalApplyReturn(known.Result); producer.RecordFailure(known.InnerException ?? known); return known.Result; }
            catch (RuleOriginalApplyHeldException known)
            { producer.RetainKnown(known.Result); unfinished?.ObserveOriginalApplyReturn(known.Result); producer.RecordFailure(known.InnerException ?? known); return known.Result; }
        }
        catch (Exception error) { producer.RecordFailure(error); throw; }
        finally { await JoinOriginalRulesActualWriterAsync(producer); }
    }

    private static async Task JoinOriginalRulesActualWriterAsync(OriginalRulesEffectProducer producer)
    {
        if (producer.ActualWriter is not { } actual) return;
        try
        {
            try { producer.RetainKnown(await actual); }
            catch (RuleOriginalApplyAcknowledgedException known)
            { producer.RetainKnown(known.Result); producer.RecordFailure(known.InnerException ?? known); }
            catch (RuleOriginalApplyHeldException known)
            { producer.RetainKnown(known.Result); producer.RecordFailure(known.InnerException ?? known); }
        }
        catch (Exception error) { producer.RecordFailure(error); }
    }

    private static async Task<Exception?> RetireOriginalRulesEffectOwnersAsync(
        OriginalRulesEffectOwners owners, Exception? first, MailRulesEditorOriginalAction? unfinished = null)
    {
        var accountOperation = owners.AccountOperation; owners.AccountOperation = null;
        first = RetireOriginalRulesOperationForRecovery(accountOperation, isAccount: true, unfinished, first);
        var accountWriter = owners.AccountWriter; owners.AccountWriter = null;
        first = await RetireOriginalRulesAdmissionForRecoveryAsync(accountWriter, isAccount: true, unfinished, first);
        var documentOperation = owners.DocumentOperation; owners.DocumentOperation = null;
        first = RetireOriginalRulesOperationForRecovery(documentOperation, isAccount: false, unfinished, first);
        var document = owners.Document; owners.Document = null;
        first = await RetireOriginalRulesAdmissionForRecoveryAsync(document, isAccount: false, unfinished, first);
        return first;
    }
}
