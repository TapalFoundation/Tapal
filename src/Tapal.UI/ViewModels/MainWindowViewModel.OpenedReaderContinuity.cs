using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // One original detail graph, moved from the still-held reader. This is
    // neither a second reader nor a current-result/action authority token.
    private sealed class OpenedMailReaderCustody(
        MailReaderCompletion original, Func<bool> sourceCurrent,
        long selectionSetter, long visibleSelectionInput)
    {
        internal readonly MailReaderCompletion Original = original;
        internal readonly MessageDetailViewModel Detail = original.VerifiedDetail!;
        internal readonly Func<bool> SourceCurrent = sourceCurrent;
        internal readonly long VisibleSelectionInput = visibleSelectionInput;
        internal long SelectionSetter = selectionSetter;
        internal bool Accepted;
        internal bool ResultsObserved;
        internal bool OutsideResults;
        internal Exception? RetirementFailure;
    }

    private OpenedMailReaderCustody? openedMailReader;
    // A throwing original native Dispose is not repaired by a later no-op.
    // The exact graph and the rows' pre-call native operands remain retained.
    private OpenedMailReaderCustody? openedMailReaderRetirementDebt;

    private bool OwnsOpenedMailReader(OpenedMailReaderCustody opened) =>
        !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        ReferenceEquals(openedMailReader, opened) && opened.Accepted &&
        opened.RetirementFailure is null && opened.SourceCurrent() &&
        selectedMessageSetterRevision == opened.SelectionSetter &&
        Interlocked.Read(ref visibleSelectedMessageInputRevision) == opened.VisibleSelectionInput &&
        selectedMessage is null &&
        ReferenceEquals(selectedMessageDetail, MessageDetailViewModel.Empty);

    private OpenedMailReaderCustody? CurrentOpenedMailReader =>
        openedMailReader is { } opened && OwnsOpenedMailReader(opened) ? opened : null;

    public bool HasOpenedReaderContext => CurrentOpenedMailReader is not null;
    public string OpenedReaderContextLabel => CurrentOpenedMailReader is { } opened
        ? ShellLocalization[!opened.ResultsObserved ? "mail.reader.opened.unconfirmed" :
            opened.OutsideResults ? "mail.reader.opened.outside" : "mail.reader.opened.member"].Text
        : string.Empty;

    private OpenedMailReaderCustody? PrepareOpenedMailReaderCustody(
        MailReaderCompletion completion, Func<bool> sourceCurrent)
    {
        // Fresh staged detail has no public remote/attachment source admission.
        // Never move an already released graph merely because its ID matches.
        if (statusPresentationActor is not { IsCurrentActor: true } ||
            !mailContentPresentationLeaseGate.IsHeld ||
            openedMailReader is not null || openedMailReaderRetirementDebt is not null ||
            completion.Kind != MailReaderCompletionKind.VerifiedContent ||
            completion.StoredReadObservation is not { } observed ||
            completion.OriginalProducer is null || completion.OriginalRetirement is null ||
            completion.AutoMarkReadSource is not { } source ||
            completion.Row is not { } row || completion.VerifiedDetail is not { } detail ||
            !OwnsVerifiedMailReaderCompletion(completion) || !sourceCurrent() ||
            !ReferenceEquals(row.Summary, observed.After) ||
            row.SummaryRevision != observed.AfterRevision ||
            !string.Equals(detail.AccountId, source.AccountId, StringComparison.Ordinal) ||
            !string.Equals(detail.MessageId, source.MessageId, StringComparison.Ordinal) ||
            !string.Equals(detail.LocalIncarnationToken, source.MessageLocalIncarnationToken,
                StringComparison.Ordinal) ||
            !string.Equals(detail.SelectedOriginalAccountIncarnationId, source.AccountIncarnationId,
                StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(detail.SelectedOriginalContentWitness) ||
            string.IsNullOrWhiteSpace(detail.SelectedOriginalAccountIncarnationId)) return null;
        return new(completion, sourceCurrent, selectedMessageSetterRevision,
            Interlocked.Read(ref visibleSelectedMessageInputRevision));
    }

    private bool TryMoveOpenedMailReader(OpenedMailReaderCustody opened, Func<bool> originalCurrent)
    {
        if (statusPresentationActor is not { IsCurrentActor: true } ||
            !originalCurrent() || !opened.SourceCurrent() || opened.Accepted ||
            openedMailReader is not null || openedMailReaderRetirementDebt is not null ||
            !mailContentPresentationLeaseGate.IsHeld ||
            !OwnsVerifiedMailReaderCompletion(opened.Original) ||
            opened.Original.OriginalProducer?.IsCompletedSuccessfully != true ||
            opened.Original.OriginalRetirement?.IsCompletedSuccessfully != true ||
            opened.SelectionSetter != selectedMessageSetterRevision ||
            opened.VisibleSelectionInput != Interlocked.Read(ref visibleSelectedMessageInputRevision))
            return false;
        // Reserve all fallible revision arithmetic before the first mutation.
        var nextSelectionSetter = checked(selectedMessageSetterRevision + 1);
        var nextSelectionStorage = checked(selectedMessageStorageRevision + 1);
        var nextDetailSetter = checked(selectedMessageDetailSetterRevision + 1);
        var nextDetailStorage = checked(selectedMessageDetailStorageRevision + 1);
        // No callbacks, allocation, cancellation or native calls inside move.
        opened.Accepted = true;
        opened.SelectionSetter = nextSelectionSetter;
        openedMailReader = opened; // escaped sole owner BEFORE old slot clears
        selectedMessage = null;
        selectedMessageDetail = MessageDetailViewModel.Empty;
        selectedMessageSetterRevision = nextSelectionSetter;
        selectedMessageStorageRevision = nextSelectionStorage;
        selectedMessageDetailSetterRevision = nextDetailSetter;
        selectedMessageDetailStorageRevision = nextDetailStorage;
        selectedMessageLink = null;
        selectedMessageLabel = null;
        Volatile.Write(ref verifiedMailReaderReceipt, null);
        return OwnsOpenedMailReader(opened);
    }

    private bool AdvanceOpenedMailReaderSelection(OpenedMailReaderCustody opened, long expectedSetter)
    {
        // Only the existing page's exact null projection may advance this
        // witness. A reentrant nonnull/equal input is never adopted as A.
        if (!ReferenceEquals(openedMailReader, opened) ||
            !opened.SourceCurrent() || selectedMessage is not null ||
            selectedMessageSetterRevision != expectedSetter ||
            expectedSetter != checked(opened.SelectionSetter + 1) ||
            opened.VisibleSelectionInput != Interlocked.Read(ref visibleSelectedMessageInputRevision))
            return false;
        opened.SelectionSetter = expectedSetter;
        return OwnsOpenedMailReader(opened);
    }

    private async Task<MailReaderCompletion> StageOpenedReaderBeforeReconciliationAsync(
        FilesPageProducerCoordinator.Flight flight, MailReaderCompletion completion)
    {
        var outcome = await mailContentReaderFlights!.TryPublishAsync(flight, current =>
            current() && mailContentPresentationLeaseGate.IsHeld &&
            TryInstallVerifiedMailReaderReceipt(completion, current));
        return outcome == MailContentActorPublicationKind.CommittedCurrent ? completion :
            completion with { Kind = MailReaderCompletionKind.HeldUnverified, VerifiedDetail = null };
    }

    private async Task<MailReaderCompletion> PublishRetainedOpenedReaderForPageAsync(
        OpenedMailReaderCustody opened, MailReaderAdmissionWitness pageReader,
        bool completeAbsence, Func<Func<Func<bool>, bool>, Task<bool>> publish)
    {
        var held = new MailReaderCompletion(MailReaderCompletionKind.HeldUnverified,
            pageReader.Account.SetterRevision, pageReader.Account.Account,
            pageReader.ReaderGeneration, null, null, opened.Original.AutoMarkReadEffect,
            opened.Original.AutoMarkReadSource, opened.Original.AutoMarkReadQueueOperationId,
            StoredReadObservation: opened.Original.StoredReadObservation);
        var completion = held with { Kind = MailReaderCompletionKind.RetainedOpenedContent,
            VerifiedDetail = opened.Detail, Opened = opened };
        var accepted = await publish(current =>
        {
            if (!current() || !OwnsOpenedMailReader(opened) ||
                !OwnsMailReaderAdmissionWitness(pageReader)) return false;
            opened.ResultsObserved = true;
            opened.OutsideResults = completeAbsence;
            return TryInstallVerifiedMailReaderReceipt(completion, current);
        });
        return accepted ? completion : held;
    }

    private bool PublishOpenedReaderReconciliationHeld(
        MailReaderCompletion original, Func<bool> originalCurrent) =>
        PublishOpenedReaderReconciliationHeld(() => originalCurrent() &&
            OwnsVerifiedMailReaderCompletion(original));

    private bool PublishOpenedReaderReconciliationHeld(Func<bool> originalCurrent)
    {
        if (statusPresentationActor is not { IsCurrentActor: true } ||
            !originalCurrent() || !mailContentPresentationLeaseGate.IsHeld) return false;
        var before = MailLoading.CaptureTransitionWitness();
        LoadingStateViewModel.TransitionWitness? admitted = null;
        bool Current() => originalCurrent() && mailContentPresentationLeaseGate.IsHeld &&
            MailLoading.OwnsTransitionWitness(admitted ?? before);
        if (!ConfirmAssistantStatusTransition(MailLoading.TrySetOwned(
                LoadingStateKind.Error, ShellLocalization["mail.reader.opened.held"].Text,
                Current, before, out admitted))) return false;
        if (!Current()) return false;
        NotifyMailStateChanged(Current);
        return Current();
    }

    private void RetireOpenedMailReaderUnless(OpenedMailReaderCustody? retained)
    {
        var prior = openedMailReader;
        if (prior is null)
        {
            if (openedMailReaderRetirementDebt?.RetirementFailure is { } debt)
                ExceptionDispatchInfo.Capture(debt).Throw();
            if (openedMailReaderRetirementDebt is not null)
                throw new InvalidOperationException("Opened-reader retirement remains unconfirmed.");
            return;
        }
        if (ReferenceEquals(prior, retained)) return;
        // Mask eligibility before any opaque native return. A failure retains
        // the actual resource graph; no new reader may allocate another graph.
        openedMailReader = null;
        Volatile.Write(ref verifiedMailReaderReceipt, null);
        openedMailReaderRetirementDebt = prior;
        ExceptionDispatchInfo? first = null;
        try
        {
            foreach (var image in prior.Detail.RemoteImages)
            {
                try
                {
                    if (image.RemoteRetirementFailure is { } existing)
                        ExceptionDispatchInfo.Capture(existing).Throw();
                    image.Dispose();
                    if (image.HasUnconfirmedRetiredPresentation)
                        throw new InvalidOperationException("An opened image retirement did not return.");
                }
                catch (Exception error)
                { first ??= ExceptionDispatchInfo.Capture(error); prior.RetirementFailure ??= error; }
            }
            foreach (var attachment in prior.Detail.Attachments)
            {
                try
                {
                    if (attachment.PreviewRetirementFailure is { } existing)
                        ExceptionDispatchInfo.Capture(existing).Throw();
                    attachment.Dispose();
                    if (attachment.HasUnconfirmedRetiredPreview)
                        throw new InvalidOperationException("An opened attachment retirement did not return.");
                }
                catch (Exception error)
                { first ??= ExceptionDispatchInfo.Capture(error); prior.RetirementFailure ??= error; }
            }
        }
        catch (Exception error)
        { first ??= ExceptionDispatchInfo.Capture(error); prior.RetirementFailure ??= error; }
        if (first is null) openedMailReaderRetirementDebt = null;
        first?.Throw();
    }
}
