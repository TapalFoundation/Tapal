using Tapal.App.Services;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Availability here means the exact original local move facts are retained.
    // It does not arm the legacy ID-only stack or promise a current Undo route.
    public int OriginalMailRulesRetainedUndoFactCount => mailRulesApplyResultLedger.ReadOriginalEffects()
        .Where(original => original.KnownResult?.Disposition == RuleOriginalApplyDisposition.AcknowledgedLocal)
        .Sum(original => mailRulesApplyResultLedger.Read(original.OperationId)?.Publications.Count(
            publication => publication.Fact is MailRulesApplyOriginalUndoPublicationFact) ?? 0);

    public string OriginalMailRulesUndoAvailability => OriginalMailRulesRetainedUndoFactCount == 0
        ? "No original Rules move facts are retained for Undo."
        : $"{OriginalMailRulesRetainedUndoFactCount} original local move fact(s) are retained. Review the same original; current Undo admission must verify their exact placement and account lifetime.";

    private bool OwnsOriginalRulesEffectPresentation(OriginalRulesEffectProducer producer) =>
        OwnsOriginalRulesCaller(producer.Original) &&
        Interlocked.Read(ref mailRuleStatusAssignmentVersion) == producer.ExpectedRuleStatusIntent &&
        Interlocked.Read(ref mailRulePreviewSummaryAssignmentVersion) == producer.ExpectedRuleSummaryIntent &&
        producer.CloseReceipt is { AllOwnerRetirementsAttempted: true, ActualEndProducerJoined: true, ApplyLeaseRetained: true } &&
        OwnsOriginalRulesApplyLease(producer.Original.Operation);

    private void RetainOriginalRulesAcknowledgedFacts(OriginalRulesEffectProducer producer)
    {
        if (producer.FactsRetained || producer.Outcome.KnownResult is not { } known) return;
        var request = producer.Outcome.Request;
        if (known.ExecutionId != request.ExecutionId || known.DatabaseEpoch != request.ExpectedDatabaseEpoch ||
            known.RosterSha256 != producer.Outcome.Roster.Sha256 || known.JournalHeadRevision < request.MinimumJournalHeadRevision)
            throw new InvalidDataException("The actual original result does not match its captured request.");
        if (known.Disposition == RuleOriginalApplyDisposition.HeldAfterReservation)
        {
            if (known.Groups.Count != 0) throw new InvalidDataException("A known whole Held result cannot contain effect receipts.");
            // No fake generic committed receipt or Undo/audit effect fact is
            // created for Held. Its typed original slot remains readable.
            mailRulesApplyResultLedger.ReleaseUnusedFactSlots(producer.Original.Operation.Id,
                producer.Source.CapacityPreflight!.RequiredFactSlots);
            producer.KnownSourceValidated = true;
            producer.FactsRetained = true;
            return;
        }
        if (known.Disposition != RuleOriginalApplyDisposition.AcknowledgedLocal)
            throw new InvalidDataException("Unsupported actual original disposition.");
        // Shared strict codec validates the complete ordered action receipts,
        // original lifetimes, placements and stable queued IDs against the same
        // canonical roster. Parsed bytes themselves grant no execution authority.
        _ = RuleOriginalExecutionCodec.EncodeAcknowledgedReceipt(request.ExecutionId, producer.Outcome.Roster, known.Groups);
        producer.KnownSourceValidated = true;
        producer.AcknowledgedActions = producer.Outcome.Roster.ActionCount;
        for (var groupIndex = 0; groupIndex < known.Groups.Count; groupIndex++)
            for (var actionIndex = 0; actionIndex < known.Groups[groupIndex].Actions.Count; actionIndex++)
                if (known.Groups[groupIndex].Actions[actionIndex].OperationId is not null) producer.QueuedActions++;
        var facts = new List<MailRulesApplyPublicationFact>(producer.Source.CapacityPreflight!.RequiredFactSlots);
        var observedAt = producer.KnownObservedAt ?? throw new InvalidDataException("Actual result observation time is missing.");
        for (var groupIndex = 0; groupIndex < known.Groups.Count; groupIndex++)
        {
            var group = known.Groups[groupIndex]; var plan = request.Plans[groupIndex];
            for (var actionIndex = 0; actionIndex < group.Actions.Count; actionIndex++)
            {
                var actual = group.Actions[actionIndex]; var action = plan.Actions[actionIndex];
                if (actual.Kind != RuleApplyActionKind.MoveToFolder) continue;
                // Retain exact source/placement/queue facts before the move's
                // audit. This record cannot be consumed as legacy UndoMove.
                facts.Add(new MailRulesApplyOriginalUndoPublicationFact(request.ExecutionId, actual.RuleId,
                    group.AccountId, group.AccountIncarnationId!, group.MessageId, group.MessageLocalIncarnationToken!,
                    actual.PreviousFolderId!, actual.PreviousPlacementGeneration!, actual.CommittedPlacementGeneration!,
                    action.TargetId!, plan.CreationIdentity, actual.OperationId, actual.OperationKind));
                facts.Add(MailRulesApplyAuditPublicationFact.Create(observedAt, "User", "Rule move", "One message"));
            }
        }
        facts.Add(MailRulesApplyAuditPublicationFact.Create(observedAt, "User", "Mail rules applied",
            $"Applied {producer.AcknowledgedActions} local rule action(s) as one original. Provider delivery remains unconfirmed."));
        var receipt = new MailRulesApplyCommittedEffectReceipt(producer.Original.Operation.Id, 1,
            producer.AcknowledgedActions, 0, 0, 0, false, false);
        // Retain is callback-free and must precede every result/status/audit
        // publication. If later projection faults, known SQL/whole Undo survive.
        RetainMailRulesApplyCommittedEffectReceipt(producer.Original.Operation, receipt, Array.AsReadOnly(facts.ToArray()));
        mailRulesApplyResultLedger.ReleaseUnusedFactSlots(producer.Original.Operation.Id,
            producer.Source.CapacityPreflight.RequiredFactSlots - facts.Count);
        producer.FactsRetained = true;
        _ = mailRulesApplyResultLedger.MarkProducerSettled(producer.Original.Operation.Id);
    }

    private async Task RetainAndPresentOriginalRulesEffectAsync(OriginalRulesEffectProducer producer)
    {
        try { RetainOriginalRulesAcknowledgedFacts(producer); }
        catch (Exception error) { producer.RecordFailure(error); }
        if (producer.CloseReceipt is null || !producer.CloseReceipt.AllOwnerRetirementsAttempted ||
            !producer.CloseReceipt.ActualEndProducerJoined)
        {
            if (producer.KnownNotInvoked && producer.CloseReceipt is null && mailRulesApplyResultHandoff is { } holdHandoff)
            {
                var holdTurn = holdHandoff.TrySubmit(() =>
                {
                    if (!OwnsOriginalRulesCaller(producer.Original) ||
                        Interlocked.Read(ref mailRuleStatusAssignmentVersion) != producer.ExpectedRuleStatusIntent ||
                        Interlocked.Read(ref mailRulePreviewSummaryAssignmentVersion) != producer.ExpectedRuleSummaryIntent)
                        return;
                    const string heldText = "Mail rules Apply was held before entering local mail ownership. No mail changed.";
                    if (TrySetOriginalRulesEffectText(heldText, summary: false, producer,
                            () => OwnsOriginalRulesCaller(producer.Original)))
                        _ = TrySetOriginalRulesEffectText(heldText, summary: true, producer,
                            () => OwnsOriginalRulesCaller(producer.Original));
                }, CancellationToken.None);
                if (holdTurn.Receipt is not null)
                    await holdTurn.Receipt.Settlement;
            }
            return;
        }
        bool Owns() => OwnsOriginalRulesEffectPresentation(producer);
        // The concrete shared result card reports the actual typed known or
        // uncertain slot, and never treats handoff completion as user readback.
        try
        {
            if (!await PublishOriginalRulesEffectResultAsync(producer.Original, producer.Outcome, Owns))
                HoldOriginalRulesEffectPresentationReadback(producer);
        }
        catch (Exception error) { producer.RecordFailure(error); }
        var handoff = mailRulesApplyResultHandoff;
        if (handoff is null) return;
        var presentationCompleted = false;
        var submitted = handoff.TrySubmit(() =>
        {
            try
            {
                if (!Owns()) return;
                if (!PublishOriginalRulesEffectStatus(producer, Owns)) return;
                if (!Owns()) return;
                OnPropertyChanged(nameof(OriginalMailRulesRetainedUndoFactCount));
                if (!Owns()) return;
                OnPropertyChanged(nameof(OriginalMailRulesUndoAvailability));
                if (!Owns()) return;
                // Exact Undo facts remain Pending until their guarded consumer is
                // implemented and admitted. They are never automatically duplicated.
                var publications = mailRulesApplyResultLedger.Read(producer.Original.Operation.Id)?.Publications;
                if (publications is not null)
                    foreach (var publication in publications)
                    {
                        if (!Owns()) return;
                        if (publication.Fact is not MailRulesApplyAuditPublicationFact) continue;
                        if (!mailRulesApplyResultLedger.TryClaim(producer.Original.Operation.Id, publication.Sequence, out var claimed)) continue;
                        var committed = false;
                        try { committed = PublishOriginalRulesEffectAudit((MailRulesApplyAuditPublicationFact)claimed!, Owns); }
                        finally { mailRulesApplyResultLedger.Complete(producer.Original.Operation.Id, publication.Sequence, committed); }
                        if (!committed || !Owns()) return;
                    }
                presentationCompleted = Owns();
            }
            catch (Exception error) { producer.RecordFailure(error); throw; }
        }, CancellationToken.None);
        if (submitted.Receipt is not null)
        {
            var settled = await submitted.Receipt.Settlement;
            if (settled != StatusActorTurnOutcome.Completed || !presentationCompleted)
                HoldOriginalRulesEffectPresentationReadback(producer);
        }
        else HoldOriginalRulesEffectPresentationReadback(producer);
    }

    private void HoldOriginalRulesEffectPresentationReadback(OriginalRulesEffectProducer producer)
    {
        if (mailRulesApplyResultLedger.ReadOriginalEffect(producer.Original.Operation.Id) is { } retained)
            mailRulesApplyResultLedger.HoldOriginalEffectObservation(retained.OperationId, retained.Revision);
    }

    private bool PublishOriginalRulesEffectStatus(OriginalRulesEffectProducer producer, Func<bool> owns)
    {
        if (!owns()) return false;
        var known = producer.Outcome.KnownResult;
        var text = !producer.KnownSourceValidated && known is not null ?
            "An actual result is retained, but its complete original identity could not be validated. Review required; matching local outcome is unconfirmed." : known?.Disposition switch
        {
            RuleOriginalApplyDisposition.AcknowledgedLocal =>
                $"Applied {producer.AcknowledgedActions} local rule action(s) as one original; {producer.QueuedActions} provider operation(s) queued. Provider delivery and the mailbox view remain unconfirmed.",
            RuleOriginalApplyDisposition.HeldAfterReservation =>
                "The complete original Rules batch is Held after reservation. No effect prefix was committed.",
            _ => producer.KnownNotInvoked ?
                "The original Rules delegate was held before invocation. Review this same original before another attempt." :
                "The original Rules outcome is unconfirmed. Review this same original; a new attempt must not replay uncertain work."
        };
        if (producer.FirstFailure is not null) text += " Original writer or retirement failed; review required.";
        if (producer.CloseReceipt?.IsEndAcknowledged != true) text += " M1 ownership close is unconfirmed; review required.";
        if (!TrySetOriginalRulesEffectText(text, summary: false, producer, owns) || !owns()) return false;
        if (!TrySetOriginalRulesEffectText(text, summary: true, producer, owns) || !owns()) return false;
        RecordOriginalRulesEffectNativeOutcome(producer, known is null || !producer.KnownSourceValidated ? NativeRulesDomainOutcome.ApplyUnconfirmed :
            known.Disposition == RuleOriginalApplyDisposition.HeldAfterReservation ? NativeRulesDomainOutcome.ApplyAdmissionHeld :
            NativeRulesDomainOutcome.ApplySettled, itemCount: producer.AcknowledgedActions,
            heldCount: known?.Disposition == RuleOriginalApplyDisposition.HeldAfterReservation ? producer.Original.OriginalRowCount : 0,
            reviewRequired: true);
        return owns();
    }

    private NativeRulesOutcomeCapture? CaptureOriginalRulesEffectNativeOutcome()
    {
        lock (nativeAccessibilityActionGate) return activeNativeRulesOutcome;
    }

    private void RecordOriginalRulesEffectNativeOutcome(OriginalRulesEffectProducer producer,
        NativeRulesDomainOutcome outcome, int itemCount, int heldCount, bool reviewRequired)
    {
        lock (nativeAccessibilityActionGate)
        {
            var captured = producer.Context.NativeOutcome;
            if (captured is null || captured.Closed || !ReferenceEquals(activeNativeRulesOutcome, captured) ||
                Volatile.Read(ref disposed)) return;
            captured.Outcome = outcome; captured.ItemCount = itemCount;
            captured.SkippedCount = 0; captured.HeldCount = heldCount;
            captured.HeldImportedRulesCount = 0; captured.ReviewRequired = reviewRequired;
        }
    }

    // Scoped owned stores keep ordinary public setters unchanged. Every
    // reached synchronous batch receives the exact original continuation.
    private bool TrySetOriginalRulesEffectText(string value, bool summary, OriginalRulesEffectProducer producer, Func<bool> owns)
    {
        if (!owns()) return false;
        var assignment = summary ? Interlocked.Increment(ref mailRulePreviewSummaryAssignmentVersion) :
            Interlocked.Increment(ref mailRuleStatusAssignmentVersion);
        if (summary) producer.ExpectedRuleSummaryIntent = assignment; else producer.ExpectedRuleStatusIntent = assignment;
        long Intent() => summary ? Interlocked.Read(ref mailRulePreviewSummaryAssignmentVersion) :
            Interlocked.Read(ref mailRuleStatusAssignmentVersion);
        bool OwnsStore() => owns() && Intent() == assignment;
        var old = summary ? mailRulePreviewSummary : mailRuleStatus;
        if (string.Equals(old, value, StringComparison.Ordinal)) return OwnsStore();
        var property = summary ? nameof(MailRulePreviewSummary) : nameof(MailRuleStatus);
        OnPropertyChanging(property);
        if (!OwnsStore()) return false;
        if (summary) mailRulePreviewSummary = value; else mailRuleStatus = value;
        var publication = summary ? Interlocked.Increment(ref mailRulePreviewSummaryPublicationVersion) :
            Interlocked.Increment(ref mailRuleStatusPublicationVersion);
        bool OwnsNotification() => OwnsStore() && (summary ? Interlocked.Read(ref mailRulePreviewSummaryPublicationVersion) :
            Interlocked.Read(ref mailRuleStatusPublicationVersion)) == publication;
        if (!OwnsNotification()) return false;
        NotifyRulesSettingsSummariesChanged(OwnsNotification);
        if (!OwnsNotification()) return false;
        OnPropertyChanged(property);
        return OwnsNotification();
    }

    private void FlushPendingOriginalRulesAuditPublications(long operationId, Func<bool> owns)
    {
        var publications = mailRulesApplyResultLedger.Read(operationId)?.Publications;
        if (publications is null) return;
        foreach (var publication in publications)
        {
            if (!owns()) return;
            if (publication.Fact is not MailRulesApplyAuditPublicationFact ||
                publication.Kind != MailRulesApplyPublicationProgressKind.Pending) continue;
            if (!mailRulesApplyResultLedger.TryClaim(operationId, publication.Sequence, out var claimed)) continue;
            var committed = false;
            try { committed = PublishOriginalRulesEffectAudit((MailRulesApplyAuditPublicationFact)claimed!, owns); }
            finally { mailRulesApplyResultLedger.Complete(operationId, publication.Sequence, committed); }
            if (!committed || !owns()) return;
        }
    }

    private void FlushPendingOriginalRulesAuditPublicationsForAllEffects(Func<bool> owns)
    {
        foreach (var effect in mailRulesApplyResultLedger.ReadOriginalEffects())
        {
            if (!owns()) return;
            FlushPendingOriginalRulesAuditPublications(effect.OperationId, owns);
        }
    }

    private bool PublishOriginalRulesEffectAudit(MailRulesApplyAuditPublicationFact fact, Func<bool> owns)
    {
        if (!owns()) return false;
        var entry = new AuditLogEntryViewModel(fact.ObservedAt, fact.Actor, fact.Action, fact.Target);
        // An observer may throw after insertion. One-shot Unconfirmed progress
        // then holds automatic replay; it never asserts that insertion was absent.
        if (!MutateMailRefreshCollection(AuditLog, () => AuditLog.Insert(0, entry), owns)) return false;
        while (AuditLog.Count > 100)
            if (!MutateMailRefreshCollection(AuditLog, () => AuditLog.RemoveAt(AuditLog.Count - 1), owns)) return false;
        return owns();
    }
}
