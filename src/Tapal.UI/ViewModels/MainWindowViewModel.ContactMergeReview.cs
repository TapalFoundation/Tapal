using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

internal sealed record ContactMergeApproval(
    ContactMergeCandidateViewModel Candidate,
    Contact[] ExpectedContacts,
    Contact MergedSurvivor,
    string[] DuplicateIds,
    string SurvivorId,
    long SurvivorSelectionRevision,
    long ScanGeneration,
    long CompanionRevision,
    long CompanionIntent,
    CompanionRailItemViewModel? Companion,
    long RawInputRevision,
    long ContactSelectionRevision,
    long CandidateSelectionRevision,
    long SearchRevision,
    string SearchText,
    long RouteRevision,
    long ProviderInteractionRevision);

internal sealed record ContactMergeKnownLocalOutcome(
    ContactMergeApproval Approval,
    ContactMergeAdmissionDisposition Disposition);

internal sealed class ContactMergeOriginalAttempt
{
    internal Task? Full;
    internal ContactMergeKnownLocalOutcome? Known;
    internal Exception? PresentationFailure;
    internal Exception? FinalFailure;
    internal bool PresentationPathClean;
    internal bool PresentationReviewed;
    internal bool OriginalFaultObserved;
}

internal sealed record ContactMergeOrdinaryCloseCapture(
    ContactMergeOriginalAttempt? Attempt,
    ContactMergeReviewPresentation? Review,
    ContactMergeResultReviewPresentation? ResultReview,
    long ReviewIntent,
    long RawInputIntent,
    int PresentationDebtCount);

internal enum ContactMergeReloadProjection
{
    None,
    SelectedContact,
    SelectedCandidate,
    SelectedProviderRoute
}

internal sealed class ContactMergeReloadInputWitness(long rawRevision)
{
    private sealed class ProjectionFrame(ContactMergeReloadProjection property, object? expectedValue,
        ProjectionFrame? parent)
    {
        internal ContactMergeReloadProjection Property { get; } = property;
        internal object? ExpectedValue { get; } = expectedValue;
        internal ProjectionFrame? Parent { get; } = parent;
        internal bool Consumed;
    }

    internal long InitialRawRevision { get; } = rawRevision;
    internal bool ForeignRawInputObserved { get; private set; }
    private ProjectionFrame? frame;

    internal void MarkForeignInput() => ForeignRawInputObserved = true;
    internal bool IsInsideConsumedSelectedContactProjection =>
        frame is { Property: ContactMergeReloadProjection.SelectedContact, Consumed: true };

    internal bool CanBegin(ContactMergeReloadProjection property, long rawRevision) =>
        !ForeignRawInputObserved && rawRevision == InitialRawRevision &&
        (frame is null ||
         property == ContactMergeReloadProjection.SelectedProviderRoute &&
         IsInsideConsumedSelectedContactProjection);

    internal void Begin(ContactMergeReloadProjection property, object? next)
    {
        // The only nested own projection is the provider route reset directly
        // derived by this exact SelectedContact Changed hook. A second user
        // setter has already advanced raw intent in its own Changing hook.
        if (frame is not null && !(property == ContactMergeReloadProjection.SelectedProviderRoute &&
                IsInsideConsumedSelectedContactProjection))
            ForeignRawInputObserved = true;
        frame = new ProjectionFrame(property, next, frame);
    }

    internal bool TryConsume(ContactMergeReloadProjection property, object? value)
    {
        if (frame is not { } current || current.Property != property || current.Consumed) return false;
        if (!ReferenceEquals(current.ExpectedValue, value))
        {
            ForeignRawInputObserved = true;
            return false;
        }
        current.Consumed = true; // Before any generated Changing/Changed callback can reenter.
        return true;
    }

    internal void End(bool expectedChange)
    {
        if (frame is not { } current)
        {
            ForeignRawInputObserved = true;
            return;
        }
        if (expectedChange != current.Consumed)
            ForeignRawInputObserved = true;
        frame = current.Parent;
    }

    internal bool Owns(long rawRevision) =>
        !ForeignRawInputObserved && frame is null &&
        rawRevision == InitialRawRevision;
}

public sealed class ContactMergeResultReviewPresentation
{
    internal ContactMergeResultReviewPresentation(ContactMergeOriginalAttempt attempt)
    {
        Attempt = attempt;
    }

    internal ContactMergeOriginalAttempt Attempt { get; }
    public string Detail =>
        "The local Contacts store confirmed this merge, but Tapal could not finish showing its result. " +
        "Provider address books were not changed. Wait for the original action to finish, then choose Done to acknowledge this display issue.";
}

public sealed class ContactMergeReviewPresentation
{
    internal ContactMergeReviewPresentation(ContactMergeApproval approval, bool isConfirmation,
        string previewText, string confirmationText, string survivorName,
        string emails, string company, string notes, string removedLocalCards, string localSourceScope)
    {
        Approval = approval;
        IsConfirmation = isConfirmation;
        PreviewText = previewText;
        ConfirmationText = confirmationText;
        SurvivorName = survivorName;
        Emails = emails;
        Company = company;
        Notes = notes;
        RemovedLocalCards = removedLocalCards;
        LocalSourceScope = localSourceScope;
    }

