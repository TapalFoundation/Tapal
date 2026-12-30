using System.Runtime.ExceptionServices;
using CommunityToolkit.Mvvm.Input;
using Tapal.Core.Contracts;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

// Complete closed original data for ordinary/native accessible Review. No live
// request, retry, provider-delivery or Undo authority is exposed by this card.
// Closed data for exact capture cache reconciliation. The actual retained
// result and configured profile binding supply this tuple; it is no live issuer.
internal sealed record OriginalRulesCaptureCardIdentity(string ExecutionId, string ProfileFingerprint,
    string DatabaseEpoch, string RequestFingerprint, string CaptureSha256, int RosterFormatVersion,
    RuleOriginalEncodedPreviewCapture Capture);

public sealed record OriginalRulesResultCard(string ExecutionId, string Title, string Details,
    long? OperationId, long Revision, bool IsEffect, bool KnownLocalOutcome,
    bool ContinuityVerifiedAtRead, RuleOriginalHistoryEntry? HistoricalOriginal)
{
    internal string SourceKey { get; init; } = string.Empty;
    public bool IsOriginalUndo { get; init; }
    internal OriginalRulesCaptureCardIdentity? CaptureIdentity { get; init; }
    internal OriginalCaptureResultSnapshot? CaptureSnapshot { get; init; }
    internal OriginalRulesResultCard? CaptureSessionFacts { get; init; }
    internal string? DetailsBeforeLatestReadNotice { get; init; }
}

public sealed partial class MainWindowViewModel
{
    private IReadOnlyList<OriginalRulesResultCard> originalRulesResultCards = Array.AsReadOnly(Array.Empty<OriginalRulesResultCard>());
    private OriginalRulesResultCard? selectedOriginalRulesResult;
    private RuleOriginalHistoryListing? retainedOriginalRulesHistory;
    private long originalRulesResultIntent, originalRulesResultStorageRevision, reviewedOriginalResultStorageRevision;
    private int originalRulesResultReviewHeld = 1, originalRulesResultAnnouncementDepth;
    private bool originalRulesLatestHistoryReadHeld, originalRulesLatestHistoryReadVerified;
    private string originalRulesResultStatus = "Load saved originals to review earlier outcomes. Reading history never repeats Apply.";
    private AsyncRelayCommand? loadOriginalRulesResultsCommand, reviewOriginalRulesResultCommand;
    private RelayCommand? acknowledgeOriginalRulesResultCommand;
    public IAsyncRelayCommand LoadOriginalMailRulesResultsCommand => loadOriginalRulesResultsCommand ??= new(LoadOriginalMailRulesResultsAsync);
    public IAsyncRelayCommand ReviewOriginalMailRulesResultCommand => reviewOriginalRulesResultCommand ??= new(ReviewSelectedOriginalMailRulesResultAsync);
    public IRelayCommand AcknowledgeOriginalMailRulesResultCommand => acknowledgeOriginalRulesResultCommand ??= new(AcknowledgeOriginalRulesResult, CanAcknowledgeOriginalRulesResult);
    public IReadOnlyList<OriginalRulesResultCard> MailRulesOriginalResults => originalRulesResultCards;
    public OriginalRulesResultCard? SelectedMailRulesOriginalResult
    {
        get => selectedOriginalRulesResult;
        set
        {
            var intent = checked(++originalRulesResultIntent);
            bool Current() => intent == originalRulesResultIntent && !disposed;
            HoldOriginalRulesResultReview();
            if (value is not null && !originalRulesResultCards.Any(card => ReferenceEquals(card, value))) return;
            OnPropertyChanging(nameof(SelectedMailRulesOriginalResult)); if (!Current()) return;
            selectedOriginalRulesResult = value; originalRulesResultStorageRevision = checked(originalRulesResultStorageRevision + 1);
            OnPropertyChanged(nameof(SelectedMailRulesOriginalResult)); if (!Current()) return;
            NotifyOriginalRulesResultTail(Current);
        }
    }
    public string MailRulesOriginalResultDetails => selectedOriginalRulesResult?.Details ?? "No original selected.";
    public string MailRulesOriginalResultStatus => originalRulesResultStatus;
    public string MailRulesOriginalResultListText => string.Join("\n", originalRulesResultCards.Select(card => card.Title));
    // A stable displayed-data stamp, not continuity/effect permission.
    public string MailRulesOriginalResultDisplayStamp => originalRulesResultStorageRevision.ToString(System.Globalization.CultureInfo.InvariantCulture) + "-" + originalRulesResultIntent.ToString(System.Globalization.CultureInfo.InvariantCulture) + "-" + originalRulesResultReviewHeld;
    public int UnconfirmedOriginalMailRulesCount => originalRulesResultCards.Count(card => card.IsEffect && !card.KnownLocalOutcome);
    public bool HasUnconfirmedOriginalMailRules => UnconfirmedOriginalMailRulesCount > 0;
    public string OriginalMailRulesReconciliationSummary => originalRulesResultCards.Count == 0
        ? "No saved original Mail Rules outcomes loaded."
        : HasUnconfirmedOriginalMailRules
            ? $"{UnconfirmedOriginalMailRulesCount} original Mail Rules outcome(s) remain unconfirmed; review saved history before running another Apply."
            : $"{originalRulesResultCards.Count} original Mail Rules outcome(s) retained with known local disposition.";
    public bool CanAcknowledgeOriginalMailRulesResult => CanAcknowledgeOriginalRulesResult();

