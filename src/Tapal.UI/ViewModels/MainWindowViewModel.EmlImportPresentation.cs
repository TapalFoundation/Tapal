using Innvt.Framework.Core.Localization;
using Tapal.App.Services;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // This is a projection of the original import frame, never another run owner.
    // The existing lifetime gate protects scalar facts; no observer runs in it.
    private MailImportRunPresentation? displayedEmlImportPresentation;

    private sealed partial class MailImportRunPresentation
    {
        internal LocalImportRun? OriginalRun;
        internal bool PresentsEml;
        internal bool AnyMessageWriteAttempted;
        internal bool MessageWriteReceiptOutstanding;
        internal LocalImportMessageWriteResult? LastRawWriteReceipt;
        internal LocalImportMessageWriteResult? LastRecognizedWriteReceipt;
        internal LocalImportProgress? LastProgress;
        internal int ProcessedFiles, AddedMessages, DuplicateObservations, HeldMessages, SkippedFiles;
        internal int LegacyCandidateObservations;
        internal bool StopRequestAcknowledged, CancellationObserved;
        internal bool SourceDiscoveryHeld, NoSourceFilesFound;
        internal int OutcomeAttemptNumber;
        internal ImportRunOutcome? LastAttemptedOutcome, LastKnownSavedOutcome;
        internal bool? LastOutcomeSaveReceipt;
        internal Exception? LastOutcomeSaveFailure;
        internal bool OutcomePersistenceUnavailable, CheckpointUnavailable, OutcomeDeliveryFailed;
        internal bool RefreshFailed, GrantCleanupFailed, BodyJoined, RetirementConfirmed;
        internal bool PublicationUnavailable => OriginalRun?.PublicationUnavailable ?? false;
        internal Exception? PresentationFirstFailure => OriginalRun?.PresentationFirstFailure;
        internal Exception? ImportFailure, BodyFailure;

        internal void RecordEmlWriteAttempt()
        {
            lock (Owner.localImportLifetimeGate)
            {
                AnyMessageWriteAttempted = true;
                MessageWriteReceiptOutstanding = true;
                LastRawWriteReceipt = null;
            }
        }

        internal void RecordEmlRawReceipt(LocalImportMessageWriteResult receipt)
        {
            lock (Owner.localImportLifetimeGate) LastRawWriteReceipt = receipt;
        }

        // Called inside each recognized original switch branch, after its exact
        // counter increment and before review, document/write disposal or UI.
        internal void RecordEmlAcknowledgement(LocalImportMessageWriteResult receipt,
            int processed, int added, int duplicates, int held, int skipped, int legacy)
        {
            lock (Owner.localImportLifetimeGate)
            {
                LastRecognizedWriteReceipt = receipt;
                SetEmlCounts(processed, added, duplicates, held, skipped, legacy);
                MessageWriteReceiptOutstanding = false;
            }
        }

        internal void RecordEmlCounts(int processed, int added, int duplicates,
            int held, int skipped, int legacy)
        {
            lock (Owner.localImportLifetimeGate)
                SetEmlCounts(processed, added, duplicates, held, skipped, legacy);
        }

        private void SetEmlCounts(int processed, int added, int duplicates,
            int held, int skipped, int legacy)
        {
            ProcessedFiles = processed;
            AddedMessages = added;
            DuplicateObservations = duplicates;
            HeldMessages = held;
            SkippedFiles = skipped;
            LegacyCandidateObservations = legacy;
        }

        internal void RecordEmlProgress(LocalImportProgress progress, int legacy)
        {
            lock (Owner.localImportLifetimeGate)
            {
                LastProgress = progress;
                SetEmlCounts(progress.ProcessedCount, progress.ImportedCount,
                    progress.DuplicateCount, progress.ConflictCount,
                    progress.SourceSkippedCount ?? progress.ReviewCount, legacy);
            }
        }

        internal void RecordEmlStopAcknowledged()
        {
            lock (Owner.localImportLifetimeGate) StopRequestAcknowledged = true;
        }

        internal void RecordEmlCancellationObserved()
        {
            lock (Owner.localImportLifetimeGate) CancellationObserved = true;
        }

        internal void RecordEmlSourceDiscoveryHeld()
        {
            lock (Owner.localImportLifetimeGate) SourceDiscoveryHeld = true;
        }

        internal void RecordEmlEmptySourceSelection()
        {
            lock (Owner.localImportLifetimeGate) NoSourceFilesFound = true;
        }

        internal void BeginEmlOutcomeAttempt(ImportRunOutcome outcome)
        {
            lock (Owner.localImportLifetimeGate)
            {
                OutcomeAttemptNumber++;
                LastAttemptedOutcome = outcome;
                LastOutcomeSaveReceipt = null;
                LastOutcomeSaveFailure = null;
            }
        }

        internal void RecordEmlOutcomeReceipt(bool saved)
        {
            lock (Owner.localImportLifetimeGate)
            {
                LastOutcomeSaveReceipt = saved;
                if (saved) LastKnownSavedOutcome = LastAttemptedOutcome;
                else OutcomePersistenceUnavailable = true;
            }
        }

        internal void RecordEmlOutcomeFailure(Exception error)
        {
            lock (Owner.localImportLifetimeGate)
            {
                LastOutcomeSaveFailure = error;
                OutcomePersistenceUnavailable = true;
            }
        }

        internal void RecordEmlCheckpointReceipt(bool saved)
        {
            lock (Owner.localImportLifetimeGate) CheckpointUnavailable |= !saved;
        }

        internal void RecordEmlCheckpointFailure()
        {
            lock (Owner.localImportLifetimeGate) CheckpointUnavailable = true;
        }

        internal void RecordEmlOutcomeDeliveryFailure()
        {
            lock (Owner.localImportLifetimeGate) OutcomeDeliveryFailed = true;
        }

        internal void RecordEmlRefreshFailure()
        {
            lock (Owner.localImportLifetimeGate) RefreshFailed = true;
        }

        internal void RecordEmlGrantCleanupFailure()
        {
            lock (Owner.localImportLifetimeGate) GrantCleanupFailed = true;
        }

        internal void RecordEmlBodyJoined()
        {
            lock (Owner.localImportLifetimeGate) BodyJoined = true;
        }

        internal void RecordEmlBodyFailure(Exception error)
        {
            lock (Owner.localImportLifetimeGate) BodyFailure ??= error;
        }

        internal void RecordEmlImportFailure(Exception error)
        {
            lock (Owner.localImportLifetimeGate) ImportFailure ??= error;
        }

        internal void RecordEmlRetired()
        {
            lock (Owner.localImportLifetimeGate) RetirementConfirmed = true;
        }
    }

    // Product count keys/forms are local; the shared composition owns grammar.
    private string EmlImportCount(string kind, int count)
    {
        var localization = ShellLocalization;
        return localization.Composition.ResolvePlural(localization.ApplicationNamespaceId,
            "mail.import.eml.count." + kind, count).Value.Text;
    }

    private string FormatEmlImportCounts(IReadOnlyList<string> parts) => parts.Count == 0
        ? string.Empty
        : ShellLocalization.Format("mail.import.eml.count-summary." + parts.Count, parts).Text;

    private void PublishEmlImportLocalization(Func<bool> stillOwns)
    {
        var localization = ShellLocalization;
        var revision = LocalizationCaptionRevision;
        MailImportRunPresentation? presentation;
        LocalImportRun? recipient;
        lock (localImportLifetimeGate)
        {
            presentation = displayedEmlImportPresentation;
            recipient = presentation is { PresentsEml: true } ? presentation.OriginalRun : null;
        }
        if (presentation is null || recipient is null) return;
        bool Current()
        {
            if (!stillOwns() || !ReferenceEquals(ShellLocalization, localization) ||
                revision != LocalizationCaptionRevision) return false;
            lock (localImportLifetimeGate)
                return ReferenceEquals(presentation.OriginalRun, recipient) && OwnsEmlImportPresentation(presentation);
        }
        // Same finite notices, actor/close guards, marker and raw-FIRST owner.
        // Existing appearance repair can enter again; no source/action is replayed.
        PublishEmlImportNotices(recipient, Current);
    }

    private void RevokeDisplayedEmlImportPresentation()
    {
        lock (localImportLifetimeGate) displayedEmlImportPresentation = null;
    }

    private void AttachMailImportRunPresentation(MailImportRunPresentation presentation,
        LocalImportRun run, bool presentsEml = false)
    {
        lock (localImportLifetimeGate)
        {
            displayedEmlImportPresentation = null;
            if (!ReferenceEquals(run.Cancellation, presentation.Operation)) return;
            presentation.OriginalRun = run;
            presentation.PresentsEml = presentsEml;
            run.Presentation = presentation;
            if (presentsEml) displayedEmlImportPresentation = presentation;
        }
    }

    private MailImportRunPresentation? CaptureEmlImportPresentation(CancellationTokenSource operation)
    {
        lock (localImportLifetimeGate)
        {
            var presentation = localImportCancellationOwner?.Presentation;
            return presentation is { PresentsEml: true } &&
                ReferenceEquals(presentation.Operation, operation) ? presentation : null;
        }
    }

    // Read-only run identity survives edits to the next draft. This does not
    // grant current-source, headline, grant, action, or cancellation authority.
    private bool OwnsEmlImportPresentation(MailImportRunPresentation presentation) =>
        !disposed && !localImportClosed && !Volatile.Read(ref backgroundOwnedWorkClosed) &&
        ReferenceEquals(displayedEmlImportPresentation, presentation) &&
        presentation.OriginalRun is { } run && ReferenceEquals(run.Presentation, presentation);

    public bool HasEmlImportProgress
    {
        get { lock (localImportLifetimeGate) return displayedEmlImportPresentation is { } p && OwnsEmlImportPresentation(p); }
    }

    public bool HasMailImportRunPanel => IsMailImportRunning || HasEmlImportProgress;

    public string EmlImportSourceCaption
    {
        get
        {
            lock (localImportLifetimeGate)
            {
                if (displayedEmlImportPresentation is not { } p || !OwnsEmlImportPresentation(p)) return string.Empty;
                var localization = ShellLocalization;
                return localization.Format("mail.import.eml.source-caption",
                    [localization[p.CapturedSourceKindKey].Text,
                     LanguageTags.IsolateDisplaySegment(p.CapturedSourceLabel)]).Text;
            }
        }
    }

    public string EmlImportDestinationCaption
    {
        get
        {
            lock (localImportLifetimeGate)
                return displayedEmlImportPresentation is { } p && OwnsEmlImportPresentation(p)
                    ? ShellLocalization[p.CapturedDestinationCaptionKey].Text : string.Empty;
        }
    }

    public string EmlImportState
    {
        get
        {
            lock (localImportLifetimeGate)
            {
                if (displayedEmlImportPresentation is not { } p || !OwnsEmlImportPresentation(p)) return string.Empty;
                if (p.OriginalRun is { } run && (run.RetirementFailure is not null || run.CancellationDisposalFailure is not null))
                    return ShellLocalization["mail.import.eml.state.cleanup"].Text;
                if (!p.BodyJoined || !p.RetirementConfirmed)
                    return p.StopRequestAcknowledged || p.CancellationObserved ? ShellLocalization["mail.import.eml.state.stopping"].Text :
                        p.LastKnownSavedOutcome is not null ? ShellLocalization["mail.import.eml.state.finishing"].Text : ShellLocalization["mail.import.eml.state.importing"].Text;
                if (p.MessageWriteReceiptOutstanding || p.OutcomePersistenceUnavailable || p.CheckpointUnavailable ||
                    p.GrantCleanupFailed || p.ImportFailure is not null || p.BodyFailure is not null ||
                    (p.OutcomeAttemptNumber > 0 && p.LastOutcomeSaveReceipt != true)) return ShellLocalization["mail.import.eml.state.review"].Text;
                var state = p.CancellationObserved ? ShellLocalization["mail.import.eml.state.stopped"].Text : p.LastKnownSavedOutcome switch
                {
                    ImportRunOutcome.Completed => ShellLocalization["mail.import.eml.state.complete"].Text,
                    ImportRunOutcome.NeedsReview => ShellLocalization["mail.import.eml.state.review"].Text,
                    ImportRunOutcome.Failed => ShellLocalization["mail.import.eml.state.failed"].Text,
                    ImportRunOutcome.Interrupted => ShellLocalization["mail.import.eml.state.interrupted"].Text,
                    _ => ShellLocalization["mail.import.eml.state.source-finished"].Text
                };
                return EmlViewDeliveryNeedsReview(p) ? ShellLocalization.Format("mail.import.eml.state.with-view-warning", [state]).Text : state;
            }
        }
    }

    private static bool HasEmlAcknowledgementCounts(MailImportRunPresentation p) =>
        p.AnyMessageWriteAttempted || p.AddedMessages > 0 || p.DuplicateObservations > 0 ||
        p.HeldMessages > 0 || p.BodyJoined && p.RetirementConfirmed;

    public bool HasEmlImportCounts
    {
        get
        {
            lock (localImportLifetimeGate)
                return displayedEmlImportPresentation is { } p && OwnsEmlImportPresentation(p) && HasEmlAcknowledgementCounts(p);
        }
    }

    public string EmlImportCounts
    {
        get
        {
            lock (localImportLifetimeGate)
            {
                if (displayedEmlImportPresentation is not { } p || !OwnsEmlImportPresentation(p) ||
                    !HasEmlAcknowledgementCounts(p)) return string.Empty;
                var parts = new List<string>(3)
                {
                    p.AddedMessages > 0 ? EmlImportCount("added", p.AddedMessages) : ShellLocalization["mail.import.eml.counts.no-additions"].Text
                };
                if (p.DuplicateObservations > 0) parts.Add(EmlImportCount("duplicates", p.DuplicateObservations));
                if (p.HeldMessages > 0) parts.Add(EmlImportCount("held", p.HeldMessages));
                return FormatEmlImportCounts(parts);
            }
        }
    }

    private static bool HasEmlSourceObservations(MailImportRunPresentation p) =>
        p.ProcessedFiles > 0 || p.SkippedFiles > 0 || p.LegacyCandidateObservations > 0;

    public bool HasEmlImportSecondaryCounts
    {
        get
        {
            lock (localImportLifetimeGate)
                return displayedEmlImportPresentation is { } p && OwnsEmlImportPresentation(p) && HasEmlSourceObservations(p);
        }
    }

    public string EmlImportSecondaryCounts
    {
        get
        {
            lock (localImportLifetimeGate)
            {
                if (displayedEmlImportPresentation is not { } p || !OwnsEmlImportPresentation(p)) return string.Empty;
                var parts = new List<string>(3);
                if (p.ProcessedFiles > 0) parts.Add(EmlImportCount("checked", p.ProcessedFiles));
                if (p.SkippedFiles > 0) parts.Add(EmlImportCount("skipped", p.SkippedFiles));
                if (p.LegacyCandidateObservations > 0) parts.Add(EmlImportCount("legacy", p.LegacyCandidateObservations));
                return FormatEmlImportCounts(parts);
            }
        }
    }

    public string EmlImportDetail
    {
        get
        {
            lock (localImportLifetimeGate)
            {
                if (displayedEmlImportPresentation is not { } p || !OwnsEmlImportPresentation(p)) return string.Empty;
                if (p.MessageWriteReceiptOutstanding) return ShellLocalization["mail.import.eml.detail.write-unconfirmed"].Text;
                if (p.OriginalRun is { } run && (run.RetirementFailure is not null || run.CancellationDisposalFailure is not null))
                    return ShellLocalization["mail.import.eml.detail.cleanup-unconfirmed"].Text;
                if (p.OutcomePersistenceUnavailable || p.CheckpointUnavailable ||
                    (p.OutcomeAttemptNumber > 0 && p.LastOutcomeSaveReceipt != true))
                    return ShellLocalization["mail.import.eml.detail.record-review"].Text;
                if (p.GrantCleanupFailed) return ShellLocalization["mail.import.eml.detail.grant-unconfirmed"].Text;
                if (!p.AnyMessageWriteAttempted)
                {
                    // Only the actual full-body join and original retirement
                    // qualify terminal copy. A request or caught error alone
                    // cannot replace an in-flight cleanup explanation.
                    if (p.BodyJoined && p.RetirementConfirmed)
                    {
                        if (p.CancellationObserved)
                            return ShellLocalization["mail.import.eml.detail.stopped-no-write"].Text;
                        if (p.ImportFailure is not null || p.BodyFailure is not null)
                            return ShellLocalization["mail.import.eml.detail.error-no-write"].Text;
                    }
                    if (p.SourceDiscoveryHeld)
                        return ShellLocalization["mail.import.eml.detail.source-held"].Text;
                    if (p.NoSourceFilesFound)
                        return ShellLocalization["mail.import.eml.detail.source-empty"].Text;
                    // Keep precise original discovery/refusal/result copy only
                    // when actual cancel/error facts did not take precedence.
                    if (p.RunStatus is { Length: > 0 } sourceStatus)
                        return ShellLocalization.Format("mail.import.eml.detail.no-write-source", [sourceStatus]).Text;
                    return ShellLocalization["mail.import.eml.detail.no-write"].Text;
                }
                if (!p.BodyJoined || !p.RetirementConfirmed) return ShellLocalization["mail.import.eml.detail.retiring"].Text;
                if (p.ImportFailure is not null || p.BodyFailure is not null) return ShellLocalization["mail.import.eml.detail.error"].Text;
                if (p.CancellationObserved) return ShellLocalization["mail.import.eml.detail.stopped"].Text;
                return ShellLocalization["mail.import.eml.detail.retained"].Text;
            }
        }
    }

    private static bool EmlViewDeliveryNeedsReview(MailImportRunPresentation p) =>
        p.PublicationUnavailable || p.PresentationFirstFailure is not null || p.RefreshFailed || p.OutcomeDeliveryFailed;

    public bool HasEmlImportPresentationNotice
    {
        get
        {
            lock (localImportLifetimeGate)
                return displayedEmlImportPresentation is { } p && OwnsEmlImportPresentation(p) && EmlViewDeliveryNeedsReview(p);
        }
    }

    public string EmlImportPresentationNotice
    {
        get
        {
            lock (localImportLifetimeGate)
                return displayedEmlImportPresentation is { } p && OwnsEmlImportPresentation(p) && EmlViewDeliveryNeedsReview(p)
                    ? ShellLocalization["mail.import.eml.view-warning"].Text
                    : string.Empty;
        }
    }

    private LocalImportRun? CaptureLocalImportNoticeRecipient(CancellationTokenSource? operation)
    {
        lock (localImportLifetimeGate)
        {
            // Begin has a real attached run before its presenter is constructed.
            if (operation is not null && localImportCancellationOwner is { } admitted &&
                ReferenceEquals(admitted.Cancellation, operation)) return admitted;
            // End may already have retired/cleared the CTS mapping; the retained
            // read-only presenter still identifies its own original run.
            var displayed = displayedEmlImportPresentation;
            return operation is null || ReferenceEquals(displayed?.Operation, operation)
                ? displayed?.OriginalRun : null;
        }
    }

    private void PublishEmlImportRunningInvalidation(LocalImportRun? recipient,
        CancellationTokenSource? operation, Func<bool> originalRunningNoticeIsCurrent)
    {
        if (recipient is null) return;
        bool Current()
        {
            if (!originalRunningNoticeIsCurrent()) return false;
            lock (localImportLifetimeGate)
            {
                if (operation is not null)
                    return ReferenceEquals(localImportCancellationOwner, recipient) &&
                        ReferenceEquals(recipient.Cancellation, operation) &&
                        (displayedEmlImportPresentation is null ||
                         ReferenceEquals(displayedEmlImportPresentation.OriginalRun, recipient));
                return recipient.Presentation is { PresentsEml: true } p && OwnsEmlImportPresentation(p);
            }
        }
        PublishEmlImportNotices(recipient, Current);
    }

    private void PublishEmlImportPresentation(MailImportRunPresentation? presentation)
    {
        LocalImportRun? recipient;
        lock (localImportLifetimeGate)
            recipient = presentation is { PresentsEml: true } ? presentation.OriginalRun : null;
        if (recipient is null || presentation is null) return;
        bool Current()
        {
            lock (localImportLifetimeGate)
                return ReferenceEquals(presentation.OriginalRun, recipient) && OwnsEmlImportPresentation(presentation);
        }
        PublishEmlImportNotices(recipient, Current);
    }

    private void PublishEmlImportNotices(LocalImportRun recipient, Func<bool> current)
    {
        try
        {
            if (statusPresentationActor is not { IsCurrentActor: true })
            {
                lock (localImportLifetimeGate) recipient.PublicationUnavailable = true;
                return;
            }
            using var invocation = new BackgroundOwnedInvocationScope(this);
            void Notice(string propertyName)
            {
                try
                {
                    if (statusPresentationActor is { IsCurrentActor: true } && !disposed &&
                        !localImportClosed && !Volatile.Read(ref backgroundOwnedWorkClosed) && current())
                        OnPropertyChanged(propertyName);
                }
                catch (Exception error)
                {
                    // Retain FIRST at this actual catch, before later distinct
                    // notices can read the view warning. Never find a successor
                    // recipient here or append to the original legacy collector.
                    lock (localImportLifetimeGate) recipient.PresentationFirstFailure ??= error;
                }
            }
            Notice(nameof(HasMailImportRunPanel));
            Notice(nameof(HasEmlImportProgress));
            Notice(nameof(EmlImportSourceCaption));
            Notice(nameof(EmlImportDestinationCaption));
            Notice(nameof(EmlImportState));
            Notice(nameof(HasEmlImportCounts));
            Notice(nameof(EmlImportCounts));
            Notice(nameof(HasEmlImportSecondaryCounts));
            Notice(nameof(EmlImportSecondaryCounts));
            Notice(nameof(EmlImportDetail));
            Notice(nameof(HasEmlImportPresentationNotice));
            Notice(nameof(EmlImportPresentationNotice));
        }
        catch (Exception error)
        {
            lock (localImportLifetimeGate) recipient.PresentationFirstFailure ??= error;
        }
        // No replay or async work is started. Off-actor/actor-null automatic
        // terminal delivery still needs the shared pre-reserved and joined owner.
    }
}
