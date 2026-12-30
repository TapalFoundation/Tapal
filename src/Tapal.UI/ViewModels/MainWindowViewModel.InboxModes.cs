using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.ViewModels;

public enum MailListTransitionKind { Mode, AllMail, Return, Unread }

internal enum MailListTransitionOutcome { Published, Held, Superseded }

internal sealed record MailListControlWitness(
    long SearchIntent, long SourceIntent, long FilterIntent, long FolderIntent,
    long ModeCommitRevision, long ResetIntent, long ViewGeneration,
    long NavigationIntent, long CompanionIntent);

// The event carries the source as it existed before any Starting subscriber ran.
// Node references and intent revisions remain immutable across subscriber order.
public sealed class MailListSelectionWitness
{
    internal MailListSelectionWitness(long transitionId, AccountNodeViewModel? account,
        FolderNodeViewModel? folder, long accountIntentRevision, long folderIntentRevision,
        MailListControlWitness controls)
    {
        TransitionId = transitionId;
        Account = account;
        Folder = folder;
        AccountId = account?.Id;
        FolderId = folder?.Id;
        ModeAccountId = account?.IsUnified == true ? null : AccountId;
        AccountIntentRevision = accountIntentRevision;
        FolderIntentRevision = folderIntentRevision;
        Controls = controls;
    }

    public long TransitionId { get; }
    public AccountNodeViewModel? Account { get; }
    public FolderNodeViewModel? Folder { get; }
    public string? AccountId { get; }
    public string? FolderId { get; }
    public string? ModeAccountId { get; }
    public long AccountIntentRevision { get; }
    public long FolderIntentRevision { get; }
    internal MailListControlWitness Controls { get; }
}

public sealed class MailListTransitionEventArgs(
    MailListTransitionKind kind, MailListSelectionWitness source) : EventArgs
{
    public MailListTransitionKind Kind { get; } = kind;
    public long TransitionId => Source.TransitionId;
    public MailListSelectionWitness Source { get; } = source ?? throw new ArgumentNullException(nameof(source));
    public string? AnchorAccountId { get; set; }
    public string? AnchorMessageId { get; set; }
}

public sealed class MailListTransitionCompletedEventArgs(
    long transitionId, bool restore, bool restoreCurrentViewport = false,
    bool abortedBeforeEffect = false) : EventArgs
{
    public long TransitionId { get; } = transitionId;
    public bool Restore { get; } = restore;
    public bool RestoreCurrentViewport { get; } = restoreCurrentViewport;
    // Only a failed Starting admission has not touched All Mail/Return state.
    // A later canceled read can report Restore=false after All Mail was entered.
    public bool AbortedBeforeEffect { get; } = abortedBeforeEffect;
}

public sealed partial class MainWindowViewModel
{
    private readonly InboxModePreferenceService inboxModePreferenceService;
    private InboxModePreferenceDocument inboxModePreferences = InboxModePreferenceService.Defaults();
    private bool inboxModesRecovered;
    private InboxGroupingDimension groupedMailboxDimension = InboxGroupingDimension.Sender;
    private long appliedInboxModeCommitRevision;
    private int mailListSynchronousNotificationDepth;
    private bool suppressInboxSearchDispatch;
    private long inboxModeResetPresentationRevision;
    private long inboxModePreferenceReadRevision;
    private AllMailReturnState? allMailReturnState;
    private long mailListTransitionGeneration;
    private bool isAllMailReturnPending;
    private long allMailReturnMaskTransitionId;
    private CancellationToken allMailReturnLoadToken;
    private const int MaximumInboxContinuityDepth = 50_000;

    // A transition keeps the selected identity and enough raw rows to reach it
    // after Focus/Grouped reordering. Visual scroll/focus restoration is owned by
    // MainWindow, which can see realized list containers.
    private sealed record MailListContinuity(
        string? SelectedAccountId,
        string? SelectedMessageId,
        int MinimumRawDepth,
        string? AnchorAccountId = null,
        string? AnchorMessageId = null,
        long TransitionId = 0,
        MailListSelectionWitness? Source = null,
        MailRefreshIntent? ExpectedRefresh = null,
        IReadOnlySet<(string AccountId, string MessageId)>? BulkSelectedIds = null)
    {
        // A one-source view is an explicit navigation context, independent of
        // saved Focus/Grouped filtering and the reminder-only message set.
        public MailListControlWitness? Controls { get; init; }
        public InboxModeCommitReceipt? ModeCommitReceipt { get; init; }
        public InboxModeCommand? ModeCommand { get; init; }
        public MailSourceLifetimeClaim? SourceNavigation { get; init; }
        public ImapHistoryWriteResult? HistoricalPage { get; init; }
        public ImapHistoryTransactionObservation? HistoricalPageRead { get; init; }
        public ImapHistoryTransactionObservation? HistoricalPageRecheck { get; init; }
        public BulkSelectionRowWitness[]? BulkSelectedRowWitnesses { get; init; }
        public long BulkSelectionRevision { get; init; }
        public IReadOnlyList<AccountSpecialFolderPolicySnapshot>? PriorEnteredCohort { get; init; }
    }

    public event EventHandler<MailListTransitionEventArgs>? MailListTransitionStarting;
    public event EventHandler<MailListTransitionCompletedEventArgs>? MailListTransitionCompleted;

    private MailListContinuity CaptureMailListContinuity() => new(
        mailWorkspaceSession.SelectedIdentity?.AccountId,
        mailWorkspaceSession.SelectedIdentity?.MessageId,
        Math.Max(PageSize, messageQueryOffset),
        BulkSelectedIds: Messages.Where(row => row.IsSelected)
            .Select(row => (row.AccountId, row.Id)).ToHashSet())
    {
        BulkSelectedRowWitnesses = CaptureBulkSelectionRowWitnesses(),
        BulkSelectionRevision = Interlocked.Read(ref bulkSelectionIntentRevision),
        PriorEnteredCohort = mailContentListReceipt?.EnteredSpecialFolderCohort?.ToArray()
    };

    private MailListContinuity? BeginMailListTransition(
        MailListTransitionKind kind,
        MailListContinuity continuity, MailListSelectionWitness? requiredSource = null)
    {
        // Refuse before notifying a window when this command has no live owner.
        if (disposed || mailContentActorHandoffUnavailable ||
            Volatile.Read(ref startupShutdownRequested) ||
            statusPresentationActor is { IsCurrentActor: false })
            return null;

        if (requiredSource is not null && !OwnsMailListTransitionSource(requiredSource)) return null;
        var transitionId = checked(++mailListTransitionGeneration);
        var controls = requiredSource?.Controls ?? CaptureMailListControlWitness();
        var expectedRefresh = continuity.ExpectedRefresh ?? CaptureMailRefreshIntent();
        var source = requiredSource is { } captured
            ? new MailListSelectionWitness(transitionId, captured.Account, captured.Folder,
                captured.AccountIntentRevision, captured.FolderIntentRevision, controls)
            : new MailListSelectionWitness(transitionId, selectedAccount, selectedFolder,
                selectedAccountSelectionIntentRevision, selectedFolderSelectionIntentRevision, controls);
        if (!OwnsMailListTransitionSource(source)) return null;
        var args = new MailListTransitionEventArgs(kind, source);
        try
        {
            RunMailListNotification(() => MailListTransitionStarting?.Invoke(this, args));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A subscriber can fail after the window captured a provisional
            // pre-All-Mail anchor. Release only this transition's viewport;
            // preserve the original subscriber failure for the command caller.
            NotifyAbortedMailListTransition(transitionId);
            throw;
        }
        if (!OwnsMailListTransitionSource(source))
        {
            NotifyAbortedMailListTransition(transitionId);
            return null;
        }
        return continuity with
        {
            AnchorAccountId = args.AnchorAccountId,
            AnchorMessageId = args.AnchorMessageId,
            TransitionId = transitionId,
            Source = source,
            Controls = controls,
            ExpectedRefresh = expectedRefresh
        };
    }

    private void NotifyAbortedMailListTransition(long transitionId)
    {
        var args = new MailListTransitionCompletedEventArgs(
            transitionId, false, abortedBeforeEffect: true);
        // A public observer preceding the window may throw. An aborted
        // Starting must still reach every later observer so its provisional
        // viewport cannot outlive this exact rejected transition.
        var handlers = MailListTransitionCompleted?.GetInvocationList();
        if (handlers is null) return;
        foreach (var handler in handlers)
        {
            try
            {
                RunMailListNotification(() => ((EventHandler<MailListTransitionCompletedEventArgs>)handler)(this, args));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Mail list abort observer held: {exception.GetType().Name}");
            }
        }
    }

    private string MailListStatusText
    {
        set => RunMailListNotification(() => StatusText = value);
    }

    private bool SetMailListStatusText(string value, Func<long, bool> owns) =>
        RunMailListNotification(() => SetStatusText(value, owns));

    private void AddMailListAudit(string actor, string action, string detail) =>
        RunMailListNotification(() => AddAudit(actor, action, detail));

    private bool AddMailListAuditOwned(string actor, string action, string detail, Func<bool> owns) =>
        RunMailListNotification(() => AddAuditOwned(actor, action, detail, owns));

    private void RunMailListNotification(Action notify)
    {
        checked { mailListSynchronousNotificationDepth++; }
        try { notify(); }
        finally { mailListSynchronousNotificationDepth--; }
    }

    private T RunMailListNotification<T>(Func<T> notify)
    {
        checked { mailListSynchronousNotificationDepth++; }
        try { return notify(); }
        finally { mailListSynchronousNotificationDepth--; }
    }

    private static Task ObserveInboxModeRefusal() => ObserveInboxModeCommandRefusal(
        "Inbox mode changes cannot run inside mailbox notifications. Retry after the current callback returns.");