    private void HoldOriginalRulesResultReview()
    {
        originalRulesResultReviewHeld = 1; reviewedOriginalResultStorageRevision = 0;
        if (selectedOriginalRulesResult is { OperationId: { } operation } card)
        {
            if (card.IsOriginalUndo) mailRulesApplyResultLedger.HoldOriginalUndoObservation(operation, card.Revision);
            else if (card.IsEffect) mailRulesApplyResultLedger.HoldOriginalEffectObservation(operation, card.Revision);
            else mailRulesApplyResultLedger.HoldOriginalCaptureObservation(operation, card.Revision);
        }
    }
    private bool CanAcknowledgeOriginalRulesResult()
    {
        if (disposed || originalRulesResultReviewHeld != 0 || reviewedOriginalResultStorageRevision != originalRulesResultStorageRevision ||
            selectedOriginalRulesResult is not { OperationId: { } operation, KnownLocalOutcome: true } card) return false;
        if (card.IsOriginalUndo)
        {
            var undo=mailRulesApplyResultLedger.ReadOriginalUndo(operation);
            return undo is {OwnersSettled:true,ActualCallerProducerComplete:true,KnownResult:not null,ActualEndProducerJoined:true,
                EndAcknowledged:true,AllOwnerRetirementsAttempted:true,OwnerRetirementFailed:false} && undo.Revision==card.Revision &&
                mailRulesApplyResultLedger.ReadOriginalUndoPublications(operation).All(p=>p.Kind==MailRulesApplyPublicationProgressKind.Committed);
        }
        if (!card.IsEffect)
        {
            var exact = mailRulesApplyResultLedger.ReadOriginalCapture(operation);
            return exact is { OwnersSettled: true, ActualCallerProducerComplete: true, KnownResult: not null } && exact.Revision == card.Revision;
        }
        var effect = mailRulesApplyResultLedger.ReadOriginalEffect(operation);
        return mailRulesApplyResultLedger.AreOriginalEffectPublicationsSettled(operation) && effect is { OwnersSettled: true, ActualCallerProducerComplete: true, KnownResult: not null,
            ActualEndProducerJoined: true, EndAcknowledged: true, AllOwnerRetirementsAttempted: true, OwnerRetirementFailed: false } && effect.Revision == card.Revision;
    }
    // Shared actual Execute fence for ACK and a separately reviewed original
    // Undo consumer. Query eligibility deliberately remains independent.
    private bool CanInvokeOriginalRulesReviewedResultAction() => !disposed && originalRulesResultAnnouncementDepth == 0 &&
        originalRulesResultReviewHeld == 0 && reviewedOriginalResultStorageRevision == originalRulesResultStorageRevision;
    private void AcknowledgeOriginalRulesResult()
    {
        // Query eligibility remains true for the successful final notification.
        // Actual ordinary/native execution waits for that entire actor handoff
        // and its fail-closed retirement; nested callbacks cannot consume it.
        if (!CanInvokeOriginalRulesReviewedResultAction() || !CanAcknowledgeOriginalRulesResult() ||
            selectedOriginalRulesResult is not { OperationId: { } operation } card) return;
        // Only private presentation capacity may retire. SQL/native original
        // history, pending typed Undo/audit facts, and the stable ID remain.
        var retired = false;
        if (card.IsOriginalUndo)
        {
            if (mailRulesApplyResultLedger.MarkOriginalUndoObserved(operation, card.Revision))
                retired = mailRulesApplyResultLedger.TryRetireObservedOriginalUndo(operation, card.Revision);
        }
        else if (card.IsEffect)
        {
            if (mailRulesApplyResultLedger.MarkOriginalEffectObserved(operation, card.Revision))
                retired = mailRulesApplyResultLedger.TryRetireObservedOriginalEffect(operation, card.Revision);
        }
        else if (mailRulesApplyResultLedger.MarkOriginalCaptureObserved(operation, card.Revision))
            retired = mailRulesApplyResultLedger.TryRetireObservedOriginalCapture(operation, card.Revision);
        HoldOriginalRulesResultReview();
        if (retired)
        {
            var intent = checked(++originalRulesResultIntent);
            var rebuilt = BuildOriginalRulesResultCards()
                .Where(existing => existing.OperationId != operation)
                .ToArray();
            _ = SetOriginalRulesResultCards(
                Array.AsReadOnly(rebuilt),
                "Original result acknowledged; immutable SQL history remains available for Review.",
                () => !disposed && intent == originalRulesResultIntent);
            OnPropertyChanged(nameof(OriginalMailRulesRetainedUndoFactCount));
            OnPropertyChanged(nameof(OriginalMailRulesUndoAvailability));
        }
        acknowledgeOriginalRulesResultCommand?.NotifyCanExecuteChanged();
    }

