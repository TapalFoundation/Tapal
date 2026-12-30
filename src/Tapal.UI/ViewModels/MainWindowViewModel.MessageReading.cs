using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Tapal.App.Diagnostics;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private delegate Task<MailContentActorPublicationKind> ReaderActorPublisher(
        Func<Func<bool>, bool> actorSteps);
    // List readiness alone does not verify the selected reader. This is a
    // producer observation; the exact actor-owned page or selection release
    // rechecks the typed completion before exposing content.
    private enum MailReaderCompletionKind
    {
        VerifiedContent,
        EmptySelection,
        RetainedOpenedContent,
        HeldUnverified,
        Superseded
    }

    private enum MailAutoMarkReadEffectKind
    {
        NotRequested,
        Attempting,
        Acknowledged,
        AlreadyRead,
        HeldBeforeAcknowledgment,
        UnknownAfterFault
    }

    private sealed class MailAutoMarkReadEffectReceipt
    {
        private int state;
        private SelectedOriginalMessageSource? source;
        private string? committedQueueOperationId;
        internal MailStoredReadObservation? StoredReadObservation { get; private set; }
        internal void ObserveStoredRead(MailMessageSummary before, long beforeRevision,
            MailMessageSummary after, long afterRevision)
        {
            if (before.IsRead == after.IsRead || Source is not { } original ||
                !string.Equals(before.AccountId, original.AccountId, StringComparison.Ordinal) ||
                !string.Equals(before.Id, original.MessageId, StringComparison.Ordinal) ||
                !string.Equals(before.LocalIncarnationToken, after.LocalIncarnationToken,
                    StringComparison.Ordinal)) return;
            StoredReadObservation = new(before, beforeRevision, after, afterRevision);
        }
        internal MailAutoMarkReadEffectKind Kind =>
            (MailAutoMarkReadEffectKind)Volatile.Read(ref state);
        internal SelectedOriginalMessageSource? Source => Volatile.Read(ref source);
        internal string? CommittedQueueOperationId =>
            Volatile.Read(ref committedQueueOperationId);
        internal void BindSource(SelectedOriginalMessageSource originalSource)
        {
            var prior = Interlocked.CompareExchange(ref source, originalSource, null);
            if (prior is not null && prior != originalSource)
                throw new InvalidOperationException("The automatic read effect has another original source.");
        }
        internal void MarkAttempting() =>
            Interlocked.CompareExchange(ref state, (int)MailAutoMarkReadEffectKind.Attempting,
                (int)MailAutoMarkReadEffectKind.NotRequested);
        internal void ObserveResult(AutomaticMarkReadResult result)
        {
            if (Source != result.Source)
                throw new InvalidOperationException("The automatic read result has another original source.");
            if (result.Disposition == AutomaticMarkReadDisposition.Committed)
                Volatile.Write(ref committedQueueOperationId, result.CommittedQueueOperationId);
            else if (result.Disposition == AutomaticMarkReadDisposition.AlreadyRead)
                MarkAlreadyRead();
        }
        internal void MarkAcknowledged() =>
            Volatile.Write(ref state, (int)MailAutoMarkReadEffectKind.Acknowledged);
        internal void MarkAlreadyRead()
        {
            if (Kind != MailAutoMarkReadEffectKind.Acknowledged)
                Volatile.Write(ref state, (int)MailAutoMarkReadEffectKind.AlreadyRead);
        }
        internal void MarkHeld()
        {
            if (Kind is not (MailAutoMarkReadEffectKind.Acknowledged or
                    MailAutoMarkReadEffectKind.AlreadyRead))
                Volatile.Write(ref state, (int)MailAutoMarkReadEffectKind.HeldBeforeAcknowledgment);
        }
        internal void MarkUnknown()
        {
            if (Kind is not (MailAutoMarkReadEffectKind.Acknowledged or
                    MailAutoMarkReadEffectKind.AlreadyRead))
                Volatile.Write(ref state, (int)MailAutoMarkReadEffectKind.UnknownAfterFault);
        }
    }

    private readonly record struct MailReaderCompletion(
        MailReaderCompletionKind Kind,
        long AccountSetterRevision,
        AccountNodeViewModel? Account,
        long ReaderGeneration,
        MessageRowViewModel? Row,
        MessageDetailViewModel? VerifiedDetail,
        MailAutoMarkReadEffectKind AutoMarkReadEffect,
        SelectedOriginalMessageSource? AutoMarkReadSource = null,
        string? AutoMarkReadQueueOperationId = null,
        MailStoredReadObservation? StoredReadObservation = null,
        OpenedMailReaderCustody? Opened = null,
        Task? OriginalProducer = null, Task? OriginalRetirement = null);

    private readonly record struct MailStoredReadObservation(
        MailMessageSummary Before, long BeforeRevision,
        MailMessageSummary After, long AfterRevision);

    private static bool RequiresOpenedReaderReconciliation(
        MailRefreshIntent? query, MailStoredReadObservation? observation) =>
        observation is not null && query is not null &&
        (query.Scope.InboxMode == InboxPresentationMode.Focus ||
         query.Scope is SearchMailQueryWindowScope { Query: { UnreadOnly: true } } or
             SearchMailQueryWindowScope { Query: { ReadOnly: true } });

    // Captured with the original page/selection on its actor turn. A queued
    // continuation may start only that reader; it cannot reinterpret an A
    // page callback as a new B selection or auto-mark B read.
    private readonly record struct MailReaderAdmissionWitness(
        SelectedAccountFlight Account,
        long AccountSelectionIntentRevision,
        MessageRowViewModel? Row,
        string? RowAccountId,
        string? RowMessageId,
        string? RowLocalIncarnationToken,
        long RowSummaryRevision,
        long RowSetterRevision,
        long RowStorageRevision,
        long ReaderGeneration,
        long ContentGeneration,
        long ViewGeneration,
        long LoadGeneration);

    private MailReaderAdmissionWitness CaptureMailReaderAdmissionWitness(bool requireActor = true)
    {
        if (requireActor && statusPresentationActor is { IsCurrentActor: false })
            throw new StatusPresentationAffinityException();
        return new(CaptureSelectedAccountFlight(),
            selectedAccountSelectionIntentRevision, selectedMessage,
            selectedMessage?.Summary.AccountId,
            selectedMessage?.Summary.Id,
            selectedMessage?.Summary.LocalIncarnationToken,
            selectedMessage?.SummaryRevision ?? 0,
            selectedMessageSetterRevision, selectedMessageStorageRevision,
            mailWorkspaceSession.ReaderGeneration,
            mailContentPresentationLeaseGate.Generation,
            mailWorkspaceSession.ViewGeneration,
            mailWorkspaceSession.LoadGeneration);
    }

    private bool OwnsMailReaderAdmissionWitness(
        MailReaderAdmissionWitness witness,
        long? admittedReaderGeneration = null, bool requireActor = true) =>
        !disposed &&
        (!requireActor || statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
        selectedAccountSetterRevision == witness.Account.SetterRevision &&
        ReferenceEquals(selectedAccount, witness.Account.Account) &&
        selectedAccountSelectionIntentRevision ==
            witness.AccountSelectionIntentRevision &&
        ReferenceEquals(selectedMessage, witness.Row) &&
        (witness.Row is null ||
            witness.Row.SummaryRevision == witness.RowSummaryRevision &&
            string.Equals(witness.Row.AccountId,
                witness.RowAccountId, StringComparison.Ordinal) &&
            string.Equals(witness.Row.Id,
                witness.RowMessageId, StringComparison.Ordinal) &&
            string.Equals(witness.Row.Summary.LocalIncarnationToken,
                witness.RowLocalIncarnationToken, StringComparison.Ordinal)) &&
        selectedMessageSetterRevision == witness.RowSetterRevision &&
        selectedMessageStorageRevision == witness.RowStorageRevision &&
        mailWorkspaceSession.ReaderGeneration ==
            (admittedReaderGeneration ?? witness.ReaderGeneration) &&
        mailContentPresentationLeaseGate.Generation == witness.ContentGeneration &&
        mailWorkspaceSession.ViewGeneration == witness.ViewGeneration &&
        mailWorkspaceSession.LoadGeneration == witness.LoadGeneration;

    private async Task<MailReaderCompletion> ReadSelectedMessageAsync(
        CancellationToken cancellationToken,
        Func<bool>? mayPublishHeadline = null,
        MailReaderAdmissionWitness? expectedAdmission = null,
        bool suppressAutomaticEffects = false,
        Func<bool>? ownsPagePresentation = null,
        Action<MailReaderAdmissionWitness?>? advancePagePresentation = null)
    {
        static MailReaderCompletion Rejected(
            MailReaderAdmissionWitness witness, MailReaderCompletionKind kind) =>
            new(kind, witness.Account.SetterRevision, witness.Account.Account,
                witness.ReaderGeneration, witness.Row, null,
                MailAutoMarkReadEffectKind.NotRequested);
        if (statusPresentationActor is { IsCurrentActor: false })
        {
            if (expectedAdmission is not { } ingress)
            {
                // A continuation with no original actor-captured source may
                // not convert the latest selection into its own new read.
                return new(MailReaderCompletionKind.HeldUnverified,
                    selectedAccountSetterRevision, selectedAccount,
                    mailWorkspaceSession.ReaderGeneration,
                    Volatile.Read(ref selectedMessage), null,
                    MailAutoMarkReadEffectKind.NotRequested);
            }
            // Page producers resume off actor. Reserve the reader and clear
            // its old observation on the bound actor before starting work.
            // The returned Task is joined outside that actor turn.
            Task<MailReaderCompletion>? admittedRead = null;
            var posted = false;
            try
            {
                posted = await PublishMailContentRefreshProjectionAsync(() =>
                {
                    if (cancellationToken.IsCancellationRequested ||
                        !OwnsMailReaderAdmissionWitness(ingress)) return false;
                    admittedRead = ReadSelectedMessageAsync(
                        cancellationToken, mayPublishHeadline, ingress,
                        suppressAutomaticEffects, ownsPagePresentation,
                        advancePagePresentation);
                    return true;
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Debug.WriteLine($"Reader actor admission held: {error.GetType().Name}");
            }
            if (admittedRead is not null)
            {
                // A callback may start the accepted producer just before
                // its posting receipt becomes held. Join that real work and
                // preserve its independently acknowledged read effect.
                var completed = await admittedRead.ConfigureAwait(false);
                return posted || completed.Kind == MailReaderCompletionKind.Superseded
                    ? completed : completed with
                {
                    Kind = MailReaderCompletionKind.HeldUnverified,
                    VerifiedDetail = null
                };
            }
            return Rejected(ingress, MailReaderCompletionKind.Superseded);
        }
        var admission = expectedAdmission ?? CaptureMailReaderAdmissionWitness();
        if (cancellationToken.IsCancellationRequested ||
            ownsPagePresentation?.Invoke() == false ||
            !OwnsMailReaderAdmissionWitness(admission))
            return Rejected(admission, MailReaderCompletionKind.Superseded);
        var accountFlight = CaptureSelectedAccountFlight();
        var hadVerifiedReader = CaptureCurrentVerifiedMailReader() is not null;
        var readVersion = mailWorkspaceSession.AdvanceReaderGeneration();
        var contentGenerationAtAdmission = mailContentPresentationLeaseGate.Generation;
        var selectedAtAdmission = Volatile.Read(ref selectedMessage);
        var selectionOwnerAtAdmission = selectionOnlyContentHoldOwner;
        var effectReceipt = new MailAutoMarkReadEffectReceipt();
        var focusQueryAtAdmission = ownsPagePresentation is null && !suppressAutomaticEffects &&
            mailContentListReceipt is { ReaderPolicy: MailPageReadPolicy.Ordinary,
                SourceNavigation: null, HistoricalPage: null }
            ? CaptureMailRefreshIntent() : null;
        var focusControlsAtAdmission = focusQueryAtAdmission is null
            ? null : CaptureMailListControlWitness();
        var focusBulkIntentAtAdmission = focusQueryAtAdmission is null ? 0 :
            Interlocked.Read(ref bulkSelectionIntentRevision);
        Task? actualReaderRetirement = null;
        MailReaderCompletion Held(MailReaderCompletionKind kind) =>
            new(kind, accountFlight.SetterRevision, accountFlight.Account,
                readVersion, selectedAtAdmission, null, effectReceipt.Kind,
                effectReceipt.Source, effectReceipt.CommittedQueueOperationId,
                effectReceipt.StoredReadObservation);
        // A new read invalidates the prior verified reader before any observer
        // can use its detail. The retained observation is in-memory only.
        Volatile.Write(ref verifiedMailReaderReceipt, null);
        advancePagePresentation?.Invoke(null);
        try
        {
            if (hadVerifiedReader) NotifyVerifiedMailReaderEligibilityChanged();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Reader admission notification held: {error.GetType().Name}");
            return Held(OwnsMailReaderAdmissionWitness(admission, readVersion)
                ? MailReaderCompletionKind.HeldUnverified
                : MailReaderCompletionKind.Superseded);
        }
        if (!OwnsMailReaderAdmissionWitness(admission, readVersion))
            return Held(MailReaderCompletionKind.Superseded);
        if (mailContentActorHandoffUnavailable)
            return Held(MailReaderCompletionKind.HeldUnverified);
        if (mailContentReaderFlights is null)
        {
            var isPageHeld = mailContentPresentationLeaseGate.IsHeld;
            var unbound = await ReadSelectedMessageCoreAsync(cancellationToken,
                mayPublishHeadline, null, accountFlight, readVersion,
                effectReceipt, suppressAutomaticEffects, admission,
                ownsPagePresentation, advancePagePresentation);
            if (unbound.Kind is not (MailReaderCompletionKind.VerifiedContent or
                    MailReaderCompletionKind.EmptySelection)) return unbound;
            bool OwnsUnboundReader() => !disposed &&
                !cancellationToken.IsCancellationRequested &&
                readVersion == mailWorkspaceSession.ReaderGeneration &&
                contentGenerationAtAdmission == mailContentPresentationLeaseGate.Generation &&
                (unbound.Row is null || messageRows.StagedContains(unbound.Row)) &&
                ReferenceEquals(selectedAtAdmission, selectedMessage) &&
                accountFlight.SetterRevision == selectedAccountSetterRevision &&
                ReferenceEquals(accountFlight.Account, selectedAccount) &&
                (isPageHeld
                    ? mailContentPresentationLeaseGate.IsOwner(contentGenerationAtAdmission)
                    : ownsPagePresentation is not null
                        ? ownsPagePresentation()
                        : HasVerifiedMailContentPresentation);
            var installed = false;
            try
            {
                installed = TryInstallVerifiedMailReaderReceipt(unbound, OwnsUnboundReader);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Debug.WriteLine($"Unbound reader observation held: {error.GetType().Name}");
            }
            if (!installed)
            {
                return unbound with
                {
                    Kind = MailReaderCompletionKind.HeldUnverified,
                    VerifiedDetail = null
                };
            }
            if (!suppressAutomaticEffects &&
                !isPageHeld &&
                unbound.Kind == MailReaderCompletionKind.VerifiedContent &&
                !mailContentPresentationLeaseGate.IsHeld &&
                (!BlockRemoteContent || IsSelectedSenderRemoteContentTrusted))
            {
                try
                {
                    await LoadSelectedRemoteMessageContentAsync(
                        userInitiated: false, cancellationToken, mayPublishHeadline,
                        expectedRow: unbound.Row,
                        expectedDetail: unbound.VerifiedDetail);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return Held(MailReaderCompletionKind.Superseded);
                }
                catch (OperationCanceledException)
                {
                    Debug.WriteLine("Automatic remote images timed out after unbound reader publication.");
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    Debug.WriteLine($"Automatic remote images held: {error.GetType().Name}");
                }
            }
            return unbound;
        }

        var result = Held(MailReaderCompletionKind.Superseded);
        var start = mailContentReaderFlights.TryStartLatest(async flight =>
        {
            actualReaderRetirement = flight.Retirement.Task;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, flight.Token);
            try
            {
                result = await ReadSelectedMessageCoreAsync(linked.Token,
                    mayPublishHeadline, flight, accountFlight, readVersion,
                    effectReceipt, suppressAutomaticEffects, admission,
                    ownsPagePresentation, advancePagePresentation)
                    .ConfigureAwait(false);
                var automaticRemoteImagesEligible = false;
                // A read-sensitive automatic effect keeps the fresh graph
                // private. It has never admitted public detail mutators.
                if (RequiresOpenedReaderReconciliation(focusQueryAtAdmission,
                        effectReceipt.StoredReadObservation))
                    result = await StageOpenedReaderBeforeReconciliationAsync(
                        flight, result).ConfigureAwait(false);
                else
                    result = await TryReleaseSelectionOnlyReaderHoldAsync(
                        flight, selectionOwnerAtAdmission,
                        contentGenerationAtAdmission, result,
                        eligible => automaticRemoteImagesEligible = eligible)
                        .ConfigureAwait(false);
                if (!suppressAutomaticEffects &&
                    selectionOwnerAtAdmission != 0 &&
                    result.Kind == MailReaderCompletionKind.VerifiedContent &&
                    !mailContentPresentationLeaseGate.IsHeld &&
                    automaticRemoteImagesEligible)
                {
                    try
                    {
                        // A private staged reader cannot pass the public remote
                        // action gate. Start automatic images only after the
                        // exact selection reader has been released.
                        await LoadSelectedRemoteMessageContentAsync(
                            userInitiated: false, linked.Token, mayPublishHeadline,
                            expectedRow: result.Row,
                            expectedDetail: result.VerifiedDetail)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!linked.IsCancellationRequested)
                    {
                        Debug.WriteLine("Automatic remote images timed out after reader publication.");
                    }
                    catch (Exception error) when (error is not OutOfMemoryException and not OperationCanceledException)
                    {
                        Debug.WriteLine($"Automatic remote images held: {error.GetType().Name}");
                    }
                }
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                result = Held(MailReaderCompletionKind.Superseded);
            }
        });
        if (start.Admission != FilesPageProducerAdmission.Accepted ||
            start.Producer is null)
            return Held(MailReaderCompletionKind.HeldUnverified);
        try
        {
            await start.Producer;
            var completed = result with
            {
                AutoMarkReadEffect = effectReceipt.Kind,
                AutoMarkReadSource = effectReceipt.Source,
                AutoMarkReadQueueOperationId = effectReceipt.CommittedQueueOperationId,
                StoredReadObservation = effectReceipt.StoredReadObservation,
                OriginalProducer = start.Producer,
                OriginalRetirement = actualReaderRetirement
            };
            if (focusQueryAtAdmission is not null && actualReaderRetirement is not null &&
                completed.Kind == MailReaderCompletionKind.VerifiedContent &&
                RequiresOpenedReaderReconciliation(focusQueryAtAdmission,
                    completed.StoredReadObservation) && completed.AutoMarkReadSource is not null &&
                completed.AutoMarkReadEffect is MailAutoMarkReadEffectKind.Acknowledged or
                    MailAutoMarkReadEffectKind.AlreadyRead)
            {
                FocusQueryRefresh? refresh = null;
                // Reserve the original close-owned actor operation before
                // joining either genuine predecessor. Never use flight.IsCurrent
                // after retirement or start a page from inside this reader.
                Exception? completionFailure = null;
                await PublishMailContentRefreshProjectionAsync(() =>
                {
                    using var originalFocusScope = new BackgroundOwnedInvocationScope(this);
                    if (completionFailure is not null ||
                        focusControlsAtAdmission is not { } originalFocusControls ||
                        !OwnsMailListControls(originalFocusControls) ||
                        !OwnsMailReaderAdmissionWitness(admission with
                        { RowSummaryRevision = completed.StoredReadObservation?.AfterRevision ??
                            admission.RowSummaryRevision }, readVersion) ||
                        focusBulkIntentAtAdmission != Interlocked.Read(ref bulkSelectionIntentRevision) ||
                        Volatile.Read(ref verifiedMailReaderReceipt) is not { } currentReader ||
                        !OwnsVerifiedMailReaderReceipt(currentReader) ||
                        currentReader.Completion.ReaderGeneration != completed.ReaderGeneration ||
                        !ReferenceEquals(currentReader.Completion.Row, completed.Row) ||
                        currentReader.Completion.AccountSetterRevision != completed.AccountSetterRevision ||
                        !ReferenceEquals(currentReader.Completion.Account, completed.Account)) return false;
                    refresh = CaptureFocusQueryRefresh(originalQuery: focusQueryAtAdmission,
                        stagedOpenedReader: completed);
                    return refresh is not null ||
                        PublishOpenedReaderReconciliationHeld(completed, () =>
                            OwnsMailReaderAdmissionWitness(admission with
                            { RowSummaryRevision = completed.StoredReadObservation?.AfterRevision ??
                                admission.RowSummaryRevision }, readVersion));
                }, CancellationToken.None, start.Producer, actualReaderRetirement,
                    error =>
                    {
                        completionFailure ??= error;
                        lock (backgroundOwnedWorkGate) backgroundOwnedWorkFailure ??= completionFailure;
                    }).ConfigureAwait(false);
                if (completionFailure is not null)
                    ExceptionDispatchInfo.Capture(completionFailure).Throw();
                if (refresh is not null)
                {
                    var final = await RefreshCapturedFocusQueryAsync(refresh, cancellationToken)
                        .ConfigureAwait(false);
                    return final is not null ? final.Reader.Completion with
                    {
                        AutoMarkReadEffect = effectReceipt.Kind,
                        AutoMarkReadSource = effectReceipt.Source,
                        AutoMarkReadQueueOperationId = effectReceipt.CommittedQueueOperationId
                    } : completed with { Kind = MailReaderCompletionKind.HeldUnverified,
                        VerifiedDetail = null };
                }
                return completed with { Kind = MailReaderCompletionKind.HeldUnverified,
                    VerifiedDetail = null };
            }
            return completed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Held(MailReaderCompletionKind.Superseded);
        }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // The coordinator retains the producer fault for close. The
                // caller also receives a truthful held presentation plus the
                // independently observed durable state effect.
                Debug.WriteLine($"Selected message producer held: {error.GetType().Name}");
                return Held(readVersion == mailWorkspaceSession.ReaderGeneration &&
                    accountFlight.SetterRevision == selectedAccountSetterRevision &&
                    ReferenceEquals(accountFlight.Account, selectedAccount) &&
                    ReferenceEquals(selectedAtAdmission, selectedMessage)
                        ? MailReaderCompletionKind.HeldUnverified
                        : MailReaderCompletionKind.Superseded);
            }
    }

    private async Task<MailReaderCompletion> ReadSelectedMessageCoreAsync(
        CancellationToken cancellationToken,
        Func<bool>? mayPublishHeadline,
        FilesPageProducerCoordinator.Flight? flight,
        SelectedAccountFlight accountFlight,
        long readVersion,
        MailAutoMarkReadEffectReceipt effectReceipt,
        bool suppressAutomaticEffects,
        MailReaderAdmissionWitness originalAdmission,
        Func<bool>? ownsPagePresentation,
        Action<MailReaderAdmissionWitness?>? advancePagePresentation)
    {
        AppStartupTrace.Write("Message reader: deferred read requested.");
        if (openedMailReaderRetirementDebt is not null || openedMailReader is not null)
            return new(MailReaderCompletionKind.HeldUnverified,
                accountFlight.SetterRevision, accountFlight.Account, readVersion,
                originalAdmission.Row, null, effectReceipt.Kind);
        var selected = originalAdmission.Row;
        var selectedSummary = selected?.Summary;
        var contentGeneration = originalAdmission.ContentGeneration;
        // Source/intent checks are actor-neutral for the actual producer's
        // return. Actor publication still uses its original joined handoff.
        // Own mark-read summary replacement may advance SummaryRevision;
        // it never changes this original row/account/message incarnation.
        bool OwnsReaderStorage() => !Volatile.Read(ref disposed) &&
            contentGeneration == mailContentPresentationLeaseGate.Generation &&
            Volatile.Read(ref selectedAccountSetterRevision) == accountFlight.SetterRevision &&
            ReferenceEquals(Volatile.Read(ref selectedAccount), accountFlight.Account) &&
            originalAdmission.AccountSelectionIntentRevision == selectedAccountSelectionIntentRevision &&
            originalAdmission.RowSetterRevision == selectedMessageSetterRevision &&
            originalAdmission.RowStorageRevision == selectedMessageStorageRevision &&
            originalAdmission.ViewGeneration == mailWorkspaceSession.ViewGeneration &&
            originalAdmission.LoadGeneration == mailWorkspaceSession.LoadGeneration &&
            readVersion == mailWorkspaceSession.ReaderGeneration &&
            ReferenceEquals(Volatile.Read(ref selectedMessage), selected) &&
            string.Equals(selected?.AccountId, originalAdmission.RowAccountId, StringComparison.Ordinal) &&
            string.Equals(selected?.Id, originalAdmission.RowMessageId, StringComparison.Ordinal) &&
            string.Equals(selected?.Summary.LocalIncarnationToken,
                originalAdmission.RowLocalIncarnationToken, StringComparison.Ordinal);
        bool OwnsReader() => !cancellationToken.IsCancellationRequested &&
            ownsPagePresentation?.Invoke() != false && OwnsReaderStorage();
        bool MaySetReaderHeadline() => mayPublishHeadline?.Invoke() != false;
        async Task<MailContentActorPublicationKind> PublishReaderAsync(
            Func<Func<bool>, bool> actorSteps)
        {
            if (flight is null)
                return actorSteps(OwnsReader)
                    ? MailContentActorPublicationKind.CommittedCurrent
                    : MailContentActorPublicationKind.ActorStepsHeld;
            return await mailContentReaderFlights!.TryPublishAsync(
                flight, current => actorSteps(() => current() && OwnsReader()));
        }
        async Task<bool> PublishReaderUnavailableAsync(
            string reminderStatus, string trustStatus, bool publishHeadline)
        {
            var outcome = await PublishReaderAsync(current =>
            {
                bool Step(Action action)
                {
                    if (!current()) return false;
                    action();
                    return current();
                }
                if (!Step(() => _ = TryStoreSelectedMessageDetail(
                        MessageDetailViewModel.Empty, current, advancePagePresentation))) return false;
                if (!Step(() => SetSelectedMessageLabelFromReader(null, current))) return false;
                if (!Step(() => SelectedMessageReminderStatus = reminderStatus)) return false;
                if (!Step(() => SelectedSenderTrustStatus = trustStatus)) return false;
                if (publishHeadline && MaySetReaderHeadline() &&
                    !Step(() =>
                    {
                        if (mayPublishHeadline is null) StatusText = reminderStatus;
                        else _ = SetStatusText(reminderStatus,
                            _ => current() && MaySetReaderHeadline());
                    })) return false;
                if (!Step(NotifyMailSafetyChanged)) return false;
                return Step(() => OnPropertyChanged(nameof(DetailPaneTitle)));
            });
            return outcome == MailContentActorPublicationKind.CommittedCurrent;
        }

        MailReaderCompletion Complete(
            MailReaderCompletionKind requested,
            MessageDetailViewModel? candidateDetail = null)
        {
            var kind = requested;
            // Headless awaits may resume off the presentation actor. Observe
            // exact storage/revision here; actor ownership belongs to the
            // later result-publication handoff, not this producer receipt.
            if (cancellationToken.IsCancellationRequested || !OwnsReaderStorage() ||
                (flight is not null && !flight.IsCurrent))
            {
                kind = MailReaderCompletionKind.Superseded;
            }
            else if (requested == MailReaderCompletionKind.EmptySelection &&
                     (selected is not null ||
                      !ReferenceEquals(Volatile.Read(ref selectedMessageDetail),
                          MessageDetailViewModel.Empty)))
            {
                kind = MailReaderCompletionKind.HeldUnverified;
            }
            else if (requested == MailReaderCompletionKind.VerifiedContent &&
                     (selectedSummary is null || candidateDetail is null ||
                      !candidateDetail.HasUsableProjection ||
                      !ReferenceEquals(Volatile.Read(ref selectedMessageDetail), candidateDetail) ||
                      !string.Equals(candidateDetail.AccountId, selectedSummary.AccountId,
                          StringComparison.Ordinal) ||
                      !string.Equals(candidateDetail.MessageId, selectedSummary.Id,
                          StringComparison.Ordinal) ||
                      !string.Equals(candidateDetail.LocalIncarnationToken,
                          selectedSummary.LocalIncarnationToken, StringComparison.Ordinal)))
            {
                kind = MailReaderCompletionKind.HeldUnverified;
            }

            return new(kind, accountFlight.SetterRevision, accountFlight.Account,
                readVersion, selected,
                kind == MailReaderCompletionKind.VerifiedContent ? candidateDetail : null,
                effectReceipt.Kind, effectReceipt.Source,
                effectReceipt.CommittedQueueOperationId,
                StoredReadObservation: effectReceipt.StoredReadObservation);
        }
        if (!OwnsReaderStorage() ||
            (selected?.SummaryRevision ?? 0) != originalAdmission.RowSummaryRevision)
            return Complete(MailReaderCompletionKind.Superseded);
        await YieldToBackgroundDispatcherAsync();
        cancellationToken.ThrowIfCancellationRequested();

        if (selected is null || selectedSummary is null)
        {
            if (readVersion != mailWorkspaceSession.ReaderGeneration || selectedMessage is not null)
            {
                return Complete(MailReaderCompletionKind.Superseded);
            }

            var publishedEmpty = await PublishReaderUnavailableAsync(
                "Select a message to add snooze or follow-up reminders.",
                "Select a message to inspect sender trust.", publishHeadline: false);
            return Complete(publishedEmpty
                ? MailReaderCompletionKind.EmptySelection
                : MailReaderCompletionKind.HeldUnverified);
        }

        if (LegacySampleMailboxIdentity.IsReservedAccountId(selected.AccountId))
        {
            if (readVersion != mailWorkspaceSession.ReaderGeneration ||
                selectedMessage?.Id != selected.Id || selectedMessage.AccountId != selected.AccountId)
                return Complete(MailReaderCompletionKind.Superseded);
            await PublishReaderUnavailableAsync(
                "Historical sample mail is held for local ownership review.",
                "Historical sample mail is held for local ownership review.", publishHeadline: true);
            return Complete(MailReaderCompletionKind.HeldUnverified);
        }

        MailReaderSnapshot? readerSnapshot;
        try
        {
            readerSnapshot = string.IsNullOrWhiteSpace(selectedSummary.LocalIncarnationToken)
                ? null
                : await queryService.ReadSelectedMessageSnapshotAsync(
                    selectedSummary.AccountId, selectedSummary.Id, selectedSummary.LocalIncarnationToken,
                    AccountBoundMailExportLimits.MaximumArtifactBytes, cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (readVersion != mailWorkspaceSession.ReaderGeneration ||
                !string.Equals(selectedMessage?.AccountId, selectedSummary.AccountId, StringComparison.Ordinal) ||
                !string.Equals(selectedMessage?.Id, selectedSummary.Id, StringComparison.Ordinal) ||
                !string.Equals(selectedMessage?.Summary.LocalIncarnationToken,
                    selectedSummary.LocalIncarnationToken, StringComparison.Ordinal))
                return Complete(MailReaderCompletionKind.Superseded);
            await PublishReaderUnavailableAsync(
                "Selected message content could not be verified.",
                "Selected message content could not be verified.", publishHeadline: true);
            Debug.WriteLine($"Selected message reader held: {error.GetType().Name}");
            return Complete(MailReaderCompletionKind.HeldUnverified);
        }
        var message = readerSnapshot?.Message;
        AppStartupTrace.Write("Message reader: message record loaded.");
        if (message is null ||
            string.IsNullOrWhiteSpace(selectedSummary.LocalIncarnationToken) ||
            !string.Equals(message.Summary.AccountId, selectedSummary.AccountId, StringComparison.Ordinal) ||
            !string.Equals(message.Summary.Id, selectedSummary.Id, StringComparison.Ordinal) ||
            !string.Equals(message.Summary.LocalIncarnationToken,
                selectedSummary.LocalIncarnationToken, StringComparison.Ordinal))
        {
            if (readVersion != mailWorkspaceSession.ReaderGeneration ||
                !string.Equals(selectedMessage?.AccountId, selected.AccountId, StringComparison.Ordinal) ||
                !string.Equals(selectedMessage?.Id, selected.Id, StringComparison.Ordinal) ||
                !string.Equals(selectedMessage?.Summary.LocalIncarnationToken,
                    selectedSummary.LocalIncarnationToken, StringComparison.Ordinal))
            {
                return Complete(MailReaderCompletionKind.Superseded);
            }

            await PublishReaderUnavailableAsync(
                "Selected message is no longer available.",
                "Selected message is no longer available.", publishHeadline: false);
            return Complete(MailReaderCompletionKind.HeldUnverified);
        }

        var readerContent = message.HasUsableProjection
            ? SafeHtmlRenderer.ReadForReader(message.HtmlBody, message.PlainTextBody, message.Summary.From)
            : SafeHtmlRenderer.ReadForReader(null, null, null);
        var safeHtml = readerContent.SafeHtmlText;
        var rawSource = readerSnapshot!.RawMime;
        var threadSource = loadedMessageRows.Count == 0
            ? Messages
            : loadedMessageRows;
        var threadMessages = threadSource
            .Where(row => row.ThreadId == selected.ThreadId &&
                string.Equals(row.AccountId, selected.AccountId, StringComparison.Ordinal))
            .OrderBy(row => row.Summary.Date)
            .ToArray();
        var labels = readerSnapshot.Labels
            .Select(label => new MessageLabelViewModel(label))
            .ToArray();
        var smartAddressLookup = await BuildSmartAddressLookupAsync([message.Summary], cancellationToken);
        var displayBody = !message.HasUsableProjection ? UnavailableMessageContentText :
            string.IsNullOrWhiteSpace(safeHtml) ? message.PlainTextBody : safeHtml;
        cancellationToken.ThrowIfCancellationRequested();
        if (readVersion != mailWorkspaceSession.ReaderGeneration ||
            !string.Equals(selectedMessage?.AccountId, selected.AccountId, StringComparison.Ordinal) ||
            !string.Equals(selectedMessage?.Id, selected.Id, StringComparison.Ordinal) ||
            !string.Equals(selectedMessage?.Summary.LocalIncarnationToken,
                selectedSummary.LocalIncarnationToken, StringComparison.Ordinal))
        {
            return Complete(MailReaderCompletionKind.Superseded);
        }

        var remoteImages = readerContent.RemoteImages
            .Select(source => new RemoteMessageImageViewModel(
                source, remoteMessageDecodedBudget))
            .ToArray();
        var printableText = UnavailableMessageContentText;
        if (message.HasUsableProjection)
        {
            printableText = TryBuildPrintableExportText(message, out var projectedPrintableText)
                ? projectedPrintableText
                : "Printable text is unavailable because the HTML body could not be converted safely. Export original EML to preserve the source.";
        }

        var publishedDetail = new MessageDetailViewModel(
            messageId: message.Summary.Id,
            subject: message.Summary.Subject,
            from: message.Summary.From,
            fromDisplay: FormatSmartAddress(message.Summary.From, smartAddressLookup),
            to: string.Join(", ", message.Summary.To),
            toDisplay: FormatSmartAddressList(message.Summary.To, smartAddressLookup),
            cc: string.Join(", ", message.Summary.Cc),
            ccDisplay: FormatSmartAddressList(message.Summary.Cc, smartAddressLookup),
            dateLabel: message.Summary.HasKnownDate
                ? message.Summary.Date.LocalDateTime.ToString("dddd, MMMM d yyyy HH:mm") : "Unknown date",
            plainTextBody: message.HasUsableProjection ? message.PlainTextBody : string.Empty,
            safeHtmlText: safeHtml,
            displayBody: displayBody,
            summaryPreview: BuildReaderSummaryPreview(message, displayBody),
            summaryMetadata: BuildReaderSummaryMetadata(message, labels, threadMessages.Length),
            printableText: printableText,
            messageHeaders: ExtractRawHeaders(rawSource),
            rawSource: rawSource,
            accessibilitySummary: BuildMessageAccessibilitySummary(message, threadMessages.Length),
            links: readerContent.Links,
            remoteImages: remoteImages,
            attachments: (message.HasUsableProjection ? message.Attachments : Array.Empty<AttachmentMetadata>())
                .Select(attachment =>
                {
                    AttachmentViewModel? action = null;
                    action = new AttachmentViewModel(
                        attachment,
                        SaveAttachmentAsync,
                        PreviewAttachmentAsync,
                        OpenAttachmentAsync,
                        candidate => RecoverAttachmentAsync(candidate,
                            message.Summary.AccountId, message.Summary.Id),
                        canAct: () => IsCurrentReaderAttachmentActionRow(action),
                        requiresFullAccountRecoveryConfirmation: true);
                    return action!;
                })
                .ToArray(),
            threadMessages: threadMessages,
            labels: labels,
            contentObservation: message.ContentObservation,
            hasUsableProjection: message.HasUsableProjection,
            htmlDisplayLimited: readerContent.HtmlDisplayLimited,
            interactiveContentLimited: readerContent.InteractiveContentLimited)
        {
            AccountId = message.Summary.AccountId,
            LocalIncarnationToken = message.Summary.LocalIncarnationToken,
            RecordedImportance = message.Summary.RecordedImportance,
            RemoteContentWitness = MessageDetailViewModel.CreateRemoteContentWitness(message),
            RawMimeStatus = readerSnapshot.RawStatus,
            RawPointerWitness = readerSnapshot.RawPointerWitness,
            SelectedOriginalContentWitness = readerSnapshot.ContentWitness,
            SelectedOriginalAccountIncarnationId = readerSnapshot.AccountIncarnationId,
            LocalArchiveSource = readerSnapshot.LocalArchiveSource
        };
        SelectedMessageDetailStoreAdmission storeAdmission = default;
        Exception? detailPublicationFailure = null;
        MailContentActorPublicationKind detailPublication;
        try
        {
            detailPublication = await PublishReaderAsync(current =>
            {
                if (!current()) return false;
                SetSelectedMessageLabelFromReader(labels.FirstOrDefault(), current);
                if (!current()) return false;
                return TryStoreSelectedMessageDetail(
                    publishedDetail, current, advancePagePresentation,
                    takeRejectedResources: true, out storeAdmission) ==
                    SelectedMessageDetailStoreResult.CommittedCurrent && current();
            });
        }
        catch (Exception error) { detailPublicationFailure = error; throw; }
        finally
        {
            // The exact out receipt records transfer before store callbacks.
            // A pre-claim or label refusal leaves fresh resources here; shared
            // current detail arrays are protected by the existing retire owner.
            if (!storeAdmission.RejectedResourcesAccepted)
            {
                try { RetireRejectedMessageDetail(publishedDetail, selectedMessageDetail); }
                catch (Exception cleanup) when (detailPublicationFailure is not null)
                { ReportSelectedMessageDetailCleanupFailure("Reader", detailPublicationFailure, cleanup); }
            }
        }
        if (detailPublication != MailContentActorPublicationKind.CommittedCurrent)
            return Complete(MailReaderCompletionKind.HeldUnverified);
        AppStartupTrace.Write("Message reader: detail model published.");
        cancellationToken.ThrowIfCancellationRequested();
        if (readVersion != mailWorkspaceSession.ReaderGeneration ||
            !string.Equals(selectedMessage?.AccountId, selectedSummary.AccountId, StringComparison.Ordinal) ||
            !string.Equals(selectedMessage?.Id, selectedSummary.Id, StringComparison.Ordinal) ||
            !string.Equals(selectedMessage?.Summary.LocalIncarnationToken,
                selectedSummary.LocalIncarnationToken, StringComparison.Ordinal))
        {
            return Complete(MailReaderCompletionKind.Superseded);
        }

        if (!OwnsReaderStorage()) return Complete(MailReaderCompletionKind.Superseded);
        if (!suppressAutomaticEffects)
            await MarkSelectedMessageReadIfNeededAsync(
                selected, readerSnapshot!, cancellationToken, effectReceipt,
                PublishReaderAsync, OwnsReaderStorage, mayPublishHeadline, advancePagePresentation);
        if (!OwnsReader()) return Complete(MailReaderCompletionKind.Superseded);
        var reminderObservation = await ReadReminderStatusForReaderAsync(
            selected, cancellationToken);
        var statusPublication = await PublishReaderAsync(current =>
        {
            bool Step(Action action)
            {
                if (!current()) return false;
                action();
                return current();
            }
            if (!Step(() => SelectedMessageReminderStatus = reminderObservation.Status))
                return false;
            var sender = SenderPreferenceService.NormalizeEmail(selected.Sender);
            var trustStatus = string.IsNullOrWhiteSpace(sender)
                ? "Selected sender does not include an email address."
                : FindSenderPreference(sender) is { } preference
                    ? $"{preference.Kind} sender: {sender}."
                    : $"No preference saved for {sender}.";
            if (!Step(() => SelectedSenderTrustStatus = trustStatus)) return false;
            if (reminderObservation.ErrorType is { } errorType &&
                !Step(() => AddAudit("TAPAL", "Message reminder lookup held", errorType)))
                return false;
            if (!Step(NotifyMailSafetyChanged)) return false;
            return Step(() => OnPropertyChanged(nameof(DetailPaneTitle)));
        });
        if (statusPublication != MailContentActorPublicationKind.CommittedCurrent)
            return Complete(MailReaderCompletionKind.HeldUnverified);
        AppStartupTrace.Write("Message reader: deferred read completed.");
        // The generated detail setter and every later notification can reenter.
        // Only this read's exact detail may yield a verified producer receipt.
        return Complete(message.HasUsableProjection
            ? MailReaderCompletionKind.VerifiedContent
            : MailReaderCompletionKind.HeldUnverified, publishedDetail);
    }

    private async Task<(string Status, string? ErrorType)> ReadReminderStatusForReaderAsync(
        MessageRowViewModel row, CancellationToken cancellationToken)
    {
        try
        {
            var matching = (await mailReminderService.ListOpenAsync(cancellationToken))
                .Where(reminder =>
                    string.Equals(reminder.MessageId, row.Id, StringComparison.Ordinal) &&
                    string.Equals(reminder.AccountId, row.AccountId, StringComparison.Ordinal))
                .ToArray();
            return (matching.Length switch
            {
                0 => "No open reminder for this message.",
                1 => $"{matching[0].Kind} due {matching[0].DueAtUtc.ToLocalTime():MMM d, HH:mm}: {matching[0].Note}",
                _ => "Multiple open reminders for this message. Open Reminders in Settings to choose the exact row."
            }, null);
        }
        catch (Exception exception) when (IsPrivateDocumentFailure(exception))
        {
            return ("Private mail reminders could not be authenticated. The original file was retained for support review.",
                exception.GetType().Name);
        }
    }

    private async Task MarkSelectedMessageReadIfNeededAsync(
        MessageRowViewModel row,
        MailReaderSnapshot readerSnapshot,
        CancellationToken cancellationToken,
        MailAutoMarkReadEffectReceipt effectReceipt,
        ReaderActorPublisher publishReader,
        Func<bool> ownsOriginalReader,
        Func<bool>? mayPublishHeadline = null,
        Action<MailReaderAdmissionWitness?>? advancePagePresentation = null)
    {
        if (cancellationToken.IsCancellationRequested || !ownsOriginalReader()) return;
        bool MaySetReaderHeadline() => mayPublishHeadline?.Invoke() != false;
        var observedSummary = readerSnapshot.Message.Summary;
        if (!AllowsAppEffect(TapalAppEffect.ProviderMailChanges) ||
            !MarkSelectedMessageRead || IsReadOnlyLocalArchive(observedSummary.AccountId))
            return;
        if (string.IsNullOrWhiteSpace(readerSnapshot.AccountIncarnationId) ||
            string.IsNullOrWhiteSpace(observedSummary.LocalIncarnationToken))
            throw new InvalidOperationException("The original automatic read source is unavailable.");
        var originalSource = new SelectedOriginalMessageSource(
            observedSummary.AccountId, readerSnapshot.AccountIncarnationId,
            observedSummary.Id, observedSummary.LocalIncarnationToken);
        effectReceipt.BindSource(originalSource);

        ExceptionDispatchInfo? effectFailure = null;
        try
        {
            if (observedSummary.IsRead)
            {
                // This snapshot already observed read state; no new command or
                // durable acknowledgement belongs to this reader.
                effectReceipt.MarkAlreadyRead();
            }
            else
            {
                effectReceipt.MarkAttempting();
                try
                {
                    var remoteLocation = await ToRemoteLocationAsync(
                        row, cancellationToken, observedSummary);
                    // Source/configuration checks below do not own reader UI
                    // intake. Refuse this original attempt before queue entry;
                    // no lower command or durable effect has been invoked.
                    if (cancellationToken.IsCancellationRequested || !ownsOriginalReader())
                    { effectReceipt.MarkHeld(); return; }
                    await QueueStateOperationAsync(
                        row,
                        MessageOperationKind.MarkRead,
                        new MarkReadMailOperation(remoteLocation, true),
                        cancellationToken,
                        observedSummary,
                        onDurableCommit: effectReceipt.MarkAcknowledged,
                        automaticSource: originalSource,
                        onAutomaticResult: effectReceipt.ObserveResult);
                }
                catch (InvalidOperationException exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // A later backlog refresh may fail after the store acknowledged
                    // the write. Never reinterpret that durable effect as held.
                    if (effectReceipt.Kind == MailAutoMarkReadEffectKind.Acknowledged)
                    {
                        _ = await PublishMailContentRefreshProjectionAsync(() =>
                        {
                            if (disposed) return false;
                            AddAudit("TAPAL", "Automatic mark-read acknowledged; refresh held",
                                exception.GetType().Name);
                            return !disposed;
                        }, CancellationToken.None);
                    }
                    else if (effectReceipt.Kind == MailAutoMarkReadEffectKind.AlreadyRead)
                    {
                        throw;
                    }
                    else
                    {
                        effectReceipt.MarkHeld();
                        _ = await publishReader(current =>
                        {
                            if (!current()) return false;
                            if (MaySetReaderHeadline())
                            {
                                const string headline = "Message opened; automatic mark-read was held. Refresh the message before retrying.";
                                if (mayPublishHeadline is null) StatusText = headline;
                                else _ = SetStatusText(headline,
                                    _ => current() && MaySetReaderHeadline());
                            }
                            return current();
                        });
                        _ = await PublishMailContentRefreshProjectionAsync(() =>
                        {
                            if (disposed) return false;
                            AddAudit("TAPAL", "Automatic mark-read held", exception.GetType().Name);
                            return !disposed;
                        }, CancellationToken.None);
                        return;
                    }
                }
                catch
                {
                    effectReceipt.MarkUnknown();
                    throw;
                }
            }
        }
        catch (Exception exception)
        {
            effectFailure = ExceptionDispatchInfo.Capture(exception);
        }

        // Join the original durable-commit receipt before cancellable reader
        // refresh work, even when its producer or callback already failed.
        try
        {
            if (effectReceipt.Kind == MailAutoMarkReadEffectKind.Acknowledged)
                _ = await PublishMailContentRefreshProjectionAsync(() =>
                {
                    if (disposed) return false;
                    AddAudit("User", "Opened message marked read", "One message");
                    return !disposed;
                }, CancellationToken.None);
        }
        catch (Exception exception)
        {
            effectFailure ??= ExceptionDispatchInfo.Capture(exception);
        }
        effectFailure?.Throw();

        var updated = await queryService.ReadMessageAsync(originalSource.MessageId, cancellationToken);
        IReadOnlyList<MessageRowSignalChipViewModel>? signalChips = null;
        if (updated is not null &&
            string.Equals(updated.Summary.Id, observedSummary.Id, StringComparison.Ordinal) &&
            string.Equals(updated.Summary.AccountId, observedSummary.AccountId, StringComparison.Ordinal) &&
            string.Equals(updated.Summary.LocalIncarnationToken,
                observedSummary.LocalIncarnationToken, StringComparison.Ordinal))
        {
            var signalContext = await BuildMessageRowSignalContextAsync([updated.Summary], cancellationToken);
            signalChips = BuildMessageRowSignalChips(updated.Summary, signalContext);
        }
        _ = await publishReader(current =>
        {
            bool Step(Action action)
            {
                if (!current()) return false;
                action();
                return current();
            }
            if (updated is not null && signalChips is not null)
            {
                var matchingRows = loadedMessageRows
                    .Concat(selectedMessage is { } openedRow ? [openedRow] : [])
                    .Where(item => string.Equals(item.Id, observedSummary.Id, StringComparison.Ordinal) &&
                        string.Equals(item.AccountId, observedSummary.AccountId, StringComparison.Ordinal) &&
                        string.Equals(item.Summary.LocalIncarnationToken,
                            observedSummary.LocalIncarnationToken, StringComparison.Ordinal))
                    .Distinct()
                    .ToArray();
                foreach (var matchingRow in matchingRows)
                {
                    // Publish chips before the read summary so an observer
                    // never sees a read row with its old Unread signal.
                    if (!Step(() => matchingRow.ReplaceSignalChips(signalChips))) return false;
                    if (!Step(() =>
                        {
                            if (advancePagePresentation is not null &&
                                ReferenceEquals(matchingRow, selectedMessage))
                            {
                                var original = CaptureMailReaderAdmissionWitness();
                                advancePagePresentation(original with
                                { RowSummaryRevision = checked(original.RowSummaryRevision + 1) });
                            }
                            matchingRow.ReplaceSummary(updated.Summary,
                                effectReceipt.ObserveStoredRead);
                        })) return false;
                }
            }
            if (effectReceipt.Kind == MailAutoMarkReadEffectKind.Acknowledged &&
                MaySetReaderHeadline() &&
                !Step(() =>
                {
                    if (mayPublishHeadline is null) StatusText = "Opened message marked read";
                    else _ = SetStatusText("Opened message marked read",
                        _ => current() && MaySetReaderHeadline());
                })) return false;
            return Step(RefreshSelectionState);
        });
        await RefreshNotificationBadgeAsync(cancellationToken);
    }

}