    internal ContactMergeApproval Approval { get; }
    public bool IsPreview => !IsConfirmation;
    public bool IsConfirmation { get; }
    public string StageTitle => IsConfirmation ? "Confirm local merge" : "Preview local merge";
    public string StageText => IsConfirmation ? ConfirmationText : PreviewText;
    public string PreviewText { get; }
    public string ConfirmationText { get; }
    public string SurvivorName { get; }
    public string Emails { get; }
    public string Company { get; }
    public string Notes { get; }
    public string RemovedLocalCards { get; }
    public string LocalSourceScope { get; }
    public string ProviderScope => "No change";

    internal ContactMergeReviewPresentation ToConfirmation() =>
        new(Approval, true, PreviewText, ConfirmationText,
            SurvivorName, Emails, Company, Notes, RemovedLocalCards, LocalSourceScope);
}

public sealed partial class MainWindowViewModel
{
    private readonly Innvt.Framework.Core.Lifetime.OperationAdmission contactMergeOriginalAdmission = new(1);
    private readonly object contactMergeOriginalCloseGate = new();
    private Task? contactMergeOriginalClose;
    private Exception? contactMergeOriginalFailure;
    private Exception? contactMergeOriginalReportingFailure;
    private ContactMergeKnownLocalOutcome? contactMergeLastKnownOutcome;
    private readonly List<ContactMergeOriginalAttempt> contactMergePresentationDebts = [];
    private ContactMergeOriginalAttempt? contactMergeCurrentAttempt;
    private ContactMergeResultReviewPresentation? contactMergeResultReview;
    private bool contactMergeCloseRequested;
    private bool contactMergeOrdinaryCloseReserved;
    private ContactMergeOrdinaryCloseCapture? contactMergeOrdinaryCloseCapture;
    private long contactMergeReviewRawInputRevision;
    private long contactMergeReviewIntentRevision;
    private ContactMergeReloadInputWitness? contactMergeActiveReloadProjection;
    private ContactMergeReviewPresentation? contactMergeReview;
    private ContactMergeCandidateViewModel? observedContactMergeReviewCandidate;
    private ContactMergeCandidateViewModel? observedContactMergeSelectionCandidate;
    private int contactMergeReviewPublicationDepth;

    public ContactMergeReviewPresentation? ContactMergeReview => contactMergeReview;
    public bool HasContactMergeReview => contactMergeReview is not null;
    public ContactMergeResultReviewPresentation? ContactMergeResultReview => contactMergeResultReview;
    public bool HasContactMergeResultReview => contactMergeResultReview is not null;

    private bool HasUnreviewedContactMergePresentationDebt() =>
        contactMergePresentationDebts.Any(attempt => !attempt.PresentationReviewed);

    private bool CanStartContactMergeOriginal() =>
        !contactMergeCloseRequested && !Volatile.Read(ref contactMergeOrdinaryCloseReserved) &&
        contactMergeResultReview is null &&
        contactMergeOriginalFailure is null && contactMergeOriginalReportingFailure is null &&
        !HasUnreviewedContactMergePresentationDebt() &&
        (contactMergePresentationDebts.Count < 32 ||
         contactMergePresentationDebts.All(IsPrunableContactMergePresentationDebt));

    private static bool IsPrunableContactMergePresentationDebt(ContactMergeOriginalAttempt attempt) =>
        attempt.PresentationReviewed && attempt.OriginalFaultObserved &&
        attempt.Full is { IsFaulted: true } &&
        attempt.PresentationFailure is not null &&
        ReferenceEquals(attempt.FinalFailure, attempt.PresentationFailure) &&
        attempt.Known?.Disposition == ContactMergeAdmissionDisposition.Applied;

    private void PruneReviewedContactMergePresentationDebts()
    {
        // Call only under the original admission/close gate. A completed,
        // explicitly reviewed Full is observed before its holder is released;
        // unresolved or mismatched debt is never evicted to make room.
        for (var index = contactMergePresentationDebts.Count - 1; index >= 0; index--)
        {
            var attempt = contactMergePresentationDebts[index];
            if (!IsPrunableContactMergePresentationDebt(attempt)) continue;
            Exception? observed = null;
            try { attempt.Full!.GetAwaiter().GetResult(); }
            catch (Exception error) { observed = error; }
            if (ReferenceEquals(observed, attempt.PresentationFailure))
                contactMergePresentationDebts.RemoveAt(index);
            else
                Interlocked.CompareExchange(ref contactMergeOriginalFailure,
                    observed ?? new InvalidOperationException("The original local merge fault could not be observed."), null);
        }
    }

    private static bool ObserveExactContactMergePresentationFault(ContactMergeOriginalAttempt attempt)
    {
        if (attempt.Full is not { IsFaulted: true } full || attempt.PresentationFailure is null)
            return false;
        try { full.GetAwaiter().GetResult(); }
        catch (Exception observed) { return ReferenceEquals(observed, attempt.PresentationFailure); }
        return false;
    }