    private bool SetOriginalRulesResultCards(IReadOnlyList<OriginalRulesResultCard> cards, string status, Func<bool> owns)
    {
        if (!owns() || cards.Count > 1088) return false;
        HoldOriginalRulesResultReview();
        var priorSelection = selectedOriginalRulesResult; var priorKey = priorSelection?.SourceKey;
        OnPropertyChanging(nameof(MailRulesOriginalResults)); if (!owns()) return false;
        originalRulesResultCards = cards; originalRulesResultStorageRevision = checked(originalRulesResultStorageRevision + 1);
        OnPropertyChanged(nameof(MailRulesOriginalResults)); if (!owns()) return false;
        var selected = cards.FirstOrDefault(card => card.SourceKey == priorKey) ??
            (priorSelection is null ? null : cards.FirstOrDefault(card => OriginalRulesResultText.IsExactCaptureSuccessor(priorSelection, card))) ?? cards.FirstOrDefault();
        OnPropertyChanging(nameof(SelectedMailRulesOriginalResult)); if (!owns()) return false;
        selectedOriginalRulesResult = selected;
        OnPropertyChanged(nameof(SelectedMailRulesOriginalResult)); if (!owns()) return false;
        OnPropertyChanging(nameof(MailRulesOriginalResultStatus)); if (!owns()) return false;
        originalRulesResultStatus = status;
        OnPropertyChanged(nameof(MailRulesOriginalResultStatus)); if (!owns()) return false;
        return NotifyOriginalRulesResultTail(owns);
    }
    private bool NotifyOriginalRulesResultTail(Func<bool> owns)
    {
        foreach (var name in new[] { nameof(MailRulesOriginalResultDetails), nameof(MailRulesOriginalResultListText), nameof(MailRulesOriginalResultDisplayStamp), nameof(UnconfirmedOriginalMailRulesCount), nameof(HasUnconfirmedOriginalMailRules), nameof(OriginalMailRulesReconciliationSummary), nameof(CanAcknowledgeOriginalMailRulesResult) })
        { if (!owns()) return false; OnPropertyChanged(name); if (!owns()) return false; }
        if(!owns())return false;
        OnPropertyChanged(nameof(CanUndoOriginalMailRulesMoves));if(!owns())return false;
        undoOriginalRulesMovesCommand?.NotifyCanExecuteChanged();if(!owns())return false;
        acknowledgeOriginalRulesResultCommand?.NotifyCanExecuteChanged();
        return owns();
    }
    private async Task<bool> PublishOriginalRulesResultStepAsync(Func<bool> step)
    {
        Exception? first = null; var completed = false;
        var returned = false;
        try
        {
            returned = await PublishMailContentRefreshProjectionAsync(() =>
            {
                try { completed = step(); return completed; }
                catch (Exception error) { first ??= error; throw; }
            }, CancellationToken.None);
        }
        catch (Exception error) { first ??= error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return returned && completed;
    }

    private async Task LoadOriginalMailRulesResultsAsync()
    {
        if (!TryBeginMailRulesAction()) return;
        try { await LoadOriginalMailRulesResultsCoreAsync(); }
        finally { mailRulesActionGate.Release(); }
    }
    private async Task LoadOriginalMailRulesResultsCoreAsync()
    {
        using var operation = BeginMailRulesApplyOperation();
        var intent = checked(++originalRulesResultIntent);
        bool Owns() => OwnsOriginalRulesApplyLease(operation) && intent == originalRulesResultIntent;
        Task<RuleOriginalHistoryListing>? actual = null; Exception? first = null; RuleOriginalHistoryListing? observed = null;
        originalRulesLatestHistoryReadHeld = true; originalRulesLatestHistoryReadVerified = false;
        try
        {
            _ = await PublishOriginalRulesResultStepAsync(() =>
            {
                if (!Owns()) return false;
                actual = commandService.ListOriginalMailRuleHistoryAsync(CancellationToken.None);
                return true;
            });
        }
        catch (Exception error) { first = error; }
        finally
        {
            // The actual started read always settles, including publication
            // refusal/fault after launch. Apply remains retained through it.
            if (actual is not null)
            {
                try { observed = await actual; retainedOriginalRulesHistory = observed;
                    originalRulesLatestHistoryReadVerified = observed.ContinuityVerified;
                    originalRulesLatestHistoryReadHeld = !observed.CompleteLocalListing || !observed.ContinuityVerified || observed.Failure is not null; }
                catch (RuleOriginalHistoryReadKnownException known)
                { observed = known.Result; retainedOriginalRulesHistory = observed;
                    originalRulesLatestHistoryReadVerified = observed.ContinuityVerified; first ??= known.InnerException ?? known; }
                catch (Exception error) { first ??= error; }
            }
        }
        try
        {
            var cards = BuildOriginalRulesResultCards();
            var status = !originalRulesLatestHistoryReadHeld && observed?.ContinuityVerified == true
                ? "Complete saved original history matched the existing profile at read time. Select an original and Review its complete facts."
                : originalRulesLatestHistoryReadVerified
                    ? "The complete history matched at read time; later read retirement is held. These closed facts remain verified at that read and grant no current retry or Undo."
                    : "The latest history read is held or unconfirmed. Earlier retained facts keep their stated read-time classification and were not verified by this attempt; reading them grants no retry or Undo.";
            _ = await PublishOriginalRulesResultStepAsync(() =>
            {
                if (!Owns()) return false;
                FlushPendingOriginalRulesAuditPublicationsForAllEffects(Owns);
                return SetOriginalRulesResultCards(cards, status, Owns);
            });
        }
        catch (Exception error) { first ??= error; }
        finally { if (intent == originalRulesResultIntent) HoldOriginalRulesResultReview(); }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        // Read/retirement uncertainty remains represented on retained cards,
        // while the exact earliest failure still reaches the actual caller.
    }
    private Task ReviewSelectedOriginalMailRulesResultAsync() => ReviewSelectedOriginalMailRulesResultAsync(false);
    private async Task ReviewSelectedOriginalMailRulesResultAsync(bool requireNativeReadback)
    {
        if (!TryBeginMailRulesAction()) return;
        try { await ReviewSelectedOriginalMailRulesResultCoreAsync(requireNativeReadback); }
        finally { mailRulesActionGate.Release(); }
    }
    private async Task ReviewSelectedOriginalMailRulesResultCoreAsync(bool requireNativeReadback = false)
    {
        using var operation = BeginMailRulesApplyOperation();
        var intent = checked(++originalRulesResultIntent); var selected = selectedOriginalRulesResult;
        bool Owns() => OwnsOriginalRulesApplyLease(operation) && intent == originalRulesResultIntent;
        HoldOriginalRulesResultReview();
        if (selected is null) return;
        var announced = false; var announcementEntered = false; Exception? first = null;
        originalRulesLatestHistoryReadHeld = true; originalRulesLatestHistoryReadVerified = false;
        Task<RuleOriginalHistoryListing>? actualRead = null;
        try
        {
            try
            {
                _ = await PublishOriginalRulesResultStepAsync(() =>
                {
                    if (!Owns()) return false;
                    var request = OriginalRulesReviewRequest(selected);
                    actualRead = request is null ? commandService.ListOriginalMailRuleHistoryAsync(CancellationToken.None)
                        : commandService.ReviewOriginalMailRuleHistoryAsync(request, CancellationToken.None);
                    return true;
                });
            }
            catch (Exception error) { first ??= error; }
            finally
            {
                if (actualRead is not null)
                {
                    try { var actual = await actualRead; retainedOriginalRulesHistory = actual;
                        originalRulesLatestHistoryReadVerified = actual.ContinuityVerified;
                        originalRulesLatestHistoryReadHeld = !actual.CompleteLocalListing || !actual.ContinuityVerified || actual.Failure is not null; }
                    catch (RuleOriginalHistoryReadKnownException known)
                    { retainedOriginalRulesHistory = known.Result;
                        originalRulesLatestHistoryReadVerified = known.Result.ContinuityVerified; first ??= known.InnerException ?? known; }
                    catch (Exception error) { first ??= error; }
                }
            }
            // Refresh session facts after settlement; no earlier card version
            // can acknowledge a changed result or later publication progress.
            var cards = BuildOriginalRulesResultCards();
            if (!await PublishOriginalRulesResultStepAsync(() => SetOriginalRulesResultCards(cards,
                originalRulesLatestHistoryReadHeld
                    ? originalRulesLatestHistoryReadVerified
                        ? "The complete Review history matched at read time; later read retirement is held. The closed facts keep that read-time verification, and no action is repeated."
                        : "The latest Review read is held or unconfirmed. Earlier retained facts keep their stated read-time classification and were not verified by this attempt; no action is repeated."
                    : "Review shows the complete retained original facts verified at this read. Acknowledge applies only to this displayed result; no action is repeated.", Owns))) return;
            var current = selectedOriginalRulesResult; var revision = originalRulesResultStorageRevision;
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            if (actualRead is null || current is null || current.ExecutionId != selected.ExecutionId) return;
            originalRulesResultAnnouncementDepth = checked(originalRulesResultAnnouncementDepth + 1);
            announcementEntered = true;
            var finalPublished = await PublishOriginalRulesResultStepAsync(() =>
            {
                if (!Owns() || originalRulesResultStorageRevision != revision || !ReferenceEquals(selectedOriginalRulesResult, current) ||
                    MailRulesOriginalResultDetails != current.Details || !originalRulesResultCards.Any(card => ReferenceEquals(card, current))) return false;
                if (requireNativeReadback && !Tapal.App.Diagnostics.MacNativeAccessibilityBridge.MatchesOriginalRulesResultReadback(
                    MailRulesOriginalResultListText, MailRulesOriginalResultDetails, MailRulesOriginalResultDisplayStamp)) return false;
                if (current.IsEffect && current.OperationId is { } opId)
                    FlushPendingOriginalRulesAuditPublications(opId, Owns);
                if (!Owns()) return false;
                reviewedOriginalResultStorageRevision = revision; originalRulesResultReviewHeld = 0;
                OnPropertyChanged(nameof(CanAcknowledgeOriginalMailRulesResult)); if (!Owns()) return false;
                OnPropertyChanged(nameof(MailRulesOriginalResultDisplayStamp)); if (!Owns()) return false;
                OnPropertyChanged(nameof(CanUndoOriginalMailRulesMoves)); if(!Owns())return false;
                undoOriginalRulesMovesCommand?.NotifyCanExecuteChanged(); if(!Owns())return false;
                AcknowledgeOriginalMailRulesResultCommand.NotifyCanExecuteChanged();
                // Commit review only after the actual final announcement returns
                // under the same displayed data/revision. Fatal exceptions are
                // held by the unconditional finally, not a filtered catch.
                announced = Owns() && originalRulesResultStorageRevision == revision && ReferenceEquals(selectedOriginalRulesResult, current);
                return announced;
            });
            announced = finalPublished && announced && Owns();
        }
        catch (Exception error) { first ??= error; announced = false; }
        finally
        {
            try
            {
                if (!announced && intent == originalRulesResultIntent)
                    try { HoldOriginalRulesResultReview(); } catch (Exception error) { first ??= error; }
            }
            finally
            {
                // Retire this invocation's contribution even when hold fails;
                // never reset a successor invocation's admission depth.
                if (announcementEntered) originalRulesResultAnnouncementDepth--;
            }
            // Early supersession returns still propagate the actual first read
            // or publication failure after fail-closed review retirement.
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
    }

    private async Task<bool> PublishOriginalRulesEffectResultAsync(OriginalRulesCallerCapture original,
        MailRulesApplyResultLedger.OriginalEffectOutcomeSlot slot, Func<bool> owns)
    {
        try
        {
            return await PublishOriginalRulesResultStepAsync(() =>
                SetOriginalRulesResultCards(BuildOriginalRulesResultCards(),
                    "Original result retained. Review the complete facts; Undo availability is separate from the SQL outcome.", owns));
        }
        catch (Exception error)
        { try { slot.RecordFirstFailure(error); } catch (Exception) { /* Preserve the actual earlier presentation failure. */ } throw; }
    }
    private async Task<bool> PublishOriginalRulesCaptureResultAsync(OriginalRulesCallerCapture original,
        MailRulesApplyResultLedger.OriginalCaptureOutcomeSlot slot)
    {
        try
        {
            return await PublishOriginalRulesResultStepAsync(() => SetOriginalRulesResultCards(BuildOriginalRulesResultCards(),
                slot.KnownResult is not null ? "Original no-effect result retained. Review the complete document, sources and held facts; no effect action was started."
                    : "Original history remains unconfirmed. The complete captured facts remain available; no eligible effect prefix was started.",
                () => OwnsOriginalRulesApplyLease(original.Operation)));
        }
        catch (Exception error)
        { try { slot.RecordFirstFailure(error); } catch (Exception) { /* Preserve the actual earlier presentation failure. */ } throw; }
    }

    private IReadOnlyList<OriginalRulesResultCard> BuildOriginalRulesResultCards()
    {
        // Earlier complete facts are closed observations. A new held attempt
        // has separate presentation context and never invents a fresh listing.
        var result = new Dictionary<string, OriginalRulesResultCard>(StringComparer.Ordinal);
        foreach (var earlier in originalRulesResultCards)
        {
            var card = earlier with { Details = earlier.DetailsBeforeLatestReadNotice ?? earlier.Details,
                DetailsBeforeLatestReadNotice = null };
            if (card.HistoricalOriginal is { } prior)
            {
                card = card with { SourceKey = OriginalRulesResultText.HistoryKey(prior) };
                if (retainedOriginalRulesHistory is { ContinuityVerified: false } latest)
                    card = card.CaptureSessionFacts is { } session
                        ? AttachOriginalHistoryRead(session, prior)
                        : OriginalRulesResultText.FromHistory(prior, latest) with
                        { OperationId = card.OperationId, Revision = card.Revision, KnownLocalOutcome = card.KnownLocalOutcome };
            }
            result[card.SourceKey] = card;
        }
        if (retainedOriginalRulesHistory is { } history)
            foreach (var row in history.Originals)
            {
                var key = OriginalRulesResultText.HistoryKey(row);
                var retained = row;
                if (!history.ContinuityVerified && result.TryGetValue(key, out var earlier) && earlier.HistoricalOriginal is { } prior)
                {
                    // The key contains the complete capture tuple. Keep actual
                    // earlier known facts/reasons through a later held read.
                    if (prior.RequestFingerprint == row.RequestFingerprint && prior.RosterSha256 == row.RosterSha256 &&
                        prior.RosterFormatVersion == row.RosterFormatVersion)
                        retained = prior with { Disposition = row.Disposition, EffectFacts = row.EffectFacts ?? prior.EffectFacts,
                            PreviewCapture = row.PreviewCapture ?? prior.PreviewCapture };
                }
                var captured = result.Values.SingleOrDefault(card => card.CaptureSnapshot is not null &&
                    card.CaptureIdentity is { } identity && OriginalRulesResultText.MatchesCaptureHistory(identity, row));
                if (captured is not null)
                {
                    // Preserve the closed session's actual failure/progress
                    // facts, and replace only its exact transitional key.
                    result.Remove(captured.SourceKey);
                    result[key] = AttachOriginalHistoryRead(captured.CaptureSessionFacts ?? captured, retained);
                }
                else result[key] = OriginalRulesResultText.FromHistory(retained, history);
            }
        foreach (var capture in mailRulesApplyResultLedger.ReadOriginalCaptures())
        {
            var card = OriginalRulesResultText.FromCapture(capture, originalRulesContinuityIssuer?.Binding);
            if (card.CaptureIdentity is { } identity)
            {
                // This same actual slot can advance from unconfirmed to known.
                // Full operation/source bytes and any prior known binding must
                // match; foreign or unresolved other slots are never evicted.
                var transitional = result.Values.Where(prior => prior.SourceKey != card.SourceKey &&
                    OriginalRulesResultText.IsExactCaptureSuccessor(prior, card)).Select(prior => prior.SourceKey).ToArray();
                foreach (var key in transitional) result.Remove(key);
                var row = retainedOriginalRulesHistory?.Originals.SingleOrDefault(row => OriginalRulesResultText.MatchesCaptureHistory(identity, row));
                if (row is not null) card = AttachOriginalHistoryRead(card, row);
            }
            result[card.SourceKey] = card;
        }
        foreach (var effect in mailRulesApplyResultLedger.ReadOriginalEffects())
        {
            var card = OriginalRulesResultText.FromEffect(effect); var request = effect.Request;
            var row = retainedOriginalRulesHistory?.Originals.SingleOrDefault(row => row.ExecutionId == request.ExecutionId &&
                row.ProfileFingerprint == request.ProfileFingerprint && row.DatabaseEpoch == request.ExpectedDatabaseEpoch &&
                row.RequestFingerprint == request.RequestFingerprint && row.RosterSha256 == request.ExpectedRosterSha256 && row.RosterFormatVersion == 1);
            if (row is not null) card = AttachOriginalHistoryRead(card, row);
            result[card.SourceKey] = card;
        }
        foreach(var undo in mailRulesApplyResultLedger.ReadOriginalUndos())
        {
            var card=OriginalRulesResultText.FromUndo(undo);var request=undo.OriginalUndo.Request;
            var row=retainedOriginalRulesHistory?.Originals.SingleOrDefault(row=>row.ExecutionId==request.UndoId &&
                row.ProfileFingerprint==request.SourceOriginal.ProfileFingerprint && row.DatabaseEpoch==request.SourceOriginal.ExpectedDatabaseEpoch &&
                row.RequestFingerprint==undo.OriginalUndo.Sha256 && row.RosterSha256==undo.OriginalUndo.Sha256 && row.RosterFormatVersion==3);
            if(row is not null)card=AttachOriginalHistoryRead(card,row);
            result[card.SourceKey]=card;
        }
        var cards = result.Values.Select(card => originalRulesLatestHistoryReadHeld ? card with
        {
            DetailsBeforeLatestReadNotice = card.Details,
            Details = (originalRulesLatestHistoryReadVerified
                ? "Latest requested history read: complete continuity matched at read time; later retirement is held. The closed facts below keep their read-time verification and grant no current authority.\n\n"
                : "Latest requested history read: held or unconfirmed. The retained facts below keep their stated read-time classification; this attempt did not independently verify them.\n\n") + card.Details
        } : card).ToArray();
        if (cards.Length > 1088) throw new InvalidDataException("Complete retained result history exceeds its finite presentation budget.");
        if (cards.Sum(card => (long)card.Details.Length + card.Title.Length) > 16777216)
            throw new InvalidDataException("Complete retained detail exceeds its finite aggregate display budget.");
        return Array.AsReadOnly(cards.OrderBy(card => card.ExecutionId, StringComparer.Ordinal).ToArray());
    }
    private OriginalRulesResultCard AttachOriginalHistoryRead(OriginalRulesResultCard card, RuleOriginalHistoryEntry row)
    {
        var verified = retainedOriginalRulesHistory?.ContinuityVerified == true;
        var session = card.CaptureSnapshot is not null ? card.CaptureSessionFacts ?? card : null;
        var source = session ?? card;
        return source with { SourceKey = OriginalRulesResultText.HistoryKey(row), HistoricalOriginal = row,
            CaptureSessionFacts = session, ContinuityVerifiedAtRead = verified,
            Title = source.Title + (verified ? " · continuity verified at read" : " · continuity unverified"),
            Details = source.Details + "\nHistorical continuity read: " + (verified ? "Complete existing-profile history matched at read time." : "Held/unverified.") +
                "\nActual observed journal head: " + retainedOriginalRulesHistory?.ObservedJournalHeadRevision +
                "\nOriginal disposition at this history read: " + row.Disposition +
                "\nRetained original held reason: " + row.HeldReason +
                "\nTerminal native publication and current Undo authority are separate; no action is repeated.\n" };
    }

    private RuleOriginalHistoryReviewRequest? OriginalRulesReviewRequest(OriginalRulesResultCard card)
    {
        if (card.HistoricalOriginal is { } history)
            return new(history.ExecutionId, history.RequestFingerprint, history.RosterSha256,
                history.RosterFormatVersion, history.DatabaseEpoch, 0);
        if (card.OperationId is not { } operation) return null;
        if(card.IsOriginalUndo && mailRulesApplyResultLedger.ReadOriginalUndo(operation) is { } undo)
        {
            var source=undo.OriginalUndo.Request.SourceOriginal;
            return new(undo.OriginalUndo.Request.UndoId,undo.OriginalUndo.Sha256,undo.OriginalUndo.Sha256,3,
                source.ExpectedDatabaseEpoch,source.MinimumJournalHeadRevision);
        }
        if (card.IsEffect && mailRulesApplyResultLedger.ReadOriginalEffect(operation) is { } effect)
        {
            var request = effect.Request;
            return new(request.ExecutionId, request.RequestFingerprint, request.ExpectedRosterSha256, 1,
                request.ExpectedDatabaseEpoch, request.MinimumJournalHeadRevision);
        }
        if (mailRulesApplyResultLedger.ReadOriginalCapture(operation)?.KnownResult is { } captured)
            return new(captured.ExecutionId, captured.RequestFingerprint, captured.CaptureSha256, captured.Capture.ActualFormatVersion,
                captured.DatabaseEpoch, captured.JournalHeadRevision);
        return null;
    }

    private void MoveOriginalRulesResultSelection(int direction)
    {
        if (disposed || originalRulesResultCards.Count == 0) return;
        var current = selectedOriginalRulesResult is null ? -1 : originalRulesResultCards.ToList().FindIndex(card => ReferenceEquals(card, selectedOriginalRulesResult));
        var index = (current + direction + originalRulesResultCards.Count) % originalRulesResultCards.Count;
        SelectedMailRulesOriginalResult = originalRulesResultCards[index];
    }
}