    private MailListControlWitness CaptureMailListControlWitness() => new(
        mailSearchFieldIntentRevision, selectedMailboxSourceSetterRevision,
        activeMailboxSourceFilterIntentRevision, selectedFolderSelectionIntentRevision,
        appliedInboxModeCommitRevision, inboxModeResetPresentationRevision,
        mailWorkspaceSession.ViewGeneration,
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem],
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem]);

    private bool OwnsMailListControls(MailListControlWitness controls) =>
        controls.SearchIntent == mailSearchFieldIntentRevision &&
        controls.SourceIntent == selectedMailboxSourceSetterRevision &&
        controls.FilterIntent == activeMailboxSourceFilterIntentRevision &&
        controls.FolderIntent == selectedFolderSelectionIntentRevision &&
        controls.ModeCommitRevision == appliedInboxModeCommitRevision &&
        controls.ResetIntent == inboxModeResetPresentationRevision &&
        controls.ViewGeneration == mailWorkspaceSession.ViewGeneration &&
        controls.NavigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
        controls.CompanionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];

    private bool OwnsMailListTransitionSource(MailListSelectionWitness source) =>
        !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
        source.TransitionId == mailListTransitionGeneration &&
        source.AccountIntentRevision == selectedAccountSelectionIntentRevision &&
        source.FolderIntentRevision == selectedFolderSelectionIntentRevision &&
        ReferenceEquals(source.Account, selectedAccount) &&
        ReferenceEquals(source.Folder, selectedFolder) &&
        string.Equals(source.AccountId, selectedAccount?.Id, StringComparison.Ordinal) &&
        string.Equals(source.FolderId, selectedFolder?.Id, StringComparison.Ordinal) &&
        OwnsMailListControls(source.Controls);

    // A multicast Starting invocation can reach the window after an earlier
    // subscriber synchronously admitted a newer transition. The view must
    // reject the older invocation before touching any pending viewport state.
    internal bool OwnsMailListTransitionStarting(MailListSelectionWitness source) =>
        OwnsMailListTransitionSource(source);

    // The window keeps a pre-All-Mail viewport through its Return path.
    // Selection intent, not just a repeated account ID or node reference,
    // decides whether that saved viewport still belongs to this account.
    internal bool IsMailListTransitionAccountCurrent(MailListSelectionWitness source) =>
        !disposed && source.AccountIntentRevision == selectedAccountSelectionIntentRevision &&
        ReferenceEquals(source.Account, selectedAccount) &&
        string.Equals(source.AccountId, selectedAccount?.Id, StringComparison.Ordinal);

    private bool IsMailListTransitionSourceCurrent(MailListContinuity continuity) =>
        continuity.Source is { } source &&
        !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
        source.TransitionId == mailListTransitionGeneration &&
        IsMailListTransitionAccountCurrent(source) &&
        ReferenceEquals(source.Folder, selectedFolder) &&
        source.FolderIntentRevision == selectedFolderSelectionIntentRevision &&
        OwnsMailListControls(continuity.Controls ?? source.Controls);

    private long? ReserveMailListTransitionContentOwner(MailListContinuity continuity)
    {
        if (!IsMailListTransitionSourceCurrent(continuity)) return null;
        var owner = RunMailListNotification(() => ReserveMailContentHoldBeforeContextNotification(
            cancelCurrentLoad: false));
        return OwnsMailListTransitionContentOwner(continuity, owner)
            ? owner : null;
    }

    private bool OwnsMailListTransitionContentOwner(
        MailListContinuity continuity, long owner) =>
        !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
        continuity.TransitionId == mailListTransitionGeneration &&
        continuity.Source is { } source &&
        source.AccountIntentRevision == selectedAccountSelectionIntentRevision &&
        ReferenceEquals(source.Account, selectedAccount) &&
        mailContentPresentationLeaseGate.IsOwner(owner) &&
        (continuity.Controls is not { } controls ||
         controls.ModeCommitRevision == appliedInboxModeCommitRevision &&
         controls.ResetIntent == inboxModeResetPresentationRevision &&
         controls.NavigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
         controls.CompanionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem]);

    private enum MailListOwnedControl { Search, Source, Filter, Folder, View }

    private static MailListContinuity AdvanceExpectedMailListControl(
        MailListContinuity continuity, MailListOwnedControl field)
    {
        var original = continuity.Controls ??
            throw new InvalidOperationException("The original mailbox control witness is unavailable.");
        var advanced = field switch
        {
            MailListOwnedControl.Search => original with { SearchIntent = checked(original.SearchIntent + 1) },
            MailListOwnedControl.Source => original with { SourceIntent = checked(original.SourceIntent + 1) },
            MailListOwnedControl.Filter => original with { FilterIntent = checked(original.FilterIntent + 1) },
            MailListOwnedControl.Folder => original with { FolderIntent = checked(original.FolderIntent + 1) },
            MailListOwnedControl.View => original with { ViewGeneration = checked(original.ViewGeneration + 1) },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        return continuity with { Controls = advanced };
    }

    private MailListContinuity? CaptureOwnedMailListTransitionQuery(MailListContinuity continuity)
    {
        if (continuity.Controls is not { } controls || !OwnsMailListControls(controls)) return null;
        var query = CaptureMailRefreshIntent();
        if (!OwnsMailListControls(controls) || initialized && query is null) return null;
        return continuity with { ExpectedRefresh = query };
    }

    private bool OwnsMailListCommandControls(MailListContinuity continuity, long owner) =>
        OwnsMailListTransitionContentOwner(continuity, owner) &&
        continuity.Controls is { } controls && OwnsMailListControls(controls);

    private async Task<(MailListTransitionOutcome Outcome, MailContentListReceipt? Receipt,
        CancellationToken Token, Func<bool>? PresentationCurrent)> LoadMailListTransitionAsync(
        MailListContinuity continuity, bool completionManagedByCaller = false,
        Func<bool>? beforeTransitionAdmission = null)
    {
        var outcome = MailListTransitionOutcome.Superseded;
        var cancellationToken = new CancellationToken(canceled: true);
        Func<bool>? ownsIngress = null;
        Func<bool>? ownsTransition = null;
        Func<bool>? pagePresentation = null;
        long loadGeneration = 0;
        long pageOwner = 0;
        var loadAdmitted = false;
        Exception? firstFailure = null;
        void RetainFailure(Exception error)
        {
            firstFailure ??= error;
            if (continuity.ModeCommand is { } command) RetainInboxModeCommandFailure(command, error);
        }
        bool OwnsFailure() => ownsTransition?.Invoke() == true &&
            (pageOwner == 0 ? ownsIngress?.Invoke() == true :
                pagePresentation?.Invoke() == true &&
                mailWorkspaceSession.OwnsLoad(loadGeneration, cancellationToken) &&
                (mailContentPresentationLeaseGate.IsOwner(pageOwner) ||
                 mailContentPresentationLeaseGate.CanRead(checked(pageOwner + 1))));
        try
        {
            var admitted = await PublishMailContentRefreshProjectionAsync(() =>
            {
                using var commandPublicationInvocation = new BackgroundOwnedInvocationScope(this);
                if (beforeTransitionAdmission?.Invoke() == false ||
                    disposed || continuity.TransitionId != mailListTransitionGeneration ||
                    continuity.Source is not { } source ||
                    !IsMailListTransitionAccountCurrent(source) ||
                    continuity.Controls is not { } controls || !OwnsMailListControls(controls)) return false;
                var folderIntent = controls.FolderIntent;
                var folder = selectedFolder;
                var sourceIntent = controls.SourceIntent;
                var searchIntent = controls.SearchIntent;
                var filterIntent = controls.FilterIntent;
                var viewGeneration = mailWorkspaceSession.ViewGeneration;
                ownsTransition = () => !disposed && !Volatile.Read(ref startupShutdownRequested) &&
                    continuity.TransitionId == mailListTransitionGeneration &&
                    IsMailListTransitionAccountCurrent(source) &&
                    folderIntent == selectedFolderSelectionIntentRevision &&
                    ReferenceEquals(folder, selectedFolder) &&
                    sourceIntent == selectedMailboxSourceSetterRevision &&
                    searchIntent == mailSearchFieldIntentRevision &&
                    filterIntent == activeMailboxSourceFilterIntentRevision &&
                    viewGeneration == mailWorkspaceSession.ViewGeneration &&
                    controls.ModeCommitRevision == appliedInboxModeCommitRevision &&
                    controls.ResetIntent == inboxModeResetPresentationRevision &&
                    controls.NavigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
                    controls.CompanionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
                cancellationToken = BeginMailProjectionLoad(ownsTransition, out ownsIngress);
                loadGeneration = mailWorkspaceSession.LoadGeneration;
                pagePresentation = ownsIngress;
                loadAdmitted = !cancellationToken.IsCancellationRequested;
                if (completionManagedByCaller && ownsIngress())
                    allMailReturnLoadToken = cancellationToken;
                return loadAdmitted && ownsIngress();
            }, CancellationToken.None);
            if (!admitted)
            {
                outcome = continuity.TransitionId == mailListTransitionGeneration
                    ? MailListTransitionOutcome.Held : MailListTransitionOutcome.Superseded;
                return (outcome, null, cancellationToken, pagePresentation);
            }
            var receipt = await LoadMessagesWithVerifiedReceiptAsync(
                cancellationToken, ownsTransition, continuity,
                beforePageReservation: ownsIngress,
                onPageOwnerReserved: owner => pageOwner = owner,
                onPagePresentationObserved: current => pagePresentation = current);
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                using var commandPublicationInvocation = new BackgroundOwnedInvocationScope(this);
                outcome = cancellationToken.IsCancellationRequested ||
                    ownsTransition?.Invoke() != true || pagePresentation?.Invoke() != true
                        ? MailListTransitionOutcome.Superseded
                        : receipt is not null
                            ? MailListTransitionOutcome.Published
                            : MailListTransitionOutcome.Held;
                if (outcome == MailListTransitionOutcome.Published) AcknowledgeInboxModePresentation(continuity);
                return outcome != MailListTransitionOutcome.Superseded;
            }, CancellationToken.None);
            return (outcome, outcome == MailListTransitionOutcome.Published ? receipt : null,
                cancellationToken, pagePresentation);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            RetainFailure(exception);
            if (loadAdmitted && cancellationToken.IsCancellationRequested ||
                continuity.TransitionId != mailListTransitionGeneration)
                return (MailListTransitionOutcome.Superseded, null, cancellationToken, pagePresentation);
            try
            {
                _ = await PublishMailContentRefreshProjectionAsync(() =>
                {
                    using var commandPublicationInvocation = new BackgroundOwnedInvocationScope(this);
                    if (!OwnsFailure()) return false;
                    var current = CaptureMailProjectionContinuation(OwnsFailure);
                    const string detail = "Mailbox transition incomplete. Review the current list and retry this view.";
                    if (!SetMailListStatusText(detail, _ => current())) return false;
                    if (!RunMailListNotification(() => MailLoading.TrySetErrorOwned(detail, current, RetainFailure)).IsConfirmed)
                        return false;
                    if (!AddMailListAuditOwned("TAPAL", "Mailbox transition held",
                            firstFailure!.GetType().Name, current)) return false;
                    RunMailListNotification(() => NotifyMailStateChanged(current));
                    return current();
                }, CancellationToken.None);
            }
            catch (Exception secondary) when (secondary is not OutOfMemoryException)
            {
                RetainFailure(secondary);
                System.Diagnostics.Debug.WriteLine(
                    $"Mailbox transition hold failed after {firstFailure!.GetType().Name}.");
            }
            outcome = continuity.TransitionId == mailListTransitionGeneration
                ? MailListTransitionOutcome.Held : MailListTransitionOutcome.Superseded;
            return (outcome, null, cancellationToken, pagePresentation);
        }
        finally
        {
            if (!completionManagedByCaller)
            {
                try
                {
                    await PublishMailListTransitionCompletionAsync(
                        continuity.TransitionId, outcome == MailListTransitionOutcome.Published);
                }
                catch (Exception secondary) when (firstFailure is not null &&
                    secondary is not OutOfMemoryException)
                {
                    RetainFailure(secondary);
                    System.Diagnostics.Debug.WriteLine(
                        $"Mailbox transition completion failed after {firstFailure.GetType().Name}.");
                }
            }
        }
    }

    private void NotifyMailListTransitionCompletedOwned(
        MailListTransitionCompletedEventArgs args, Func<bool> owns)
    {
        var handlers = MailListTransitionCompleted?.GetInvocationList();
        if (handlers is null) return;
        Exception? firstFailure = null;
        foreach (var handler in handlers)
        {
            if (!owns()) break;
            try { RunMailListNotification(() => ((EventHandler<MailListTransitionCompletedEventArgs>)handler)(this, args)); }
            catch (Exception error) { firstFailure ??= error; }
        }
        if (firstFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
    }

    private async Task PublishMailListTransitionCompletionAsync(
        long transitionId, bool published, bool restoreCurrentViewport = false)
    {
        _ = await PublishMailContentRefreshProjectionAsync(() =>
        {
            using var commandPublicationInvocation = new BackgroundOwnedInvocationScope(this);
            bool Owns() => !disposed && transitionId == mailListTransitionGeneration;
            if (!Owns()) return false;
            var current = CaptureMailProjectionContinuation(Owns);
            NotifyMailListTransitionCompletedOwned(new MailListTransitionCompletedEventArgs(
                transitionId, published, restoreCurrentViewport: restoreCurrentViewport), current);
            return current();
        }, CancellationToken.None);
    }

    private async Task FinishHeldReturnScopeAsync(
        long transitionId, MailContentListReceipt? publishedReceipt,
        bool restoreCurrentViewport = false, Func<bool>? ownsPresentation = null,
        LoadingStateViewModel.TransitionWitness? expectedLoading = null)
    {
        Exception? firstFailure = null;
        void RetainFailure(Exception error) => firstFailure ??= error;
        void ThrowRetainedFailure()
        {
            if (firstFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
        }
        _ = await PublishMailContentRefreshProjectionAsync(() =>
        {
            bool Owns() => !disposed && transitionId == mailListTransitionGeneration;
            if (!Owns()) return false;
            // Retire only the old mask. Its boolean interaction notification
            // belongs to this mask even when a newer reader remains held;
            // row/detail/layout/status publication still needs the old reader.
            var retiredMask = allMailReturnMaskTransitionId == transitionId;
            if (retiredMask)
            {
                isAllMailReturnPending = false;
                allMailReturnMaskTransitionId = 0;
                allMailReturnLoadToken = default;
            }
            if (retiredMask)
            {
                try { RunMailListNotification(() => OnPropertyChanged(nameof(IsMailListInteractionEnabled))); }
                catch (Exception error) { RetainFailure(error); }
                if (!Owns() || isAllMailReturnPending ||
                    allMailReturnMaskTransitionId != 0)
                {
                    ThrowRetainedFailure();
                    return false;
                }
            }
            if (ownsPresentation?.Invoke() != true)
            {
                ThrowRetainedFailure();
                return false;
            }
            var current = CaptureMailProjectionContinuation(() =>
                Owns() && ownsPresentation?.Invoke() == true);
            var retainedLoading = expectedLoading;
            bool CurrentStatus() => current() &&
                (retainedLoading is not { } status || MailLoading.OwnsTransitionWitness(status));
            var errorStored = true;
            if (publishedReceipt is null && MailLoading.IsLoading)
            {
                const string detail = "Return incomplete. Refresh this mailbox or retry Return to previous view.";
                try
                {
                    if (retainedLoading is { } originalLoading)
                    {
                        LoadingStateViewModel.TransitionWitness? admittedError = null;
                        var error = RunMailListNotification(() => MailLoading.TrySetErrorAfterFailureOwned(detail, current,
                            originalLoading, out admittedError, RetainFailure));
                        if (admittedError is { } actualError) retainedLoading = actualError;
                        errorStored = error.IsConfirmed && CurrentStatus();
                    }
                    else
                        errorStored = RunMailListNotification(() => MailLoading.TrySetErrorOwned(detail, current, RetainFailure)).IsConfirmed &&
                            current();
                    if (firstFailure is null && errorStored)
                        errorStored = SetMailListStatusText(detail, _ => CurrentStatus());
                }
                catch (Exception error) { RetainFailure(error); errorStored = false; }
            }
            // Even a failed mask observer must allow only this original
            // presentation's Error storage before the first fault propagates.
            ThrowRetainedFailure();
            if (!errorStored || !CurrentStatus()) return false;
            bool Verified() => CurrentStatus() && publishedReceipt is not null &&
                ReferenceEquals(mailContentListReceipt, publishedReceipt) &&
                OwnsMailContentListReceipt(publishedReceipt) &&
                !mailContentPresentationLeaseGate.IsHeld && MailLoading.IsReady;
            if (retiredMask)
            {
                RunMailListNotification(() => NotifyResponsiveMailboxLayoutChanged(CurrentStatus));
                if (!CurrentStatus()) return false;
            }
            NotifyMailListTransitionCompletedOwned(new MailListTransitionCompletedEventArgs(
                transitionId, Verified(),
                restoreCurrentViewport: restoreCurrentViewport && Verified()), CurrentStatus);
            return CurrentStatus();
        }, CancellationToken.None);
    }

    private void ClearReturnMaskAfterOtherPublishedLoad(CancellationToken publishedToken)
    {
        if (!isAllMailReturnPending || publishedToken == allMailReturnLoadToken) return;
        var page = mailContentListReceipt;
        bool Owns() => !disposed && !publishedToken.IsCancellationRequested &&
            page is not null && ReferenceEquals(mailContentListReceipt, page) &&
            OwnsMailContentListReceipt(page) && !mailContentPresentationLeaseGate.IsHeld;
        if (!Owns()) return;
        var current = CaptureMailProjectionContinuation(Owns);
        // The newer page owns its release; an old Return cannot reveal an
        // independently selected reader while the notification is running.
        isAllMailReturnPending = false;
        allMailReturnMaskTransitionId = 0;
        allMailReturnLoadToken = default;
        RunMailListNotification(() => OnPropertyChanged(nameof(IsMailListInteractionEnabled)));
        if (current()) RunMailListNotification(() => NotifyResponsiveMailboxLayoutChanged(current));
    }

    // A failed Return must never resurrect old row/detail objects: a reader
    // may have retired their resources before the failure was observed.
    // Retain only the prior query controls and identities, then re-read a
    // fresh complete All Mail prefix under a new actor-owned content flight.
    private sealed record AllMailPresentationSnapshot(
        FolderNodeViewModel Folder,
        string SearchText,
        string Subject,
        string From,
        string To,
        string After,
        string Before,
        SearchFolderFilterViewModel? AdvancedFolder,
        SearchLabelFilterViewModel? AdvancedLabel,
        SavedSearchViewModel? SavedSearch,
        MailSearchReadState ReadState,
        bool FlaggedOnly,
        bool DraftsOnly,
        bool VipContactsOnly,
        MailSearchImportance Importance,
        bool HasAttachments,
        bool HasOpenReminder,
        bool CleanupCandidate,
        bool ImportedOnly,
        MailboxSourceFilterKind SourceFilter,
        MailboxSourceItemViewModel? Source,
        string? SelectedMessageAccountId,
        string? SelectedMessageId,
        int RawDepth,
        IReadOnlySet<(string AccountId, string MessageId)> BulkSelectedIds)
    {
        internal SavedSearchAccountScope? AccountScope { get; init; }
        internal BulkSelectionRowWitness[]? BulkSelectedRowWitnesses { get; init; }
        internal long BulkSelectionRevision { get; init; }
        internal IReadOnlyList<AccountSpecialFolderPolicySnapshot>? PriorEnteredCohort { get; init; }
    }

    private AllMailPresentationSnapshot CaptureAllMailPresentation() => new(
        SelectedFolder!, SearchText, AdvancedSearchSubject, AdvancedSearchFrom, AdvancedSearchTo,
        AdvancedSearchAfter, AdvancedSearchBefore, SelectedAdvancedSearchFolder,
        SelectedAdvancedSearchLabel, SelectedSavedSearch, advancedSearchReadState,
        AdvancedSearchFlaggedOnly, AdvancedSearchDraftsOnly, AdvancedSearchVipContactsOnly, advancedSearchImportance, AdvancedSearchHasAttachments,
        AdvancedSearchHasOpenReminder, AdvancedSearchCleanupCandidate,
        AdvancedSearchImportedOnly, activeMailboxSourceFilter, SelectedMailboxSource,
        mailWorkspaceSession.SelectedIdentity?.AccountId,
        mailWorkspaceSession.SelectedIdentity?.MessageId,
        Math.Max(PageSize, messageQueryOffset),
        Messages.Where(row => row.IsSelected)
            .Select(row => (row.AccountId, row.Id)).ToHashSet())
        {
            AccountScope = activeSavedSearchAccountScope,
            BulkSelectedRowWitnesses = CaptureBulkSelectionRowWitnesses(),
            BulkSelectionRevision = Interlocked.Read(ref bulkSelectionIntentRevision),
            PriorEnteredCohort = mailContentListReceipt?.EnteredSpecialFolderCohort?.ToArray()
        };

    private async Task<(MailContentListReceipt? Receipt, Func<bool>? PresentationCurrent)>
        RestoreHeldAllMailPresentationAsync(
        AllMailPresentationSnapshot snapshot, MailListContinuity continuity,
        FolderNodeViewModel candidateFolder, long candidateFolderIntent,
        CancellationToken candidateToken, Func<bool>? candidatePresentation,
        Action<Func<bool>> onRestoredPresentation)
    {
        Func<bool>? restoredPresentation = null;
        Exception? firstFailure = null;
        void RetainFailure(Exception error) => firstFailure ??= error;
        var restoredScope = await PublishMailContentRefreshProjectionAsync(() =>
        {
            if (candidatePresentation?.Invoke() != true ||
                disposed || continuity.TransitionId != mailListTransitionGeneration ||
                continuity.Source is not { } source ||
                !IsMailListTransitionAccountCurrent(source) ||
                candidateToken.IsCancellationRequested ||
                candidateFolderIntent != selectedFolderSelectionIntentRevision ||
                !ReferenceEquals(candidateFolder, selectedFolder)) return false;
            var restoredFolder = Folders.FirstOrDefault(item =>
                string.Equals(item.Id, snapshot.Folder.Id, StringComparison.Ordinal) &&
                string.Equals(item.AccountId, snapshot.Folder.AccountId, StringComparison.Ordinal) &&
                item.Kind == snapshot.Folder.Kind &&
                item.IsUnified == snapshot.Folder.IsUnified);
            var restoredAdvancedFolder = snapshot.AdvancedFolder is null ? null :
                AdvancedSearchFolders.FirstOrDefault(item =>
                    string.Equals(item.FolderId, snapshot.AdvancedFolder.FolderId, StringComparison.Ordinal) &&
                    string.Equals(item.AccountId, snapshot.AdvancedFolder.AccountId, StringComparison.Ordinal) &&
                    item.IsAllFolders == snapshot.AdvancedFolder.IsAllFolders);
            var restoredAdvancedLabel = snapshot.AdvancedLabel is null ? null :
                AdvancedSearchLabels.FirstOrDefault(item =>
                    string.Equals(item.Id, snapshot.AdvancedLabel.Id, StringComparison.Ordinal) &&
                    string.Equals(item.AccountId, snapshot.AdvancedLabel.AccountId, StringComparison.Ordinal));
            var restoredSavedSearch = snapshot.SavedSearch is null ? null :
                SavedSearches.FirstOrDefault(item =>
                    string.Equals(item.Id, snapshot.SavedSearch.Id, StringComparison.Ordinal));
            var restoredSource = snapshot.Source is null ? null :
                MailboxSources.FirstOrDefault(item =>
                    string.Equals(item.FolderId, snapshot.Source.FolderId, StringComparison.Ordinal) &&
                    string.Equals(item.SavedSearchId, snapshot.Source.SavedSearchId, StringComparison.Ordinal) &&
                    string.Equals(item.LabelId, snapshot.Source.LabelId, StringComparison.Ordinal) &&
                    item.FilterKind == snapshot.Source.FilterKind);
            if (restoredFolder is null ||
                snapshot.AdvancedFolder is not null && restoredAdvancedFolder is null ||
                snapshot.AdvancedLabel is not null && restoredAdvancedLabel is null ||
                snapshot.SavedSearch is not null && restoredSavedSearch is null ||
                snapshot.Source is not null && restoredSource is null)
                return false;
            var priorReader = CaptureMailReaderAdmissionWitness();
            var detailIntent = selectedMessageDetailSetterRevision;
            var detailStorage = selectedMessageDetailStorageRevision;
            var folderIntent = selectedFolderSelectionIntentRevision;
            var sourceIntent = selectedMailboxSourceSetterRevision;
            var searchIntent = mailSearchFieldIntentRevision;
            var filterIntent = activeMailboxSourceFilterIntentRevision;
            var viewGeneration = mailWorkspaceSession.ViewGeneration;
            var owner = RunMailListNotification(() => ReserveMailContentHoldBeforeContextNotification(
                cancelCurrentLoad: false));
            var reader = priorReader with
            {
                Row = null, RowAccountId = null, RowMessageId = null,
                RowLocalIncarnationToken = null, RowSummaryRevision = 0,
                ReaderGeneration = checked(priorReader.ReaderGeneration + 1),
                ContentGeneration = checked(priorReader.ContentGeneration + 1)
            };
            if (owner != reader.ContentGeneration ||
                !OwnsMailListTransitionContentOwner(continuity, owner) ||
                !OwnsMailReaderAdmissionWitness(reader) ||
                detailIntent != selectedMessageDetailSetterRevision ||
                detailStorage != selectedMessageDetailStorageRevision ||
                selectedMessage is not null ||
                !ReferenceEquals(selectedMessageDetail, MessageDetailViewModel.Empty)) return false;
            bool Owns() => OwnsMailListTransitionContentOwner(continuity, owner) &&
                folderIntent == selectedFolderSelectionIntentRevision &&
                sourceIntent == selectedMailboxSourceSetterRevision &&
                searchIntent == mailSearchFieldIntentRevision &&
                filterIntent == activeMailboxSourceFilterIntentRevision &&
                detailIntent == selectedMessageDetailSetterRevision &&
                detailStorage == selectedMessageDetailStorageRevision &&
                ReferenceEquals(selectedMessageDetail, MessageDetailViewModel.Empty) &&
                OwnsMailReaderAdmissionWitness(reader with { ViewGeneration = viewGeneration });
            bool RestoreField<T>(ref T field, T value, string name, bool savedState = false)
            {
                if (!Owns()) return false;
                searchIntent = checked(searchIntent + 1);
                return SetMailSearchField(ref field, value, name, owner,
                    savedSearchState: savedState, continuation: Owns) && Owns();
            }
            if (!Owns()) return false;
            restoredPresentation = Owns;
            onRestoredPresentation(Owns);
            var previousSelectionSuppression = suppressSelectionLoads;
            var previousSourceSuppression = suppressSourceSelection;
            var previousSearchSuppression = suppressInboxSearchDispatch;
            suppressSelectionLoads = true;
            suppressSourceSelection = true;
            suppressInboxSearchDispatch = true;
            try
            {
                if (!RestoreField(ref searchText, snapshot.SearchText,
                        nameof(SearchText)) || !Owns()) return false;
                if (!RestoreField(ref activeSavedSearchAccountScope, snapshot.AccountScope,
                        nameof(ActiveSavedSearchAccountScope)) || !Owns()) return false;
                if (!RestoreField(ref advancedSearchSubject, snapshot.Subject,
                        nameof(AdvancedSearchSubject)) || !Owns()) return false;
                if (!RestoreField(ref advancedSearchFrom, snapshot.From,
                        nameof(AdvancedSearchFrom)) || !Owns()) return false;
                if (!RestoreField(ref advancedSearchTo, snapshot.To,
                        nameof(AdvancedSearchTo)) || !Owns()) return false;
                if (!RestoreField(ref advancedSearchAfter, snapshot.After,
                        nameof(AdvancedSearchAfter)) || !Owns()) return false;
                if (!RestoreField(ref advancedSearchBefore, snapshot.Before,
                        nameof(AdvancedSearchBefore)) || !Owns()) return false;
                if (!RestoreField(ref selectedAdvancedSearchFolder,
                        restoredAdvancedFolder, nameof(SelectedAdvancedSearchFolder)) || !Owns()) return false;
                if (!RestoreField(ref selectedAdvancedSearchLabel,
                        restoredAdvancedLabel, nameof(SelectedAdvancedSearchLabel)) || !Owns()) return false;
                if (!RestoreField(ref selectedSavedSearch, restoredSavedSearch,
                        nameof(SelectedSavedSearch), savedState: true) || !Owns()) return false;
                if (!RestoreField(ref advancedSearchReadState, snapshot.ReadState,
                        nameof(AdvancedSearchReadState)) || !Owns()) return false;
                if (!RestoreField(ref advancedSearchFlaggedOnly, snapshot.FlaggedOnly,
                        nameof(AdvancedSearchFlaggedOnly)) || !Owns()) return false;
                if (!RestoreField(ref advancedSearchImportance, snapshot.Importance,
                        nameof(AdvancedSearchImportance)) || !Owns()) return false;
                if (!RestoreField(ref advancedSearchVipContactsOnly, snapshot.VipContactsOnly,
                        nameof(AdvancedSearchVipContactsOnly)) || !Owns()) return false;
                if (!RestoreField(ref advancedSearchDraftsOnly, snapshot.DraftsOnly,
                        nameof(AdvancedSearchDraftsOnly)) || !Owns()) return false;
                if (!RestoreField(ref advancedSearchHasAttachments, snapshot.HasAttachments,
                        nameof(AdvancedSearchHasAttachments)) || !Owns()) return false;
                if (!RestoreField(ref advancedSearchHasOpenReminder, snapshot.HasOpenReminder,
                        nameof(AdvancedSearchHasOpenReminder)) || !Owns()) return false;
                if (!RestoreField(ref advancedSearchCleanupCandidate, snapshot.CleanupCandidate,
                        nameof(AdvancedSearchCleanupCandidate)) || !Owns()) return false;
                if (!RestoreField(ref advancedSearchImportedOnly, snapshot.ImportedOnly,
                        nameof(AdvancedSearchImportedOnly)) || !Owns()) return false;
                filterIntent = checked(filterIntent + 1);
                RunMailListNotification(() => SetActiveMailboxSourceFilter(snapshot.SourceFilter, owner, Owns));
                if (!Owns()) return false;
                sourceIntent = checked(sourceIntent + 1);
                RunMailListNotification(() => SetSelectedMailboxSourceFromSourceProjection(restoredSource, owner, Owns));
                if (!Owns()) return false;
                folderIntent = checked(folderIntent + 1);
                RunMailListNotification(() => SetSelectedFolderFromSourceProjection(restoredFolder, owner, Owns));
                if (!Owns()) return false;
                viewGeneration = checked(viewGeneration + 1);
                if (mailWorkspaceSession.AdvanceViewGeneration() != viewGeneration || !Owns()) return false;
                NotifyInboxModeChanged(continuation: Owns);
                if (!Owns()) return false;
                continuity = continuity with
                {
                    Controls = continuity.Controls! with
                    {
                        SearchIntent = searchIntent, SourceIntent = sourceIntent,
                        FilterIntent = filterIntent, FolderIntent = folderIntent,
                        ViewGeneration = viewGeneration
                    }
                };
                var capturedRestoredQuery = CaptureOwnedMailListTransitionQuery(continuity);
                if (capturedRestoredQuery is null) return false;
                continuity = capturedRestoredQuery;
                restoredPresentation = CaptureMailProjectionContinuation(Owns);
                return restoredPresentation();
            }
            catch (Exception error) { RetainFailure(error); throw; }
            finally
            {
                suppressInboxSearchDispatch = previousSearchSuppression;
                suppressSourceSelection = previousSourceSuppression;
                suppressSelectionLoads = previousSelectionSuppression;
                try { ObserveMailContentSuppressionExit(); }
                catch (Exception error) { RetainFailure(error); }
                if (firstFailure is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
            }
        }, CancellationToken.None);
        if (!restoredScope) return (null, restoredPresentation);
        var retry = continuity with
        {
            SelectedAccountId = snapshot.SelectedMessageAccountId,
            SelectedMessageId = snapshot.SelectedMessageId,
            MinimumRawDepth = snapshot.RawDepth,
            BulkSelectedIds = snapshot.BulkSelectedIds,
            BulkSelectedRowWitnesses = snapshot.BulkSelectedRowWitnesses,
            BulkSelectionRevision = snapshot.BulkSelectionRevision,
            PriorEnteredCohort = snapshot.PriorEnteredCohort
        };
        var outcome = await LoadMailListTransitionAsync(
            retry, completionManagedByCaller: true,
            beforeTransitionAdmission: restoredPresentation);
        if (outcome.PresentationCurrent is { } ownedOutcome)
            onRestoredPresentation(ownedOutcome);
        if (outcome.Outcome != MailListTransitionOutcome.Published)
            return (null, outcome.PresentationCurrent);
        var receipt = outcome.Receipt;
        var published = await PublishMailContentRefreshProjectionAsync(() =>
        {
            if (outcome.PresentationCurrent?.Invoke() != true ||
                receipt is null || !ReferenceEquals(mailContentListReceipt, receipt) ||
                !OwnsMailContentListReceipt(receipt) ||
                mailContentPresentationLeaseGate.IsHeld) return false;
            return SetMailListStatusText(
                "Return incomplete. All Mail remains visible; retry Return to previous view.",
                _ => outcome.PresentationCurrent?.Invoke() == true) && outcome.PresentationCurrent?.Invoke() == true;
        }, CancellationToken.None);
        return (published ? receipt : null, outcome.PresentationCurrent);
    }

    private sealed record AllMailReturnState(
        string AccountId,
        string FolderId,
        string SearchText,
        string Subject,
        string From,
        string To,
        string After,
        string Before,
        string? AdvancedFolderId,
        bool AdvancedAllFolders,
        string? AdvancedLabelId,
        string? SavedSearchId,
        MailSearchReadState ReadState,
        bool FlaggedOnly,
        bool DraftsOnly,
        bool VipContactsOnly,
        MailSearchImportance Importance,
        bool HasAttachments,
        bool HasOpenReminder,
        bool CleanupCandidate,
        bool ImportedOnly,
        MailboxSourceFilterKind SourceFilter,
        string? SourceFolderId,
        string? SourceSavedSearchId,
        string? SourceLabelId,
        string? SelectedMessageAccountId,
        string? SelectedMessageId,
        int RawDepth)
    {
        internal SavedSearchAccountScope? AccountScope { get; init; }
    }

    private string? InboxModeAccountId => SelectedAccount?.IsUnified == true ? null : SelectedAccount?.Id;

    public InboxPresentationMode CurrentInboxMode =>
        SelectedFolder?.Kind == WellKnownFolder.Inbox && SelectedAccount is not null
            ? InboxModePreferenceService.ModeFor(inboxModePreferences, InboxModeAccountId)
            : InboxPresentationMode.Classic;

    public InboxGroupingDimension CurrentGroupedMailboxDimension =>
        CurrentInboxMode == InboxPresentationMode.Grouped
            ? groupedMailboxDimension
            : InboxGroupingDimension.Sender;

    public InboxGroupingDimension SelectedGroupedMailboxDimension => groupedMailboxDimension;
    public bool IsGroupedBySenderDimension => groupedMailboxDimension == InboxGroupingDimension.Sender;
    public bool IsGroupedByCategoryDimension => groupedMailboxDimension == InboxGroupingDimension.Category;
    public bool IsGroupedByObservedListIdDimension => groupedMailboxDimension == InboxGroupingDimension.MailingList;

    public string GroupedDimensionExplanation => groupedMailboxDimension switch
    {
        InboxGroupingDimension.Category =>
            "Grouping loaded-prefix messages by last locally observed Gmail category (Personal, Social, Promotions, Updates, Forums) first; unverified, Conflict, historical, and non-Gmail messages stay under Unknown.",
        InboxGroupingDimension.MailingList =>
            "Grouping loaded-prefix messages by verified MIME List-ID header first; messages without verified headers group under Unknown. Gmail row notes and label chips remain unpromoted.",
        _ => "Grouping messages by sender across the loaded mailbox prefix."
    };

    public bool IsInboxModeAvailable =>
        SelectedAccount is not null && SelectedFolder?.Kind == WellKnownFolder.Inbox;

    public bool IsClassicInboxMode => CurrentInboxMode == InboxPresentationMode.Classic;
    public bool IsFocusInboxMode => CurrentInboxMode == InboxPresentationMode.Focus;
    public bool IsGroupedInboxMode => CurrentInboxMode == InboxPresentationMode.Grouped;
    public bool IsFullInboxEscapeVisible => IsInboxModeAvailable;
    public bool IsShowInboxEscapeNeeded =>
        IsFullInboxEscapeVisible &&
        (!IsClassicInboxMode || HasActiveSearch || IsAllMailScopeSelected);
    public bool IsInboxModeResetVisible => inboxModesRecovered && IsInboxModeAvailable;
    public bool CanOpenAllMailScope => SelectedAccount is { } account &&
        Folders.Any(folder => folder.IsAllMailAggregate &&
            string.Equals(folder.AccountId, account.IsUnified ? "unified" : account.Id,
                StringComparison.Ordinal));
    public bool IsAllMailScopeSelected => SelectedFolder?.IsAllMailAggregate == true;
    public bool IsMailListInteractionEnabled =>
        !isAllMailReturnPending && HasVerifiedMailContentPresentation;
    public bool CanRestorePreviousMailView => IsAllMailScopeSelected && allMailReturnState is { } saved &&
        string.Equals(saved.AccountId, SelectedAccount?.Id, StringComparison.Ordinal);
    public string AllMailScopePolicy =>
        "Locally stored messages across this scope, with Junk and Trash included only where that account's choices allow them. Sent and Drafts visibility controls folder navigation only. Direct folder views and searches keep their selected scope; opening All Mail does not fetch remote content. Provider duplicates may appear.";

    public string InboxModeExplanation => CurrentInboxMode switch
    {
        InboxPresentationMode.Focus =>
            "Flagged messages first, then locally observed VIP contacts, then unread, then the rest. Every matching message stays visible; conversation threading applies in Classic.",
        InboxPresentationMode.Grouped => groupedMailboxDimension switch
        {
            InboxGroupingDimension.Category =>
                "Messages group across the loaded prefix by last locally observed Gmail category first; unverified, Conflict, historical, and non-Gmail messages group under Unknown, and conversation threading applies in Classic.",
            InboxGroupingDimension.MailingList =>
                "Messages group across the loaded prefix by verified MIME List-ID header first; messages without a verified List-ID group under Unknown. Gmail row notes or label chips are never promoted into groups, and conversation threading applies in Classic.",
            _ =>
                "Messages cluster by sender. A Gmail category note appears only for the latest locally admitted observation; no note means unverified. Every matching message stays visible; conversation threading applies in Classic."
        },
        _ => "All matching messages in date order. Conversation threading is a separate setting."
    };

    private async Task LoadInboxModePreferencesAsync(
        CancellationToken cancellationToken, StartupOwnedAttempt attempt)
    {
        long read = 0;
        long observedRevision = 0;
        long originalLoad = 0;
        MailListControlWitness? controls = null;
        MailListSelectionWitness? source = null;
        MailListContinuity? earlyMail = null;
        MailListContinuity? earlyReload = null;
        long owner = 0;
        bool OwnsAttempt() => !disposed && !Volatile.Read(ref startupShutdownRequested) &&
            !Volatile.Read(ref backgroundOwnedWorkClosed) && !cancellationToken.IsCancellationRequested &&
            OwnsStartupPresentationAttempt(attempt) && !startupInteractiveReady;
        // No UI-affine source/control read occurs before this actual actor turn.
        // This continuation is only the genuine startup lifetime, not a new actor.
        var captured = await PublishStartupMailProjectionAsync(attempt, startupOwns =>
        {
            if (!startupOwns() || !OwnsAttempt() ||
                statusPresentationActor is { IsCurrentActor: false }) return false;
            read = checked(Interlocked.Read(ref inboxModePreferenceReadRevision) + 1);
            Interlocked.Exchange(ref inboxModePreferenceReadRevision, read);
            observedRevision = inboxModePreferenceService.CommitRevision;
            controls = CaptureMailListControlWitness();
            source = new MailListSelectionWitness(mailListTransitionGeneration,
                selectedAccount, selectedFolder, selectedAccountSelectionIntentRevision,
                selectedFolderSelectionIntentRevision, controls);
            originalLoad = mailWorkspaceSession.LoadGeneration;
            earlyMail = initialized && IsInboxSection &&
                (mailContentListReceipt is not null || originalLoad != 0)
                ? CaptureMailListContinuity() with { ExpectedRefresh = CaptureMailRefreshIntent() } : null;
            return startupOwns() && OwnsAttempt() && OwnsMailListTransitionSource(source);
        }, originalContinuation: OwnsAttempt, preserveCallbackFailure: true);
        // The read itself is harmless off actor. Its authority stays the exact
        // original attempt/reservation; all source checks run on publication.
        if (!captured || !OwnsAttempt() || read == 0 || source is null || controls is null ||
            read != Interlocked.Read(ref inboxModePreferenceReadRevision))
            throw new StartupAdmissionHeldException(
                "Inbox mode settings need a current startup mailbox owner. Retry startup.");
        bool OwnsRead() => OwnsAttempt() &&
            read == Interlocked.Read(ref inboxModePreferenceReadRevision) &&
            originalLoad == mailWorkspaceSession.LoadGeneration &&
            source is not null && OwnsMailListTransitionSource(source) &&
            (owner == 0 || mailContentPresentationLeaseGate.IsOwner(owner));
        var (preferences, recovered) = await inboxModePreferenceService.LoadWithStatusAsync(cancellationToken);
        var applied = await PublishStartupMailProjectionAsync(attempt, startupOwns =>
        {
            try
            {
                if (!startupOwns() || !OwnsRead()) return false;
                // Normal startup performs this read before enabling selection loads.
                // If a prior partial startup already admitted a page, hold it BEFORE
                // changing its effective mode; never silently relabel old rows.
                var hadEarlyPage = mailContentListReceipt is not null || originalLoad != 0;
                if (earlyMail is not null)
                {
                    if (earlyMail.ExpectedRefresh is null) return false;
                    earlyReload = BeginMailListTransition(MailListTransitionKind.Mode, earlyMail, source);
                    if (earlyReload is null) return false;
                    source = earlyReload.Source!;
                    controls = earlyReload.Controls!;
                }
                if (hadEarlyPage)
                {
                    owner = RunMailListNotification(() =>
                        ReserveMailContentHoldBeforeContextNotification(cancelCurrentLoad: false));
                    if (!OwnsRead()) return false;
                }
                if (!inboxModePreferenceService.TryApplyLoaded(observedRevision,
                        preferences, recovered, ref inboxModePreferences, ref inboxModesRecovered,
                        ref appliedInboxModeCommitRevision, rejectPendingIntents: true)) return false;
                // This is the received read snapshot at the exact unchanged commit
                // revision, not a new committed write or a reread of user B's input.
                controls = controls! with { ModeCommitRevision = observedRevision };
                source = new MailListSelectionWitness(source!.TransitionId, source.Account, source.Folder,
                    source.AccountIntentRevision, source.FolderIntentRevision, controls);
                if (!OwnsRead()) return false;
                if (hadEarlyPage)
                {
                    controls = controls! with { ViewGeneration = checked(controls.ViewGeneration + 1) };
                    source = new MailListSelectionWitness(source!.TransitionId, source.Account, source.Folder,
                        source.AccountIntentRevision, source.FolderIntentRevision, controls);
                    if (mailWorkspaceSession.AdvanceViewGeneration() != controls.ViewGeneration || !OwnsRead())
                        return false;
                }
                if (earlyReload is not null)
                {
                    var frozen = earlyReload.ExpectedRefresh!;
                    earlyReload = earlyReload with
                    {
                        Controls = controls,
                        ExpectedRefresh = frozen with
                        {
                            Scope = frozen.Scope with
                            {
                                InboxMode = CurrentInboxMode,
                                GroupedDimension = CurrentGroupedMailboxDimension
                            },
                            ViewGeneration = controls.ViewGeneration
                        }
                    };
                }
                NotifyInboxModeChanged(continuation: OwnsRead);
                if (!OwnsRead()) return false;
                if (recovered)
                {
                    if (!SetMailListStatusText(
                            "Inbox mode settings unavailable; Classic is shown until the local settings are repaired.",
                            _ => OwnsRead())) return false;
                    if (!AddMailListAuditOwned("TAPAL", "Inbox modes held", "Local state unavailable", OwnsRead))
                        return false;
                }
                return OwnsRead();
            }
            finally
            {
                ObserveObservedMailingListsContextAfterOriginalOwner();
            }
        }, originalContinuation: OwnsRead, preserveCallbackFailure: true);
        if (!applied) throw new StartupAdmissionHeldException(
            "Inbox mode settings changed while startup was reading them. Retry startup with the current mailbox selection.");
        if (earlyReload is not null)
        {
            var page = await LoadMailListTransitionAsync(earlyReload);
            if (page.Outcome != MailListTransitionOutcome.Published)
                throw new StartupAdmissionHeldException(
                    "The restored Inbox mode needs a verified mailbox page. Retry startup with the current selection.");
        }
    }

    private void NotifyInboxModeChanged(
        SelectedAccountFlight? flight = null, Func<bool>? continuation = null)
    {
        bool Owns() => MayContinueSelectedAccountFlight(flight) &&
            continuation?.Invoke() != false;
        if (!Owns()) return;
        RunMailListNotification(() => OnPropertyChanged(nameof(CurrentInboxMode)));
        if (!Owns()) return;
        RunMailListNotification(() => OnPropertyChanged(nameof(IsInboxModeAvailable)));
        if (!Owns()) return;
        RunMailListNotification(() => OnPropertyChanged(nameof(IsClassicInboxMode)));
        if (!Owns()) return;
        RunMailListNotification(() => OnPropertyChanged(nameof(IsFocusInboxMode)));
        if (!Owns()) return;
        RunMailListNotification(() => OnPropertyChanged(nameof(IsGroupedInboxMode)));
        if (!Owns()) return;
        RunMailListNotification(() => OnPropertyChanged(nameof(CurrentGroupedMailboxDimension)));
        if (!Owns()) return;
        RunMailListNotification(() => OnPropertyChanged(nameof(SelectedGroupedMailboxDimension)));
        if (!Owns()) return;
        RunMailListNotification(() => OnPropertyChanged(nameof(IsGroupedBySenderDimension)));
        if (!Owns()) return;
        RunMailListNotification(() => OnPropertyChanged(nameof(IsGroupedByCategoryDimension)));
        if (!Owns()) return;
        RunMailListNotification(() => OnPropertyChanged(nameof(IsGroupedByObservedListIdDimension)));
        if (!Owns()) return;
        RunMailListNotification(() => OnPropertyChanged(nameof(GroupedDimensionExplanation)));
        if (!Owns()) return;
        RunMailListNotification(() => OnPropertyChanged(nameof(IsFullInboxEscapeVisible)));
        if (!Owns()) return;
        RunMailListNotification(() => OnPropertyChanged(nameof(IsShowInboxEscapeNeeded)));
        if (!Owns()) return;
        RunMailListNotification(() => OnPropertyChanged(nameof(IsInboxModeResetVisible)));
        if (!Owns()) return;
        RunMailListNotification(() => OnPropertyChanged(nameof(InboxModeExplanation)));
        if (!Owns()) return;
        RunMailListNotification(() => OnPropertyChanged(nameof(ConversationGroupingStatus)));
        if (!Owns()) return;
        RunMailListNotification(() => OnPropertyChanged(nameof(MessagePagingSummary)));
        if (!Owns()) return;
        RunMailListNotification(() => OnPropertyChanged(nameof(CanOpenAllMailScope)));
        if (!Owns()) return;
        RunMailListNotification(() => OnPropertyChanged(nameof(IsAllMailScopeSelected)));
        if (!Owns()) return;
        RunMailListNotification(() => OnPropertyChanged(nameof(CanRestorePreviousMailView)));
        if (!Owns()) return;
        RunMailListNotification(() => OnPropertyChanged(nameof(AllMailScopePolicy)));
        if (!Owns()) return;
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private Task SetInboxModeAsync(string? requestedMode) =>
        StartInboxModeCommand(InboxModeCommandKind.Mode, requestedMode);

    [RelayCommand]
    private async Task SetGroupedMailboxDimensionAsync(string? dimensionName)
    {
        if (mailListSynchronousNotificationDepth != 0)
        {
            await ObserveInboxModeRefusal();
            return;
        }
        if (disposed || Volatile.Read(ref startupShutdownRequested) ||
            Volatile.Read(ref backgroundOwnedWorkClosed) ||
            (statusPresentationActor is null && !initialized) ||
            statusPresentationActor is { IsCurrentActor: false })
        {
            return;
        }
        if (!Enum.TryParse<InboxGroupingDimension>(dimensionName, ignoreCase: false, out var nextDimension) ||
            !Enum.IsDefined(nextDimension))
        {
            return;
        }
        if (groupedMailboxDimension == nextDimension)
        {
            return;
        }
        groupedMailboxDimension = nextDimension;
        NotifyInboxModeChanged();
        if (!initialized || !IsGroupedInboxMode || SelectedAccount is null || SelectedFolder is null)
        {
            return;
        }
        var continuity = BeginMailListTransition(MailListTransitionKind.Mode, CaptureMailListContinuity());
        if (continuity is null || continuity.ExpectedRefresh is null)
        {
            return;
        }
        continuity = AdvanceExpectedMailListControl(continuity, MailListOwnedControl.View);
        if (mailWorkspaceSession.AdvanceViewGeneration() != continuity.Controls!.ViewGeneration)
        {
            NotifyAbortedMailListTransition(continuity.TransitionId);
            return;
        }
        continuity = continuity with
        {
            ExpectedRefresh = continuity.ExpectedRefresh with
            {
                Scope = continuity.ExpectedRefresh.Scope with { GroupedDimension = nextDimension },
                ViewGeneration = continuity.Controls.ViewGeneration
            }
        };
        _ = await LoadMailListTransitionAsync(continuity);
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private Task ShowFullInboxAsync() => StartInboxModeCommand(InboxModeCommandKind.FullInbox);

    private async Task ApplyFullInboxScopeAndLoadAsync(MailListContinuity continuity)
    {
        // A full-Inbox recovery route clears filtering under one exact hold.
        // The persisted mode is already acknowledged; only its current actor
        // may project the matching list scope and request the new page.
        var scopeApplied = await PublishMailContentRefreshProjectionAsync(() =>
        {
            using var commandPublicationInvocation = new BackgroundOwnedInvocationScope(this);
            if (!IsMailListTransitionSourceCurrent(continuity)) return false;
            var inbox = Folders.FirstOrDefault(folder => folder.Kind == WellKnownFolder.Inbox);
            if (inbox is null) return false;
            var owner = ReserveMailListTransitionContentOwner(continuity);
            if (owner is null) return false;
            bool Owns() => OwnsMailListCommandControls(continuity, owner.Value);
            var previousSelectionSuppression = suppressSelectionLoads;
            var previousSourceSuppression = suppressSourceSelection;
            var previousSearchSuppression = suppressInboxSearchDispatch;
            suppressSelectionLoads = true;
            suppressSourceSelection = true;
            suppressInboxSearchDispatch = true;
            try
            {
                if (!ClearMailSearchFieldsForContentOwner(owner.Value, Owns,
                        () => continuity = AdvanceExpectedMailListControl(continuity, MailListOwnedControl.Search))) return false;
                if (!Owns()) return false;
                continuity = AdvanceExpectedMailListControl(continuity, MailListOwnedControl.Filter);
                RunMailListNotification(() => SetActiveMailboxSourceFilter(MailboxSourceFilterKind.None, owner.Value, Owns));
                if (!Owns()) return false;
                continuity = AdvanceExpectedMailListControl(continuity, MailListOwnedControl.Source);
                RunMailListNotification(() => SetSelectedMailboxSourceFromSourceProjection(null, owner.Value, Owns));
                if (!Owns()) return false;
                continuity = AdvanceExpectedMailListControl(continuity, MailListOwnedControl.Folder);
                RunMailListNotification(() => SetSelectedFolderFromSourceProjection(inbox, owner.Value, Owns));
                if (!Owns()) return false;
                continuity = AdvanceExpectedMailListControl(continuity, MailListOwnedControl.View);
                if (mailWorkspaceSession.AdvanceViewGeneration() != continuity.Controls!.ViewGeneration || !Owns()) return false;
                var capturedQuery = CaptureOwnedMailListTransitionQuery(continuity);
                if (capturedQuery is null) return false;
                continuity = capturedQuery;
                NotifyInboxModeChanged(continuation: Owns);
                return Owns();
            }
            finally
            {
                suppressInboxSearchDispatch = previousSearchSuppression;
                suppressSourceSelection = previousSourceSuppression;
                suppressSelectionLoads = previousSelectionSuppression;
                ObserveMailContentSuppressionExit();
            }
        }, CancellationToken.None);
        if (!scopeApplied)
        {
            await PublishMailListTransitionCompletionAsync(continuity.TransitionId, false);
            return;
        }
        if (initialized) await LoadMailListTransitionAsync(continuity);
        else await PublishMailListTransitionCompletionAsync(continuity.TransitionId, true);
    }

    [RelayCommand]
    private async Task ShowAllMailAsync()
    {
        if (SelectedAccount is not { } account ||
            Folders.FirstOrDefault(folder => folder.IsAllMailAggregate &&
                string.Equals(folder.AccountId, account.IsUnified ? "unified" : account.Id,
                    StringComparison.Ordinal)) is not { } allMail)
        {
            MailListStatusText = "All Mail is unavailable until this account's local folders are loaded.";
            return;
        }

        var captured = CaptureMailListContinuity();
        var priorReturn = allMailReturnState;
        AllMailReturnState? capturedReturn = null;
        if (priorReturn is null && SelectedFolder is { } folder &&
            (!folder.IsAllMailAggregate || HasActiveSearch))
        {
            capturedReturn = new AllMailReturnState(
                account.Id, folder.Id, SearchText, AdvancedSearchSubject, AdvancedSearchFrom, AdvancedSearchTo,
                AdvancedSearchAfter, AdvancedSearchBefore, SelectedAdvancedSearchFolder?.FolderId,
                SelectedAdvancedSearchFolder?.IsAllFolders == true, SelectedAdvancedSearchLabel?.Id,
                SelectedSavedSearch?.Id, advancedSearchReadState, AdvancedSearchFlaggedOnly, AdvancedSearchDraftsOnly, AdvancedSearchVipContactsOnly, advancedSearchImportance,
                AdvancedSearchHasAttachments, AdvancedSearchHasOpenReminder,
                AdvancedSearchCleanupCandidate, AdvancedSearchImportedOnly,
                activeMailboxSourceFilter, SelectedMailboxSource?.FolderId,
                SelectedMailboxSource?.SavedSearchId, SelectedMailboxSource?.LabelId,
                captured.SelectedAccountId, captured.SelectedMessageId, captured.MinimumRawDepth)
            { AccountScope = activeSavedSearchAccountScope };
        }

        var continuity = BeginMailListTransition(MailListTransitionKind.AllMail, captured);
        if (continuity is null) return;
        if (ReferenceEquals(allMailReturnState, priorReturn) && capturedReturn is not null &&
            IsMailListTransitionSourceCurrent(continuity)) allMailReturnState = capturedReturn;

        var owner = ReserveMailListTransitionContentOwner(continuity);
        if (owner is null)
        {
            await PublishMailListTransitionCompletionAsync(continuity.TransitionId, false);
            return;
        }
        bool Owns() => OwnsMailListCommandControls(continuity, owner.Value);
        var previousSelectionSuppression = suppressSelectionLoads;
        var previousSourceSuppression = suppressSourceSelection;
        var previousSearchSuppression = suppressInboxSearchDispatch;
        suppressSelectionLoads = true;
        suppressSourceSelection = true;
        suppressInboxSearchDispatch = true;
        var scopeApplied = false;
        try
        {
            if (ClearMailSearchFieldsForContentOwner(owner.Value, Owns,
                    () => continuity = AdvanceExpectedMailListControl(continuity, MailListOwnedControl.Search)) && Owns())
            {
                continuity = AdvanceExpectedMailListControl(continuity, MailListOwnedControl.Filter);
                RunMailListNotification(() => SetActiveMailboxSourceFilter(MailboxSourceFilterKind.None, owner.Value, Owns));
                if (Owns())
                {
                    continuity = AdvanceExpectedMailListControl(continuity, MailListOwnedControl.Source);
                    RunMailListNotification(() => SetSelectedMailboxSourceFromSourceProjection(null, owner.Value, Owns));
                    if (Owns())
                    {
                        continuity = AdvanceExpectedMailListControl(continuity, MailListOwnedControl.Folder);
                        RunMailListNotification(() => SetSelectedFolderFromSourceProjection(allMail, owner.Value, Owns));
                        if (Owns())
                        {
                            continuity = AdvanceExpectedMailListControl(continuity, MailListOwnedControl.View);
                            if (mailWorkspaceSession.AdvanceViewGeneration() != continuity.Controls!.ViewGeneration || !Owns()) return;
                            var capturedQuery = CaptureOwnedMailListTransitionQuery(continuity);
                            if (capturedQuery is null) return;
                            continuity = capturedQuery;
                            NotifyInboxModeChanged(continuation: Owns);
                            if (Owns())
                            {
                                AddMailListAudit("User", "All Mail opened",
                                    "All locally stored folders; Junk and Trash included");
                                scopeApplied = Owns();
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            suppressInboxSearchDispatch = previousSearchSuppression;
            suppressSourceSelection = previousSourceSuppression;
            suppressSelectionLoads = previousSelectionSuppression;
            ObserveMailContentSuppressionExit();
        }
        if (!scopeApplied)
        {
            await PublishMailListTransitionCompletionAsync(continuity.TransitionId, false);
            return;
        }
        if (initialized) await LoadMailListTransitionAsync(continuity);
        else await PublishMailListTransitionCompletionAsync(continuity.TransitionId, true);
    }

    [RelayCommand]
    private async Task RestorePreviousMailViewAsync()
    {
        if (allMailReturnState is not { } saved ||
            !string.Equals(saved.AccountId, SelectedAccount?.Id, StringComparison.Ordinal) ||
            Folders.FirstOrDefault(folder => string.Equals(folder.Id, saved.FolderId, StringComparison.Ordinal)) is not { } folder)
        {
            MailListStatusText = "The prior mailbox view is no longer available in this account.";
            return;
        }

        if (SelectedFolder?.IsAllMailAggregate != true)
        {
            MailListStatusText = "Return is available only while All Mail is selected.";
            return;
        }

        var originalReturnReader = CaptureMailReaderAdmissionWitness();
        var returnLoadingWitness = MailLoading.CaptureTransitionWitness();
        var originalReturnDetail = selectedMessageDetail;
        var returnDetailIntent = selectedMessageDetailSetterRevision;
        var returnDetailStorage = selectedMessageDetailStorageRevision;
        var originalReturnFolderIntent = selectedFolderSelectionIntentRevision;
        var originalReturnSourceIntent = selectedMailboxSourceSetterRevision;
        var originalReturnSearchIntent = mailSearchFieldIntentRevision;
        var originalReturnFilterIntent = activeMailboxSourceFilterIntentRevision;
        bool OwnsOriginalReturnControls() =>
            originalReturnFolderIntent == selectedFolderSelectionIntentRevision &&
            originalReturnSourceIntent == selectedMailboxSourceSetterRevision &&
            originalReturnSearchIntent == mailSearchFieldIntentRevision &&
            originalReturnFilterIntent == activeMailboxSourceFilterIntentRevision;
        bool OwnsOriginalReturnReader() => OwnsOriginalReturnControls() &&
            OwnsMailReaderAdmissionWitness(originalReturnReader) &&
            ReferenceEquals(originalReturnDetail, selectedMessageDetail) &&
            returnDetailIntent == selectedMessageDetailSetterRevision &&
            returnDetailStorage == selectedMessageDetailStorageRevision;
        var allMailPresentation = CaptureAllMailPresentation();
        var continuity = BeginMailListTransition(MailListTransitionKind.Return,
            new MailListContinuity(
                saved.SelectedMessageAccountId, saved.SelectedMessageId, saved.RawDepth));
        if (continuity is null) return;
        if (!OwnsOriginalReturnReader())
        {
            NotifyAbortedMailListTransition(continuity.TransitionId);
            return;
        }
        var restoredAdvancedFolder = saved.AdvancedAllFolders
            ? AdvancedSearchFolders.FirstOrDefault(item => item.IsAllFolders)
            : FindSearchFolder(saved.AdvancedFolderId);
        var restoredLabel = FindSearchLabel(saved.AdvancedLabelId);
        var restoredSavedSearch = SavedSearches.FirstOrDefault(item =>
            string.Equals(item.Id, saved.SavedSearchId, StringComparison.Ordinal));
        var needsSource = saved.SourceFolderId is not null || saved.SourceSavedSearchId is not null ||
            saved.SourceLabelId is not null || saved.SourceFilter != MailboxSourceFilterKind.None;
        var restoredSource = needsSource
            ? MailboxSources.FirstOrDefault(item =>
                string.Equals(item.FolderId, saved.SourceFolderId, StringComparison.Ordinal) &&
                string.Equals(item.SavedSearchId, saved.SourceSavedSearchId, StringComparison.Ordinal) &&
                string.Equals(item.LabelId, saved.SourceLabelId, StringComparison.Ordinal) &&
                item.FilterKind == saved.SourceFilter)
            : null;
        if ((saved.AdvancedAllFolders || saved.AdvancedFolderId is not null) && restoredAdvancedFolder is null ||
            saved.AdvancedLabelId is not null && restoredLabel is null ||
            saved.SavedSearchId is not null && restoredSavedSearch is null ||
            needsSource && restoredSource is null)
        {
            var current = CaptureMailProjectionContinuation(() =>
                IsMailListTransitionSourceCurrent(continuity));
            if (SetMailListStatusText("The prior folder, label, or smart source changed; All Mail remains visible until you choose a current view.",
                    _ => current()))
                await PublishMailListTransitionCompletionAsync(
                    continuity.TransitionId, true, restoreCurrentViewport: true);
            return;
        }

        // Reserve before the first interaction/loading/header notification.
        // Every field projection uses this same owner; nested navigation B
        // revokes it and is recovered after the outer suppression exits.
        if (!OwnsOriginalReturnReader()) return;
        var returnOwner = ReserveMailListTransitionContentOwner(continuity);
        var returnReader = originalReturnReader with
        {
            Row = null, RowAccountId = null, RowMessageId = null,
            RowLocalIncarnationToken = null, RowSummaryRevision = 0,
            ReaderGeneration = checked(originalReturnReader.ReaderGeneration + 1),
            ContentGeneration = checked(originalReturnReader.ContentGeneration + 1)
        };
        if (!OwnsOriginalReturnControls() ||
            returnOwner != returnReader.ContentGeneration ||
            !OwnsMailReaderAdmissionWitness(returnReader) ||
            returnDetailIntent != selectedMessageDetailSetterRevision ||
            returnDetailStorage != selectedMessageDetailStorageRevision ||
            !ReferenceEquals(selectedMessageDetail, MessageDetailViewModel.Empty))
        {
            await FinishHeldReturnScopeAsync(continuity.TransitionId, null,
                ownsPresentation: () => OwnsOriginalReturnControls() &&
                    OwnsMailReaderAdmissionWitness(returnReader) &&
                    returnDetailIntent == selectedMessageDetailSetterRevision &&
                    returnDetailStorage == selectedMessageDetailStorageRevision &&
                    ReferenceEquals(selectedMessageDetail, MessageDetailViewModel.Empty),
                expectedLoading: returnLoadingWitness);
            return;
        }
        var returnFolderIntent = originalReturnFolderIntent;
        var returnSourceIntent = originalReturnSourceIntent;
        var returnSearchIntent = originalReturnSearchIntent;
        var returnFilterIntent = originalReturnFilterIntent;
        var returnViewGeneration = originalReturnReader.ViewGeneration;
        bool OwnsReturnSource() => OwnsMailListTransitionContentOwner(
            continuity, returnOwner.Value) &&
            selectedFolderSelectionIntentRevision == returnFolderIntent &&
            selectedMailboxSourceSetterRevision == returnSourceIntent &&
            mailSearchFieldIntentRevision == returnSearchIntent &&
            activeMailboxSourceFilterIntentRevision == returnFilterIntent &&
            returnDetailIntent == selectedMessageDetailSetterRevision &&
            returnDetailStorage == selectedMessageDetailStorageRevision &&
            ReferenceEquals(selectedMessageDetail, MessageDetailViewModel.Empty) &&
            OwnsMailReaderAdmissionWitness(returnReader with
            { ViewGeneration = returnViewGeneration });
        bool OwnsReturn() => OwnsReturnSource() &&
            MailLoading.OwnsTransitionWitness(returnLoadingWitness);
        bool RestoreSearchField<T>(ref T field, T value, string name, bool savedState = false)
        {
            if (!OwnsReturn()) return false;
            returnSearchIntent = checked(returnSearchIntent + 1);
            return SetMailSearchField(ref field, value, name, returnOwner.Value,
                savedSearchState: savedState, continuation: OwnsReturn) && OwnsReturn();
        }
        Exception? returnFailure = null;
        void RetainReturnFailure(Exception error) => returnFailure ??= error;
        var admittedReturn = false;
        try
        {
            var current = CaptureMailProjectionContinuation(OwnsReturn);
            if (current())
            {
                isAllMailReturnPending = true;
                allMailReturnMaskTransitionId = continuity.TransitionId;
                RunMailListNotification(() => OnPropertyChanged(nameof(IsMailListInteractionEnabled)));
                if (current()) RunMailListNotification(() => NotifyResponsiveMailboxLayoutChanged(current));
                if (current())
                {
                    var originalLoading = returnLoadingWitness;
                    var beforeLoadingAdmission = true;
                    var ownsLoadingSource = CaptureMailProjectionContinuation(OwnsReturnSource);
                    bool OwnsLoadingAdmission()
                    {
                        if (!ownsLoadingSource()) return false;
                        if (beforeLoadingAdmission)
                        {
                            beforeLoadingAdmission = false;
                            return MailLoading.OwnsTransitionWitness(originalLoading);
                        }
                        // TrySetLoadingOwned checks owns once before its increment,
                        // then again before any Changing observer. Retain that actual
                        // observed admission only when it is this original successor.
                        var actualLoading = MailLoading.CaptureTransitionWitness();
                        if (!ReferenceEquals(actualLoading.Owner, originalLoading.Owner) ||
                            actualLoading.Intent != unchecked(originalLoading.Intent + 1)) return false;
                        returnLoadingWitness = actualLoading;
                        return OwnsReturn();
                    }
                    admittedReturn = RunMailListNotification(() => MailLoading.TrySetLoadingOwned(
                        "Returning to the previous mailbox view...", OwnsLoadingAdmission,
                        RetainReturnFailure)).IsConfirmed && current();
                }
            }
        }
        catch (Exception error) { RetainReturnFailure(error); }
        if (!admittedReturn)
        {
            try { await FinishHeldReturnScopeAsync(continuity.TransitionId, null,
                ownsPresentation: OwnsReturnSource, expectedLoading: returnLoadingWitness); }
            catch (Exception error) { RetainReturnFailure(error); }
            if (returnFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(returnFailure).Throw();
            return;
        }
        bool ApplyReturnScope()
        {
            var previousSelectionSuppression = suppressSelectionLoads;
            var previousSourceSuppression = suppressSourceSelection;
            var previousSearchSuppression = suppressInboxSearchDispatch;
            suppressSelectionLoads = true;
            suppressSourceSelection = true;
            suppressInboxSearchDispatch = true;
            try
            {
                if (!OwnsReturn()) return false;
                returnFolderIntent = checked(returnFolderIntent + 1);
                RunMailListNotification(() => SetSelectedFolderFromSourceProjection(folder, returnOwner.Value, OwnsReturn));
                if (!OwnsReturn() || !ReferenceEquals(selectedFolder, folder)) return false;
                if (!RestoreSearchField(ref searchText, saved.SearchText,
                        nameof(SearchText)) || !OwnsReturn()) return false;
                if (!RestoreSearchField(ref activeSavedSearchAccountScope, saved.AccountScope,
                        nameof(ActiveSavedSearchAccountScope)) || !OwnsReturn()) return false;
                if (!RestoreSearchField(ref advancedSearchSubject, saved.Subject,
                        nameof(AdvancedSearchSubject)) || !OwnsReturn()) return false;
                if (!RestoreSearchField(ref advancedSearchFrom, saved.From,
                        nameof(AdvancedSearchFrom)) || !OwnsReturn()) return false;
                if (!RestoreSearchField(ref advancedSearchTo, saved.To,
                        nameof(AdvancedSearchTo)) || !OwnsReturn()) return false;
                if (!RestoreSearchField(ref advancedSearchAfter, saved.After,
                        nameof(AdvancedSearchAfter)) || !OwnsReturn()) return false;
                if (!RestoreSearchField(ref advancedSearchBefore, saved.Before,
                        nameof(AdvancedSearchBefore)) || !OwnsReturn()) return false;
                if (!RestoreSearchField(ref selectedAdvancedSearchFolder,
                        restoredAdvancedFolder, nameof(SelectedAdvancedSearchFolder)) || !OwnsReturn()) return false;
                if (!RestoreSearchField(ref selectedAdvancedSearchLabel,
                        restoredLabel, nameof(SelectedAdvancedSearchLabel)) || !OwnsReturn()) return false;
                if (!RestoreSearchField(ref selectedSavedSearch,
                        restoredSavedSearch, nameof(SelectedSavedSearch),
                        savedState: true) || !OwnsReturn()) return false;
                if (!RestoreSearchField(ref advancedSearchReadState, saved.ReadState,
                        nameof(AdvancedSearchReadState)) || !OwnsReturn()) return false;
                if (!RestoreSearchField(ref advancedSearchFlaggedOnly, saved.FlaggedOnly,
                        nameof(AdvancedSearchFlaggedOnly)) || !OwnsReturn()) return false;
                if (!RestoreSearchField(ref advancedSearchImportance, saved.Importance,
                        nameof(AdvancedSearchImportance)) || !OwnsReturn()) return false;
                if (!RestoreSearchField(ref advancedSearchVipContactsOnly, saved.VipContactsOnly,
                        nameof(AdvancedSearchVipContactsOnly)) || !OwnsReturn()) return false;
                if (!RestoreSearchField(ref advancedSearchDraftsOnly, saved.DraftsOnly,
                        nameof(AdvancedSearchDraftsOnly)) || !OwnsReturn()) return false;
                if (!RestoreSearchField(ref advancedSearchHasAttachments, saved.HasAttachments,
                        nameof(AdvancedSearchHasAttachments)) || !OwnsReturn()) return false;
                if (!RestoreSearchField(ref advancedSearchHasOpenReminder, saved.HasOpenReminder,
                        nameof(AdvancedSearchHasOpenReminder)) || !OwnsReturn()) return false;
                if (!RestoreSearchField(ref advancedSearchCleanupCandidate, saved.CleanupCandidate,
                        nameof(AdvancedSearchCleanupCandidate)) || !OwnsReturn()) return false;
                if (!RestoreSearchField(ref advancedSearchImportedOnly, saved.ImportedOnly,
                        nameof(AdvancedSearchImportedOnly)) || !OwnsReturn()) return false;
                returnFilterIntent = checked(returnFilterIntent + 1);
                RunMailListNotification(() => SetActiveMailboxSourceFilter(saved.SourceFilter, returnOwner.Value, OwnsReturn));
                if (!OwnsReturn() || activeMailboxSourceFilter != saved.SourceFilter) return false;
                returnSourceIntent = checked(returnSourceIntent + 1);
                RunMailListNotification(() => SetSelectedMailboxSourceFromSourceProjection(
                    restoredSource, returnOwner.Value, OwnsReturn));
                if (!OwnsReturn() || !ReferenceEquals(selectedMailboxSource, restoredSource)) return false;
                returnViewGeneration = checked(returnViewGeneration + 1);
                if (mailWorkspaceSession.AdvanceViewGeneration() != returnViewGeneration) return false;
                NotifyInboxModeChanged(continuation: OwnsReturn);
                return OwnsReturn();
            }
            catch (Exception error)
            {
                RetainReturnFailure(error);
                throw;
            }
            finally
            {
                suppressInboxSearchDispatch = previousSearchSuppression;
                suppressSourceSelection = previousSourceSuppression;
                suppressSelectionLoads = previousSelectionSuppression;
                try { ObserveMailContentSuppressionExit(); }
                catch (Exception error) { RetainReturnFailure(error); }
                if (returnFailure is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(returnFailure).Throw();
            }
        }
        var appliedReturn = false;
        try { appliedReturn = ApplyReturnScope(); }
        catch (Exception error) { RetainReturnFailure(error); }
        if (!appliedReturn)
        {
            try { await FinishHeldReturnScopeAsync(continuity.TransitionId, null,
                ownsPresentation: OwnsReturnSource, expectedLoading: returnLoadingWitness); }
            catch (Exception error) { RetainReturnFailure(error); }
            if (returnFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(returnFailure).Throw();
            return;
        }
        if (!initialized)
        {
            await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!OwnsReturn() || continuity.TransitionId != mailListTransitionGeneration ||
                    allMailReturnMaskTransitionId != continuity.TransitionId) return false;
                allMailReturnState = null;
                return OwnsReturn();
            }, CancellationToken.None);
            await FinishHeldReturnScopeAsync(continuity.TransitionId, null,
                ownsPresentation: OwnsReturnSource, expectedLoading: returnLoadingWitness);
            return;
        }

        if (!OwnsReturn()) return;
        continuity = continuity with
        {
            Controls = continuity.Controls! with
            {
                SearchIntent = returnSearchIntent, SourceIntent = returnSourceIntent,
                FilterIntent = returnFilterIntent, FolderIntent = returnFolderIntent,
                ViewGeneration = returnViewGeneration
            }
        };
        var capturedReturnQuery = CaptureOwnedMailListTransitionQuery(continuity);
        if (capturedReturnQuery is null) return;
        continuity = capturedReturnQuery;
        var candidateFolderIntent = returnFolderIntent;
        var outcome = await LoadMailListTransitionAsync(
            continuity, completionManagedByCaller: true,
            beforeTransitionAdmission: OwnsReturn);
        var candidateToken = outcome.Token;
        var candidatePublished = false;
        var shouldRetryAllMail = false;
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (outcome.PresentationCurrent?.Invoke() != true ||
                    disposed || continuity.TransitionId != mailListTransitionGeneration ||
                    allMailReturnMaskTransitionId != continuity.TransitionId ||
                    continuity.Source is not { } source ||
                    !IsMailListTransitionAccountCurrent(source)) return false;
                if (outcome.Outcome == MailListTransitionOutcome.Published &&
                    outcome.Receipt is { } receipt &&
                    ReferenceEquals(mailContentListReceipt, receipt) &&
                    OwnsMailContentListReceipt(receipt) &&
                    !mailContentPresentationLeaseGate.IsHeld)
                {
                    allMailReturnState = null;
                    NotifyInboxModeChanged(continuation: outcome.PresentationCurrent);
                    candidatePublished = outcome.PresentationCurrent?.Invoke() == true &&
                        ReferenceEquals(mailContentListReceipt, receipt) &&
                        !mailContentPresentationLeaseGate.IsHeld;
                }
                else if (outcome.Outcome == MailListTransitionOutcome.Held &&
                         !candidateToken.IsCancellationRequested &&
                         candidateFolderIntent == selectedFolderSelectionIntentRevision &&
                         ReferenceEquals(selectedFolder, folder))
                {
                    shouldRetryAllMail = true;
                }
                return candidatePublished || shouldRetryAllMail;
            }, CancellationToken.None);
        }
        catch (Exception error) { RetainReturnFailure(error); }

        MailContentListReceipt? restoredReceipt = null;
        var restoredPresentation = outcome.PresentationCurrent;
        try
        {
            if (shouldRetryAllMail)
            {
                var restored = await RestoreHeldAllMailPresentationAsync(
                    allMailPresentation, continuity, folder,
                    candidateFolderIntent, candidateToken, outcome.PresentationCurrent,
                    current => restoredPresentation = current);
                restoredReceipt = restored.Receipt;
                restoredPresentation = restored.PresentationCurrent;
            }
        }
        catch (Exception error) { RetainReturnFailure(error); }
        try
        {
            await FinishHeldReturnScopeAsync(
                continuity.TransitionId,
                candidatePublished ? outcome.Receipt : restoredReceipt,
                restoreCurrentViewport: restoredReceipt is not null,
                ownsPresentation: candidatePublished ? outcome.PresentationCurrent :
                    restoredPresentation);
        }
        catch (Exception error) { RetainReturnFailure(error); }
        if (returnFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(returnFailure).Throw();
    }

    private void OnInboxModeAccountChanged(SelectedAccountFlight? flight = null) =>
        OnInboxModeAccountChanged(flight, null);

    private void OnInboxModeAccountChanged(SelectedAccountFlight? flight, Func<bool>? continuation)
    {
        bool Owns() => MayContinueSelectedAccountFlight(flight) && continuation?.Invoke() != false;
        if (!Owns()) return;
        if (allMailReturnState is { } saved &&
            !string.Equals(saved.AccountId, SelectedAccount?.Id, StringComparison.Ordinal))
            allMailReturnState = null;
        NotifyInboxModeChanged(flight, continuation);
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private Task ResetInboxModesAsync() => StartInboxModeCommand(InboxModeCommandKind.Reset);

    private async Task ExecuteInboxModeCommandAsync(InboxModeCommand command)
    {
        if (command.Ticket is not { } ticket) return;
        MailListContinuity? continuity = null;
        InboxModeCommitReceipt? receipt = null;
        // Reset was auto-queued by the original service admission. Join its
        // actual result before a refused/fallible UI turn can discard it.
        if (command.Kind == InboxModeCommandKind.Reset)
        {
            command.CommitTask = ticket.CommitAsync();
            receipt = await command.CommitTask;
            command.Commit = receipt;
            RetainKnownInboxModeCommit(receipt, null, command);
        }
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                using var admissionInvocation = new BackgroundOwnedInvocationScope(this);
                try
                {
                    if (!OwnsMailListTransitionSource(command.Source) ||
                        Volatile.Read(ref backgroundOwnedWorkClosed)) return false;
                    continuity = BeginMailListTransition(MailListTransitionKind.Mode,
                        command.Captured, command.Source);
                    if (continuity is null) return false;
                    // Save activates only after this original Starting admission.
                    // The returned task is retained before leaving the actor turn.
                    if (command.Kind != InboxModeCommandKind.Reset)
                        command.CommitTask = ticket.CommitAsync();
                    return true;
                }
                catch (Exception error)
                {
                    RetainInboxModeCommandFailure(command, error);
                    throw;
                }
            }, CancellationToken.None);
        }
        catch (Exception error) { RetainInboxModeCommandFailure(command, error); }
        if (command.Kind != InboxModeCommandKind.Reset)
        {
            if (command.CommitTask is not { } actualCommit) return;
            receipt = await actualCommit;
            command.Commit = receipt;
            // Actual received file truth precedes all subsequent UI publication.
            RetainKnownInboxModeCommit(receipt, continuity, command);
        }
        else if (continuity is not null)
            RetainKnownInboxModeCommit(receipt!, continuity, command);
        // The original Core's final FIRST throw follows ticket/marker cleanup.
        // Known Reset/file outcome remains retained even if actor admission failed.
        if (command.FirstFailure is not null || receipt is null) return;
        if (continuity is null)
        {
            if (receipt.Status == InboxModeCommitStatus.Committed)
                _ = await ReceiveKnownInboxModeCommitAsync(receipt);
            else
                _ = await ReceiveKnownInboxModeCommitAsync(newOrdinaryReceiver: true);
            return;
        }
        if (receipt.Status != InboxModeCommitStatus.Committed)
        {
            if (receipt.Status == InboxModeCommitStatus.Held)
                _ = await PublishMailContentRefreshProjectionAsync(() =>
                {
                    using var commandPublicationInvocation = new BackgroundOwnedInvocationScope(this);
                    if (!IsMailListTransitionSourceCurrent(continuity) ||
                        Volatile.Read(ref backgroundOwnedWorkClosed)) return false;
                    bool Owns() => IsMailListTransitionSourceCurrent(continuity) &&
                        !Volatile.Read(ref backgroundOwnedWorkClosed);
                    var reset = command.Kind == InboxModeCommandKind.Reset;
                    if (!SetMailListStatusText(receipt.EffectUnconfirmed
                            ? reset
                                ? "Inbox mode reset could not be confirmed; review the local setting before relying on it."
                                : "Inbox mode save could not be confirmed; review the local setting before relying on it."
                            : reset
                                ? "Inbox mode settings could not be reset; the local setting was not changed."
                                : "Inbox mode was not changed because its local setting could not be saved.",
                            _ => Owns())) return false;
                    return AddMailListAuditOwned("TAPAL", reset ? "Inbox mode reset held" : "Inbox mode save held",
                        receipt.FailureType ?? "Unavailable", Owns);
                }, CancellationToken.None);
            await PublishMailListTransitionCompletionAsync(continuity.TransitionId, false);
            _ = await ReceiveKnownInboxModeCommitAsync(newOrdinaryReceiver: true);
            return;
        }
        var current = await ReceiveKnownInboxModeCommitAsync(receipt);
        if (current is null)
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                using var commandPublicationInvocation = new BackgroundOwnedInvocationScope(this);
                bool OwnsPending() => IsMailListTransitionSourceCurrent(continuity) &&
                    !Volatile.Read(ref backgroundOwnedWorkClosed) &&
                    ReferenceEquals(Volatile.Read(ref knownInboxModeCommitReceipt), receipt) &&
                    receipt.CommitOrdinal > Interlocked.Read(ref settledInboxModePresentationRevision);
                return OwnsPending() && SetMailListStatusText(
                    "Inbox mode settings saved; the mailbox view has not refreshed yet.", _ => OwnsPending());
            }, CancellationToken.None);
            await PublishMailListTransitionCompletionAsync(continuity.TransitionId, false);
            return;
        }
        continuity = current;
        if (!await PublishMailContentRefreshProjectionAsync(() =>
        {
            using var commandPublicationInvocation = new BackgroundOwnedInvocationScope(this);
            bool Owns() => IsMailListTransitionSourceCurrent(continuity) &&
                !Volatile.Read(ref backgroundOwnedWorkClosed) &&
                receipt.CommitOrdinal == appliedInboxModeCommitRevision &&
                receipt.CommitOrdinal == inboxModePreferenceService.CommitRevision;
            if (!Owns()) return false;
            var reset = command.Kind == InboxModeCommandKind.Reset;
            if (!SetMailListStatusText(reset
                    ? "Inbox mode settings reset to Classic for all accounts."
                    : $"{command.Mode} inbox mode for {(command.AccountId is null ? "All Accounts" : "selected account")}.",
                    _ => Owns())) return false;
            return AddMailListAuditOwned("User", reset ? "Inbox modes reset" : "Inbox mode changed",
                reset ? "Default presentation restored" : command.Mode.ToString(), Owns);
        }, CancellationToken.None)) return;
        if (command.Kind == InboxModeCommandKind.FullInbox)
            await ApplyFullInboxScopeAndLoadAsync(continuity);
        else if (initialized) await LoadMailListTransitionAsync(continuity);
        else await PublishMailListTransitionCompletionAsync(continuity.TransitionId, true);
    }
}