    private void ReserveContactMergeDisposal()
    {
        // A presentation fault needs an explicit Done while the live owner can
        // still show the exact result. Do this before any cached close or native
        // retirement starts; a refused close remains retryable after Done.
        lock (contactMergeOriginalCloseGate)
        {
            if (contactMergeReviewPublicationDepth != 0 ||
                contactMergeCurrentAttempt?.Full is { IsCompleted: false } ||
                HasUnreviewedContactMergePresentationDebt() ||
                contactMergeResultReview is not null)
                throw new InvalidOperationException("Finish or review the current local merge before closing Contacts.");
            contactMergeCloseRequested = true;
        }
    }

    internal Task<bool> PrepareContactMergeOrdinaryDesktopCloseAsync()
    {
        // Ordinary desktop closure must refuse reviewable display debt before
        // App caches its shared shutdown or starts retiring profile dependencies.
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess() || disposed ||
            Volatile.Read(ref startupShutdownRequested) ||
            Volatile.Read(ref backgroundOwnedWorkClosed)) return Task.FromResult(false);
        lock (contactMergeOriginalCloseGate)
        {
            if (contactMergeOrdinaryCloseReserved) return Task.FromResult(false);
            contactMergeOrdinaryCloseCapture = null;
            Volatile.Write(ref contactMergeOrdinaryCloseReserved, true);
            var capture = new ContactMergeOrdinaryCloseCapture(contactMergeCurrentAttempt,
                contactMergeReview, contactMergeResultReview,
                Interlocked.Read(ref contactMergeReviewIntentRevision),
                contactMergeReviewRawInputRevision, contactMergePresentationDebts.Count);
            if (!MatchesContactMergeOrdinaryCloseCapture(capture))
            {
                Volatile.Write(ref contactMergeOrdinaryCloseReserved, false);
                return Task.FromResult(false);
            }
            contactMergeOrdinaryCloseCapture = capture;
            return Task.FromResult(true);
        }
    }

    internal bool TryConsumeContactMergeOrdinaryDesktopClose()
    {
        lock (contactMergeOriginalCloseGate)
            return contactMergeOrdinaryCloseCapture is { } capture &&
                MatchesContactMergeOrdinaryCloseCapture(capture);
    }

    internal void ReleaseContactMergeOrdinaryDesktopClose()
    {
        lock (contactMergeOriginalCloseGate)
        {
            contactMergeOrdinaryCloseCapture = null;
            Volatile.Write(ref contactMergeOrdinaryCloseReserved, false);
        }
    }

    private bool MatchesContactMergeOrdinaryCloseCapture(ContactMergeOrdinaryCloseCapture capture) =>
        Avalonia.Threading.Dispatcher.UIThread.CheckAccess() && !disposed &&
        !Volatile.Read(ref startupShutdownRequested) &&
        !Volatile.Read(ref backgroundOwnedWorkClosed) &&
        !contactMergeCloseRequested && contactMergeOrdinaryCloseReserved &&
        contactMergeReviewPublicationDepth == 0 &&
        !contactMergeAdmissionPending && contactMergeOriginalClose is null &&
        ReferenceEquals(capture.Attempt, contactMergeCurrentAttempt) &&
        capture.Attempt?.Full?.IsCompleted != false &&
        ReferenceEquals(capture.Review, contactMergeReview) && capture.Review is null &&
        ReferenceEquals(capture.ResultReview, contactMergeResultReview) &&
        capture.ResultReview is null &&
        capture.ReviewIntent == Interlocked.Read(ref contactMergeReviewIntentRevision) &&
        capture.RawInputIntent == contactMergeReviewRawInputRevision &&
        capture.PresentationDebtCount == contactMergePresentationDebts.Count &&
        !HasUnreviewedContactMergePresentationDebt() &&
        contactMergeOriginalFailure is null &&
        contactMergeOriginalReportingFailure is null;

    private void RetainContactMergePresentationFailure(ContactMergeOriginalAttempt attempt, Exception error)
    {
        if (attempt.Known?.Disposition != ContactMergeAdmissionDisposition.Applied)
            throw new InvalidOperationException("A display failure cannot imply a local merge ACK.", error);
        attempt.PresentationFailure = error;
        lock (contactMergeOriginalCloseGate)
            contactMergeResultReview = new(attempt);
        try { OnPropertyChanged(nameof(ContactMergeResultReview)); }
        catch (Exception reporting)
        {
            Interlocked.CompareExchange(ref contactMergeOriginalReportingFailure, reporting, null);
        }
        try { OnPropertyChanged(nameof(HasContactMergeResultReview)); }
        catch (Exception reporting)
        {
            Interlocked.CompareExchange(ref contactMergeOriginalReportingFailure, reporting, null);
        }
    }

    private void PublishKnownAppliedContactMergeDisplay(ContactMergeOriginalAttempt attempt, Action publish)
    {
        try { publish(); }
        catch (Exception error)
        {
            RetainContactMergePresentationFailure(attempt, error);
            throw;
        }
    }

    private void RetireUnreviewableContactMergeResultReview(ContactMergeOriginalAttempt attempt)
    {
        lock (contactMergeOriginalCloseGate)
        {
            if (!ReferenceEquals(contactMergeResultReview?.Attempt, attempt)) return;
            contactMergeResultReview = null;
        }
        try
        {
            OnPropertyChanged(nameof(ContactMergeResultReview));
            OnPropertyChanged(nameof(HasContactMergeResultReview));
        }
        catch (Exception reporting)
        {
            Interlocked.CompareExchange(ref contactMergeOriginalReportingFailure, reporting, null);
        }
    }

    // Generated setter Changed hooks run after their fallible Changing
    // notifications. This approval-specific witness revokes before either
    // notification can synchronously invoke Confirm on the old selection.
    partial void OnSelectedContactChanging(ContactViewModel? value)
    {
        if (contactMergeActiveReloadProjection?.TryConsume(ContactMergeReloadProjection.SelectedContact, value) == true)
            return;
        contactMergeReviewRawInputRevision = checked(contactMergeReviewRawInputRevision + 1);
    }

    partial void OnSelectedContactMergeCandidateChanging(ContactMergeCandidateViewModel? value)
    {
        if (contactMergeActiveReloadProjection?.TryConsume(ContactMergeReloadProjection.SelectedCandidate, value) == true)
            return;
        contactMergeReviewRawInputRevision = checked(contactMergeReviewRawInputRevision + 1);
    }

    private void ProjectContactMergeReloadSelection<T>(
        ContactMergeReloadInputWitness? witness,
        ContactMergeReloadProjection property,
        T before,
        T next,
        Action assign) where T : class?
    {
        if (witness is null)
        {
            assign();
            return;
        }
        // Collection callbacks ran before this projection. A newer raw choice
        // cannot be overwritten by granting an old action its own setter permit.
        if (!witness.CanBegin(property, contactMergeReviewRawInputRevision))
        {
            witness.MarkForeignInput();
            return;
        }
        // This one-use permit covers only this synchronous generated setter's
        // Changing hook. It is consumed before any fallible callback. A nested
        // user setter, even for the same value/property, advances raw intent.
        var prior = contactMergeActiveReloadProjection;
        if (prior is not null && !(ReferenceEquals(prior, witness) &&
                property == ContactMergeReloadProjection.SelectedProviderRoute &&
                witness.IsInsideConsumedSelectedContactProjection))
        {
            prior.MarkForeignInput();
            witness.MarkForeignInput();
        }
        contactMergeActiveReloadProjection = witness;
        witness.Begin(property, next);
        try { assign(); }
        finally
        {
            witness.End(!ReferenceEquals(before, next));
            contactMergeActiveReloadProjection = prior;
        }
    }

    private void ProjectContactMergeReloadSelectedContact(
        ContactViewModel? next, ContactMergeReloadInputWitness? witness) =>
        ProjectContactMergeReloadSelection(witness, ContactMergeReloadProjection.SelectedContact,
            SelectedContact, next, () => SelectedContact = next);

    private void ProjectContactMergeReloadCandidate(
        ContactMergeCandidateViewModel? next, ContactMergeReloadInputWitness? witness) =>
        ProjectContactMergeReloadSelection(witness, ContactMergeReloadProjection.SelectedCandidate,
            SelectedContactMergeCandidate, next, () => SelectedContactMergeCandidate = next);

    private void ProjectContactMergeReloadProviderRoute(
        ContactProviderWritebackAccountRouteViewModel? next, ContactMergeReloadInputWitness? witness) =>
        ProjectContactMergeReloadSelection(witness, ContactMergeReloadProjection.SelectedProviderRoute,
            SelectedContactProviderWritebackAccount, next, () => SelectedContactProviderWritebackAccount = next);

    partial void OnContactSearchTextChanging(string value)
    {
        contactMergeReviewRawInputRevision = checked(contactMergeReviewRawInputRevision + 1);
        RecordContactsReadSearchInput();
    }

    partial void OnSelectedContactProviderWritebackAccountChanging(
        ContactProviderWritebackAccountRouteViewModel? value)
    {
        if (contactMergeActiveReloadProjection?.TryConsume(
                ContactMergeReloadProjection.SelectedProviderRoute, value) == true)
            return;
        contactMergeReviewRawInputRevision = checked(contactMergeReviewRawInputRevision + 1);
    }

    private void ObserveContactMergeSelectionCandidate(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (ReferenceEquals(sender, observedContactMergeSelectionCandidate) &&
            (args.PropertyName is nameof(ContactMergeCandidateViewModel.SelectedSurvivor) or
                nameof(ContactMergeCandidateViewModel.CanMerge)))
            OnPropertyChanged(nameof(CanMergeSelectedContactDuplicate));
    }

    private void BindContactMergeSelectionCandidate(ContactMergeCandidateViewModel? candidate)
    {
        if (ReferenceEquals(observedContactMergeSelectionCandidate, candidate)) return;
        if (observedContactMergeSelectionCandidate is { } old)
            old.PropertyChanged -= ObserveContactMergeSelectionCandidate;
        observedContactMergeSelectionCandidate = candidate;
        if (candidate is not null)
            candidate.PropertyChanged += ObserveContactMergeSelectionCandidate;
    }

    private void ReleaseContactMergeReviewSubscriptions()
    {
        BindContactMergeReviewCandidate(null);
        BindContactMergeSelectionCandidate(null);
        contactMergeReview = null;
    }

    private Task StartContactMergeOriginalAsync()
    {
        // The command gesture names this exact confirmed review before the
        // start gate, generated command callbacks, or another UI selection.
        // Its deferred Full may never borrow a later confirmation.
        var commandReview = contactMergeReview;
        lock (contactMergeOriginalCloseGate)
        {
            // CanMerge is a UI capability preview during Done publication;
            // actual effect admission still refuses every reentrant command.
            if (contactMergeCloseRequested || contactMergeReviewPublicationDepth != 0)
                return Task.CompletedTask;
            PruneReviewedContactMergePresentationDebts();
            if (commandReview is not { IsConfirmation: true } ||
                !ReferenceEquals(contactMergeReview, commandReview) ||
                !OwnsContactMergeApproval(commandReview.Approval) ||
                !CanStartContactMergeOriginal() ||
                !contactMergeOriginalAdmission.TryReserve(out var reservation))
                return Task.CompletedTask;
            var attempt = new ContactMergeOriginalAttempt();
            contactMergeCurrentAttempt = attempt;
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var actual = RunContactMergeOriginalAsync(start.Task, attempt, commandReview);
            attempt.Full = actual;
            try
            {
                reservation.Bind(actual);
                start.TrySetResult();
            }
            catch (Exception error)
            {
                Interlocked.CompareExchange(ref contactMergeOriginalFailure, error, null);
                start.TrySetException(error);
                // The real task and reservation remain retained if observer
                // registration failed. Closing must not assume they retired.
            }
            return actual;
        }
    }

    private async Task RunContactMergeOriginalAsync(Task start, ContactMergeOriginalAttempt attempt,
        ContactMergeReviewPresentation commandReview)
    {
        await start;
        using var invocation = new BackgroundOwnedInvocationScope(this);
        Exception? bodyFailure = null;
        try { await RunContactMergeOriginalBodyAsync(attempt, commandReview); }
        catch (Exception error) { bodyFailure = error; }
        Exception? publicationFailure = null;
        try { OnPropertyChanged(nameof(CanMergeSelectedContactDuplicate)); }
        catch (Exception error) { publicationFailure = error; }
        if (publicationFailure is not null)
        {
            if (bodyFailure is null && attempt.PresentationPathClean &&
                attempt.Known?.Disposition == ContactMergeAdmissionDisposition.Applied)
                RetainContactMergePresentationFailure(attempt, publicationFailure);
            else
                Interlocked.CompareExchange(ref contactMergeOriginalReportingFailure, publicationFailure, null);
        }
        var finalFailure = bodyFailure ?? publicationFailure;
        if (finalFailure is not null)
        {
            attempt.FinalFailure = finalFailure;
            if ((bodyFailure is not null && attempt.PresentationFailure is not null &&
                 ReferenceEquals(bodyFailure, attempt.PresentationFailure) && publicationFailure is null ||
                 bodyFailure is null && ReferenceEquals(publicationFailure, attempt.PresentationFailure) &&
                 publicationFailure is not null && attempt.PresentationFailure is not null &&
                 attempt.PresentationPathClean) &&
                attempt.Known?.Disposition == ContactMergeAdmissionDisposition.Applied &&
                contactMergeOriginalReportingFailure is null &&
                finalFailure is not OperationCanceledException &&
                contactMergePresentationDebts.Count < 32)
            {
                lock (contactMergeOriginalCloseGate)
                    contactMergePresentationDebts.Add(attempt);
            }
            else
            {
                Interlocked.CompareExchange(ref contactMergeOriginalFailure, finalFailure, null);
                RetireUnreviewableContactMergeResultReview(attempt);
            }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(finalFailure).Throw();
        }
    }

    private Task CloseContactMergeOriginalOwnership()
    {
        RequireIndependentBackgroundOwnedWorkClose();
        lock (contactMergeOriginalCloseGate)
        {
            if (contactMergeOriginalClose is not null) return contactMergeOriginalClose;
            var drain = contactMergeOriginalAdmission.CloseAdmission();
            return contactMergeOriginalClose = JoinAsync();
            async Task JoinAsync()
            {
                await drain;
                Exception? first = contactMergeOriginalFailure ?? contactMergeOriginalReportingFailure;
                foreach (var attempt in contactMergePresentationDebts)
                {
                    if (attempt.Full is not { IsCompleted: true } full)
                    {
                        first ??= new InvalidOperationException("An original local merge Task remains unfinished.");
                        continue;
                    }
                    Exception? observed = null;
                    try { await full.ConfigureAwait(false); }
                    catch (Exception error) { observed = error; }
                    if (!attempt.PresentationReviewed || !attempt.OriginalFaultObserved ||
                        attempt.PresentationFailure is null ||
                        !ReferenceEquals(observed, attempt.PresentationFailure) ||
                        !ReferenceEquals(attempt.FinalFailure, attempt.PresentationFailure) ||
                        attempt.Known?.Disposition != ContactMergeAdmissionDisposition.Applied)
                        first ??= observed ?? new InvalidOperationException("A local merge result still needs explicit review.");
                }
                if (first is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
            }
        }
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void DoneContactMergeResultReview()
    {
        var review = contactMergeResultReview;
        if (review is null || contactMergeReviewPublicationDepth != 0 ||
            contactMergeCloseRequested || disposed) return;
        var attempt = review.Attempt;
        if (!ReferenceEquals(attempt, contactMergeCurrentAttempt) ||
            !ReferenceEquals(contactMergeResultReview, review) ||
            !contactMergePresentationDebts.Contains(attempt) ||
            attempt.Full is not { IsFaulted: true } ||
            attempt.PresentationFailure is null ||
            !ReferenceEquals(attempt.FinalFailure, attempt.PresentationFailure) ||
            attempt.Known?.Disposition != ContactMergeAdmissionDisposition.Applied ||
            contactMergeOriginalFailure is not null || contactMergeOriginalReportingFailure is not null ||
            contactMergeReview is not null) return;
        if (!ObserveExactContactMergePresentationFault(attempt)) return;
        attempt.OriginalFaultObserved = true;

        contactMergeReviewPublicationDepth++;
        try
        {
            OnPropertyChanging(nameof(ContactMergeResultReview));
            lock (contactMergeOriginalCloseGate)
            {
                if (!ReferenceEquals(attempt, contactMergeCurrentAttempt) ||
                    !ReferenceEquals(contactMergeResultReview, review)) return;
                contactMergeResultReview = null;
                attempt.PresentationReviewed = true;
            }
            OnPropertyChanged(nameof(ContactMergeResultReview));
            OnPropertyChanged(nameof(HasContactMergeResultReview));
            OnPropertyChanged(nameof(CanMergeSelectedContactDuplicate));
        }
        catch
        {
            // Do not silently acknowledge a failed Done publication. A newer
            // review, if one was installed by a callback, remains its own owner.
            bool restored = false;
            lock (contactMergeOriginalCloseGate)
            {
                attempt.PresentationReviewed = false;
                if (contactMergeResultReview is null)
                {
                    contactMergeResultReview = review;
                    restored = true;
                }
            }
            if (restored)
            {
                try
                {
                    OnPropertyChanged(nameof(ContactMergeResultReview));
                    OnPropertyChanged(nameof(HasContactMergeResultReview));
                    OnPropertyChanged(nameof(CanMergeSelectedContactDuplicate));
                }
                catch (Exception reporting)
                {
                    Interlocked.CompareExchange(ref contactMergeOriginalReportingFailure, reporting, null);
                }
            }
            throw;
        }
        finally { contactMergeReviewPublicationDepth--; }
    }

    private void ObserveContactMergeReviewCandidate(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ContactMergeCandidateViewModel.SelectedSurvivor) &&
            ReferenceEquals(sender, contactMergeReview?.Approval.Candidate))
            RetireContactMergeReview();
    }

    private void BindContactMergeReviewCandidate(ContactMergeCandidateViewModel? candidate)
    {
        if (ReferenceEquals(observedContactMergeReviewCandidate, candidate)) return;
        if (observedContactMergeReviewCandidate is { } old)
            old.PropertyChanged -= ObserveContactMergeReviewCandidate;
        observedContactMergeReviewCandidate = candidate;
        if (candidate is not null)
            candidate.PropertyChanged += ObserveContactMergeReviewCandidate;
    }

    private bool OwnsContactMergeApproval(ContactMergeApproval approval) =>
        initialized && !disposed && !Volatile.Read(ref contactMergeOrdinaryCloseReserved) &&
        AllowsAppEffect(TapalAppEffect.PersonalInformation) &&
        !contactMergeScanHeldForChanges &&
        !contactProviderWritebackInFlight &&
        contactMergeScanGeneration == approval.ScanGeneration &&
        contactCompanionViewRevision == approval.CompanionRevision &&
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] == approval.CompanionIntent &&
        ReferenceEquals(SelectedCompanionItem, approval.Companion) &&
        contactMergeReviewRawInputRevision == approval.RawInputRevision &&
        ReferenceEquals(SelectedContactMergeCandidate, approval.Candidate) &&
        ContactMergeCandidates.Any(candidate => ReferenceEquals(candidate, approval.Candidate)) &&
        approval.Candidate.CanMerge &&
        approval.Candidate.SurvivorSelectionRevision == approval.SurvivorSelectionRevision &&
        string.Equals(approval.Candidate.SelectedSurvivorContact.Id, approval.SurvivorId, StringComparison.Ordinal) &&
        SameCurrentContactMergeFields(approval) &&
        contactSelectionRevision == approval.ContactSelectionRevision &&
        contactMergeCandidateSelectionRevision == approval.CandidateSelectionRevision &&
        contactSearchRevision == approval.SearchRevision &&
        string.Equals(ContactSearchText, approval.SearchText, StringComparison.Ordinal) &&
        contactProviderWritebackAccountSelectionRevision == approval.RouteRevision &&
        contactProviderWritebackInteractionRevision == approval.ProviderInteractionRevision;

    private bool SameCurrentContactMergeFields(ContactMergeApproval approval)
    {
        var current = approval.Candidate.AllContacts;
        return current.Count == approval.ExpectedContacts.Length &&
            current.Zip(approval.ExpectedContacts)
                .All(pair => SameContactForMergeWriteback(pair.First, pair.Second)) &&
            approval.Candidate.MergedEmailAddresses.SequenceEqual(
                approval.MergedSurvivor.EmailAddresses, StringComparer.Ordinal) &&
            string.Equals(ChooseContactOrganization(approval.Candidate),
                approval.MergedSurvivor.Organization, StringComparison.Ordinal) &&
            string.Equals(MergeContactNotes(approval.Candidate),
                approval.MergedSurvivor.Notes, StringComparison.Ordinal) &&
            current.Any(contact => contact.IsFavorite) == approval.MergedSurvivor.IsFavorite;
    }

    // One product presentation property carries both preview and confirmation.
    // Reentrant observers cannot make an older stage overwrite a newer choice.
    private bool TryPublishContactMergeReview(
        ContactMergeReviewPresentation? expected,
        ContactMergeReviewPresentation? next,
        Func<bool> owns)
    {
        var intent = Interlocked.Read(ref contactMergeReviewIntentRevision);
        bool Current() => Interlocked.Read(ref contactMergeReviewIntentRevision) == intent &&
            ReferenceEquals(contactMergeReview, expected) && owns();
        if (!Current()) return false;
        contactMergeReviewPublicationDepth++;
        try
        {
            OnPropertyChanging(nameof(ContactMergeReview));
            if (!Current()) return false;
            OnPropertyChanging(nameof(HasContactMergeReview));
            if (!Current()) return false;
            contactMergeReview = next;
            BindContactMergeReviewCandidate(next?.Approval.Candidate);
            OnPropertyChanged(nameof(ContactMergeReview));
            if (Interlocked.Read(ref contactMergeReviewIntentRevision) != intent ||
                !ReferenceEquals(contactMergeReview, next) || !owns()) return false;
            OnPropertyChanged(nameof(HasContactMergeReview));
            return Interlocked.Read(ref contactMergeReviewIntentRevision) == intent &&
                ReferenceEquals(contactMergeReview, next) && owns();
        }
        catch
        {
            // Failed publication never leaves this exact approval executable.
            // A reentrant replacement belongs to its newer owner and is retained.
            if (ReferenceEquals(contactMergeReview, expected) || ReferenceEquals(contactMergeReview, next))
            {
                contactMergeReview = null;
                BindContactMergeReviewCandidate(null);
                try { OnPropertyChanged(nameof(ContactMergeReview)); }
                catch { /* Preserve the original publication failure. */ }
                try { OnPropertyChanged(nameof(HasContactMergeReview)); }
                catch { /* Preserve the original publication failure. */ }
            }
            throw;
        }
        finally
        {
            contactMergeReviewPublicationDepth--;
        }
    }

    private void RetireContactMergeReview()
    {
        var current = contactMergeReview;
        if (current is not null)
            _ = TryPublishContactMergeReview(current, null, static () => true);
    }

    private bool TryCaptureContactMergeApproval(
        ContactMergeCandidateViewModel candidate,
        out ContactMergeApproval? approval)
    {
        approval = null;
        if (!initialized || disposed || !AllowsAppEffect(TapalAppEffect.PersonalInformation) ||
            contactMergeScanHeldForChanges || contactMergeAdmissionPending ||
            contactProviderWritebackInFlight || !CanStartContactMergeOriginal() ||
            contactMergeReviewPublicationDepth != 0 ||
            !candidate.CanMerge || candidate.DuplicateContacts.Count >= 64 ||
            candidate.SelectedSurvivor is null ||
            !ReferenceEquals(SelectedContactMergeCandidate, candidate) ||
            !ContactMergeCandidates.Any(item => ReferenceEquals(item, candidate))) return false;

        var expected = candidate.AllContacts
            .Select(contact => contact with { EmailAddresses = contact.EmailAddresses.ToArray() })
            .ToArray();
        var survivorId = candidate.SelectedSurvivorContact.Id;
        var survivor = expected.FirstOrDefault(contact =>
            string.Equals(contact.Id, survivorId, StringComparison.Ordinal));
        if (survivor is null) return false;
        var duplicates = expected
            .Select(contact => contact.Id)
            .Where(id => !string.Equals(id, survivorId, StringComparison.Ordinal))
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (duplicates.Length == 0) return false;
        var merged = survivor with
        {
            EmailAddresses = candidate.MergedEmailAddresses.ToArray(),
            Organization = ChooseContactOrganization(candidate),
            Notes = MergeContactNotes(candidate),
            IsFavorite = expected.Any(contact => contact.IsFavorite)
        };
        approval = new ContactMergeApproval(
            candidate, expected, merged, duplicates, survivorId,
            candidate.SurvivorSelectionRevision, contactMergeScanGeneration,
            contactCompanionViewRevision,
            filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem],
            SelectedCompanionItem, contactMergeReviewRawInputRevision,
            contactSelectionRevision, contactMergeCandidateSelectionRevision,
            contactSearchRevision, ContactSearchText,
            contactProviderWritebackAccountSelectionRevision,
            contactProviderWritebackInteractionRevision);
        return OwnsContactMergeApproval(approval);
    }

    private static ContactMergeReviewPresentation BuildContactMergePresentation(ContactMergeApproval approval)
    {
        var merged = approval.MergedSurvivor;
        var survivorName = string.IsNullOrWhiteSpace(merged.DisplayName)
            ? merged.EmailAddresses.FirstOrDefault() ?? "Unnamed local card"
            : merged.DisplayName;
        var removedNames = string.Join(", ", approval.ExpectedContacts
            .Where(contact => !string.Equals(contact.Id, approval.SurvivorId, StringComparison.Ordinal))
            .Select(contact => string.IsNullOrWhiteSpace(contact.DisplayName)
                ? contact.EmailAddresses.FirstOrDefault() ?? "Unnamed local card"
                : contact.DisplayName));
        var preview =
            $"Keep {survivorName} as the local card and remove {approval.DuplicateIds.Length} duplicate local card(s). " +
            "The combined fields below come from the last complete local scan. Nothing has changed yet.";
        var confirmation =
            $"Merge these {approval.DuplicateIds.Length + 1} local cards? {survivorName} will remain; " +
            $"{removedNames} will be removed from Tapal's local Contacts. Provider address books will not change.";
        var recordedSources = approval.ExpectedContacts
            .Select(contact => contact.SourceAccountId)
            .Where(source => !string.IsNullOrWhiteSpace(source))
            .Distinct(StringComparer.Ordinal)
            .Count();
        var unrecordedSources = approval.ExpectedContacts.Count(contact =>
            string.IsNullOrWhiteSpace(contact.SourceAccountId));
        var localSourceScope =
            $"Tapal local Contacts; {recordedSources} recorded source account(s) in this group" +
            (unrecordedSources == 0 ? "." : $"; {unrecordedSources} card(s) have no recorded source account.");
        return new ContactMergeReviewPresentation(approval, false, preview, confirmation,
            survivorName, string.Join(Environment.NewLine, merged.EmailAddresses),
            merged.Organization ?? "None", merged.Notes ?? "None", removedNames, localSourceScope);
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void PreviewSelectedContactDuplicate()
    {
        if (Volatile.Read(ref contactMergeOrdinaryCloseReserved)) return;
        Interlocked.Increment(ref contactMergeReviewIntentRevision);
        var candidate = SelectedContactMergeCandidate;
        if (candidate is null || !TryCaptureContactMergeApproval(candidate, out var approval) || approval is null)
        {
            RetireContactMergeReview();
            ContactMergeStatus = "Duplicate review changed or is unavailable. Refresh Contacts and choose a current survivor before previewing a local merge. A group larger than 64 cards remains held for review.";
            return;
        }
        var preview = BuildContactMergePresentation(approval);
        _ = TryPublishContactMergeReview(contactMergeReview, preview,
            () => OwnsContactMergeApproval(approval) && !contactMergeAdmissionPending);
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void ContinueContactMergePreview()
    {
        if (Volatile.Read(ref contactMergeOrdinaryCloseReserved)) return;
        Interlocked.Increment(ref contactMergeReviewIntentRevision);
        var preview = contactMergeReview;
        if (preview is null || !preview.IsPreview || !OwnsContactMergeApproval(preview.Approval))
        {
            RetireContactMergeReview();
            ContactMergeStatus = "The duplicate or survivor changed. Refresh Contacts and preview the current local cards again.";
            return;
        }
        _ = TryPublishContactMergeReview(preview, preview.ToConfirmation(),
            () => OwnsContactMergeApproval(preview.Approval) && !contactMergeAdmissionPending);
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void CancelContactMergeReview()
    {
        if (Volatile.Read(ref contactMergeOrdinaryCloseReserved)) return;
        // Cancel is an intent even before the first preview is assigned.
        // A reentrant Cancel cannot leave an older null-to-preview publisher live.
        Interlocked.Increment(ref contactMergeReviewIntentRevision);
        RetireContactMergeReview();
    }
}
