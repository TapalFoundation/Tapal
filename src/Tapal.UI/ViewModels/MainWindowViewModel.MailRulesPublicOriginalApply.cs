using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // A private pre-announcement capture under the wrapper's existing Apply.
    // Neither these closed fields nor the composed issuer grant effect rights;
    // the actual Data/coordinator producer performs every physical admission.
    private sealed record OriginalRulesPublicApplyCapture(
        OriginalRulesCallerCapture Original, OriginalRulesEffectContext? Effect,
        NativeRulesOutcomeCapture? NativeOutcome, long ResultIntent);

    private Func<Task> CaptureOriginalRulesPublicApplyAction(MailRulesApplyOperationLease operation) =>
        CaptureOriginalRulesPublicApply(operation, null);

    private Func<Task> CaptureOriginalRulesPublicApplyNativeAction(
        MailRulesApplyOperationLease operation, NativeRulesOutcomeCapture actualOutcome) =>
        CaptureOriginalRulesPublicApply(operation, actualOutcome);

    private Func<Task> CaptureOriginalRulesPublicApply(
        MailRulesApplyOperationLease operation, NativeRulesOutcomeCapture? actualOutcome,
        MailRulesEditorOriginalAction? unfinished = null)
    {
        // Pure synchronous capture: no await, public setter, Data/native call or
        // second Stage/Apply owner. The native sink is this admitted flight's
        // exact preallocated object; never read the old/global active sink here.
        var original = CaptureOriginalRulesCaller(operation);
        // Even refusal before the actual runner starts preserves this stable
        // original source/ID as private held data; it asserts no invocation.
        RetainOriginalRulesPreparedSource(HoldOriginalRulesPreparation(original,
            "Original Apply captured before announcement; no producer has been invoked."));
        var issuer = originalRulesContinuityIssuer;
        var context = issuer is null ? null : new OriginalRulesEffectContext(issuer, issuer.Binding,
            Interlocked.Read(ref mailRuleStatusAssignmentVersion),
            Interlocked.Read(ref mailRulePreviewSummaryAssignmentVersion), actualOutcome);
        var captured = new OriginalRulesPublicApplyCapture(original, context, actualOutcome,
            Interlocked.Read(ref originalRulesResultIntent));
        unfinished?.RetainOriginalApplyCapture(captured);
        return () => RunOriginalRulesPublicApplyCoreAsync(operation, captured, unfinished);
    }

    private async Task RunOriginalRulesPublicApplyCoreAsync(
        MailRulesApplyOperationLease operation, OriginalRulesPublicApplyCapture captured,
        MailRulesEditorOriginalAction? unfinished = null)
    {
        if (!ReferenceEquals(operation, captured.Original.Operation))
            throw new InvalidOperationException("The original public Apply has a different existing owner.");
        Exception? first = null; OriginalRulesPreparedSource? prepared = null;
        try
        {
            // Missing composition cannot enter the preparation-only success
            // route or a legacy effect prefix. Its whole source may enter only
            // the existing joined no-effect producer, whose Data admission still
            // requires actual configured continuity and may truthfully refuse.
            var actualPreparation = captured.Effect is null
                ? PrepareOriginalRulesWholeCaptureAsync(captured.Original, unfinished)
                : PrepareOriginalRulesCallerAsync(operation, captured.Original, captured.Effect, unfinished);
            unfinished?.RetainOriginalPreparationTask(actualPreparation);
            prepared = await actualPreparation;
            RetainOriginalRulesPreparedSource(prepared);
        }
        catch (Exception error) { first = error; }

        // Both actual preparation branches settle their real producer and all
        // reached document/account/Data/native owners before returning/throwing.
        // Do not fabricate End/owner settlement to make a result presentable.
        var effect = ReadOriginalRulesEffectProducer(operation);
        var capture = mailRulesApplyResultLedger.GetOriginalCaptureSlot(operation.Id);
        try { RetainOriginalRulesPublicNativeOutcome(captured, prepared, effect, capture, first); }
        catch (Exception error) { first ??= error; }
        try
        {
            bool Owns() => OwnsOriginalRulesApplyLease(operation) &&
                ReferenceEquals(statusPresentationActor, captured.Original.Actor) &&
                captured.Original.Actor?.IsCurrentActor == true &&
                Interlocked.Read(ref originalRulesResultIntent) == captured.ResultIntent;
            var statusText = DescribeOriginalRulesPublicApplyResult(captured, prepared, effect, capture, first);
            var presented = await PublishOriginalRulesResultStepAsync(() =>
            {
                if (!Owns()) return false;
                if (captured.Effect is null && first is InvalidOperationException)
                {
                    if (!SetMailRuleStatus(statusText, version => Owns() &&
                            Interlocked.Read(ref mailRuleStatusAssignmentVersion) == version) || !Owns())
                        return false;
                }
                // This final data-only publication is also attempted when an
                // earlier close-dependent presentation failed. Closed outcome
                // cards keep actual End/owner failure and unknown facts, and
                // ACK remains held until a later exact Review can admit it.
                return SetOriginalRulesResultCards(BuildOriginalRulesResultCards(), statusText, Owns);
            });
            // A refused/superseded final announcement is an actual presentation
            // interruption; preserve the closed known domain facts and counts.
            if (!presented) MarkOriginalRulesPublicNativeInterruption(captured);
        }
        catch (Exception error)
        {
            first ??= error;
            try { MarkOriginalRulesPublicNativeInterruption(captured); }
            catch (Exception) { /* Preserve A if interruption retention also faults. */ }
            try { effect?.RecordFailure(first); } catch (Exception) { /* Preserve A. */ }
            try { capture?.RecordFirstFailure(first); } catch (Exception) { /* Preserve A. */ }
        }
        if (first is not null && !(captured.Effect is null && first is InvalidOperationException))
            ExceptionDispatchInfo.Capture(first).Throw();
    }

    private void RetainOriginalRulesPublicNativeOutcome(OriginalRulesPublicApplyCapture captured,
        OriginalRulesPreparedSource? prepared, OriginalRulesEffectProducer? effect,
        MailRulesApplyResultLedger.OriginalCaptureOutcomeSlot? capture, Exception? firstFailure)
    {
        var sink = captured.NativeOutcome;
        if (sink is null) return;
        var outcome = NativeRulesDomainOutcome.ApplyAdmissionHeld;
        var count = 0; var held = 0; var reviewRequired = true;
        var failed = firstFailure is not null || prepared?.FirstFailure is not null;
        if (effect is not null)
        {
            var exactKnown = effect.KnownSourceValidated && effect.Outcome.KnownResult is not null;
            outcome = !exactKnown ? NativeRulesDomainOutcome.ApplyUnconfirmed
                : effect.Outcome.KnownResult!.Disposition == RuleOriginalApplyDisposition.AcknowledgedLocal
                    ? NativeRulesDomainOutcome.ApplySettled : NativeRulesDomainOutcome.ApplyAdmissionHeld;
            count = exactKnown ? effect.AcknowledgedActions : 0;
            held = exactKnown && effect.Outcome.KnownResult!.Disposition == RuleOriginalApplyDisposition.HeldAfterReservation
                ? captured.Original.OriginalRowCount : 0;
            reviewRequired = !exactKnown || failed || effect.FirstFailure is not null ||
                effect.Outcome.FirstFailure is not null || !effect.Outcome.OwnersSettled ||
                !effect.Outcome.ActualCallerProducerComplete || !effect.Outcome.ActualEndProducerJoined ||
                !effect.Outcome.EndAcknowledged || !effect.Outcome.AllOwnerRetirementsAttempted ||
                effect.Outcome.OwnerRetirementFailed || effect.CloseReceipt?.ApplyLeaseRetained != true;
        }
        else if (capture is not null)
        {
            var known = IsExactOriginalRulesPublicCapture(captured, capture);
            // Both exact known capture dispositions acknowledge zero mail
            // effects. NoAction holds no rows; HeldWholePreview retains the
            // complete held cohort. Unknown history supplies no known count.
            outcome = known ? NativeRulesDomainOutcome.NoChange : capture.PhysicalInvocationStarted
                ? NativeRulesDomainOutcome.ApplyUnconfirmed : NativeRulesDomainOutcome.ApplyAdmissionHeld;
            held = known && capture.KnownResult!.Disposition == RuleOriginalPreviewCaptureDisposition.HeldWholePreview
                ? captured.Original.OriginalRowCount : 0;
            reviewRequired = !known || failed || capture.FirstFailure is not null ||
                !capture.OwnersSettled || !capture.ActualCallerProducerComplete;
        }
        lock (nativeAccessibilityActionGate)
        {
            if (sink.Closed || !ReferenceEquals(activeNativeRulesOutcome, sink)) return;
            // ReviewRequired here describes a real interruption/uncertainty,
            // distinct from ordinary user Review of every retained original.
            // The inherited positive status copy requests that user Review, so
            // its blanket bit is replaced only from exact actual settlement and
            // first-failure facts. After this callback-free store the runner's
            // ObservedCore/finally can still raise it for a later interruption.
            sink.Outcome = outcome; sink.ItemCount = count; sink.SkippedCount = 0;
            sink.HeldCount = held; sink.HeldImportedRulesCount = 0; sink.ReviewRequired = reviewRequired;
        }
    }

    private void MarkOriginalRulesPublicNativeInterruption(OriginalRulesPublicApplyCapture captured)
    {
        var sink = captured.NativeOutcome;
        if (sink is null) return;
        lock (nativeAccessibilityActionGate)
            if (!sink.Closed && ReferenceEquals(activeNativeRulesOutcome, sink))
                sink.ReviewRequired = true;
    }

    private static bool IsExactOriginalRulesPublicCapture(OriginalRulesPublicApplyCapture captured,
        MailRulesApplyResultLedger.OriginalCaptureOutcomeSlot slot)
    {
        // Actual retained producer data only. Validate before fallible text/card
        // construction; no parser, profile tuple or point-at-read fact is an
        // enrollment/effect/ACK receipt. Never synthesize a not-invoked outcome.
        var known = slot.KnownResult; var source = slot.Capture;
        if (known is null || slot.ExecutionId != captured.Original.ExecutionId ||
            known.ExecutionId != slot.ExecutionId || known.CaptureSha256 != source.Sha256 ||
            known.Capture.Sha256 != source.Sha256 || known.Disposition != source.Disposition ||
            known.Capture.Disposition != source.Disposition || known.JournalHeadRevision < 0 ||
            known.Capture.Bytes.Count != source.Bytes.Count) return false;
        for (var index = 0; index < source.Bytes.Count; index++)
            if (known.Capture.Bytes[index] != source.Bytes[index]) return false;
        return true;
    }

    private string DescribeOriginalRulesPublicApplyResult(OriginalRulesPublicApplyCapture captured,
        OriginalRulesPreparedSource? prepared, OriginalRulesEffectProducer? effect,
        MailRulesApplyResultLedger.OriginalCaptureOutcomeSlot? capture, Exception? firstFailure)
    {
        var prefix = "Original " + captured.Original.ExecutionId + ": ";
        string text;
        if (effect is not null)
            text = !effect.KnownSourceValidated || effect.Outcome.KnownResult is null
                ? "the matching whole effect outcome remains unconfirmed. Retained actual writer/owner facts require Review; do not automatically repeat this original."
                : effect.Outcome.KnownResult.Disposition == RuleOriginalApplyDisposition.AcknowledgedLocal
                    ? "the whole local result is retained. Provider delivery, current Undo and terminal publication are separate; Review the complete original."
                    : "the complete original is held after reservation. No effect prefix was committed; Review the retained facts.";
        else if (capture is not null)
        {
            var known = IsExactOriginalRulesPublicCapture(captured, capture);
            text = known ? "the complete no-effect original is retained. No mail effect was invoked; Review its complete facts."
                : "complete no-effect history remains unconfirmed. No mail effect prefix was invoked; retain this same original and Review before another attempt.";
        }
        else text = "Apply is held before a complete retained outcome. No mail effect delegate was invoked; complete history is unconfirmed. Review required.";
        if (captured.Effect is null)
            text += " This profile has no configured original Rules continuity owner; an empty database or missing key grants no enrollment or reset permission.";
        if (firstFailure is not null || prepared?.FirstFailure is not null || effect?.FirstFailure is not null || capture?.FirstFailure is not null)
            text += " A producer or retirement failure remains retained.";
        return prefix + text;
    }
}
