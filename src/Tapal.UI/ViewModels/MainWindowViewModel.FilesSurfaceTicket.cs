using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.ExceptionServices;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // These surface setters are owned as a group: generated Changed hooks run
    // before the last PropertyChanged subscriber, which can synchronously
    // reenter. The shared depth therefore spans the complete setter stack.
    private enum FilesSurfaceProperty
    {
        SelectedNavigationItem,
        AttachmentMemorySearchText,
        IsAttachmentMemoryCurrentAccountOnly,
        CurrentOnboardingState,
        IsSidebarVisible,
        IsMessageListVisible,
        IsRightRailVisible,
        IsContentWorkspaceVisible,
        IsCompactMailboxLayout,
        IsTabletMailboxLayout,
        IsCompactMailboxReaderOpen,
        IsCompactContextRailOpen,
        IsTabletContextRailOpen,
        SelectedCompanionItem,
        IsCommandPaletteOpen,
        IsShortcutOverlayOpen,
        AttachmentMemoryTypeIndex,
        AttachmentMemorySenderText,
        AttachmentMemoryFromDateText,
        AttachmentMemoryThroughDateText,
        AttachmentMemoryMinimumKiBText,
        AttachmentMemoryMaximumKiBText,
        Count
    }

    private readonly long[] filesSurfacePropertyIntents = new long[(int)FilesSurfaceProperty.Count];
    // The shared shell host observes existing raw route attempts across synchronous
    // CanExecute callbacks. This is an observation, never route or effect authority.
    internal (long Navigation, long Companion) CaptureCommunicationNavigationInputIntents() =>
        (filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem],
         filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem]);
    private readonly bool[] filesSurfacePropertyNotificationDebt = new bool[(int)FilesSurfaceProperty.Count];
    private readonly int[] filesSurfacePropertyNotificationDepth = new int[(int)FilesSurfaceProperty.Count];
    private long filesSurfaceEpoch;
    // Query publication needs a route revision separate from the broader
    // source-action epoch: responsive layout changes do not revoke a query.
    private long filesPageRouteRevision;
    private int filesSurfaceTransitionDepth;
    private bool filesSurfaceAdmissionFaulted;

    // The live view supplies its existing host-observation generation and a
    // callback-free current-host predicate. This is Files presentation input,
    // not a second window/lifecycle or native permission owner.
    private object? filesHostPresentationObservation;
    private Func<bool>? filesHostPresentationCurrent;
    private bool filesHostPresentationVisible;
    private long filesHostPresentationRevision;
    private bool IsFilesHostPresentationAvailable =>
        filesHostPresentationObservation is null
            ? statusPresentationActor is { IsHeadless: true, IsCurrentActor: true }
            : statusPresentationActor is { IsCurrentActor: true } && filesHostPresentationVisible &&
              filesHostPresentationCurrent?.Invoke() == true;

    internal void ObserveFilesHostPresentation(object observation, Func<bool> current)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentNullException.ThrowIfNull(current);
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess() ||
            statusPresentationActor is { IsCurrentActor: false }) throw new StatusPresentationAffinityException();
        filesHostPresentationObservation = observation;
        filesHostPresentationCurrent = current;
        filesHostPresentationVisible = false;
        var revision = Interlocked.Increment(ref filesHostPresentationRevision);
        AdvanceFilesSurfaceEpoch(); // Old row/native tickets are invalid before any callback.
        filesHostPresentationVisible = current();
        AdvanceFilesPageRoute(() => ReferenceEquals(filesHostPresentationObservation, observation) &&
            revision == Volatile.Read(ref filesHostPresentationRevision));
    }

    internal void RefreshFilesHostPresentation(object observation)
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess() ||
            !ReferenceEquals(filesHostPresentationObservation, observation)) return;
        var visible = filesHostPresentationCurrent?.Invoke() == true;
        if (visible == filesHostPresentationVisible) return;
        filesHostPresentationVisible = visible;
        var revision = Interlocked.Increment(ref filesHostPresentationRevision);
        AdvanceFilesSurfaceEpoch();
        AdvanceFilesPageRoute(() => ReferenceEquals(filesHostPresentationObservation, observation) &&
            revision == Volatile.Read(ref filesHostPresentationRevision));
    }

    internal void RetireFilesHostPresentation(object observation)
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess() ||
            !ReferenceEquals(filesHostPresentationObservation, observation)) return;
        filesHostPresentationObservation = null;
        filesHostPresentationCurrent = null;
        filesHostPresentationVisible = false;
        var revision = Interlocked.Increment(ref filesHostPresentationRevision);
        AdvanceFilesSurfaceEpoch();
        AdvanceFilesPageRoute(() => filesHostPresentationObservation is null &&
            revision == Volatile.Read(ref filesHostPresentationRevision));
    }

    private void AdvanceFilesSurfaceEpoch() => Interlocked.Increment(ref filesSurfaceEpoch);

    private static bool ChangesFilesPageRoute(FilesSurfaceProperty property) => property is
        FilesSurfaceProperty.SelectedNavigationItem or
        FilesSurfaceProperty.SelectedCompanionItem or
        FilesSurfaceProperty.CurrentOnboardingState or
        FilesSurfaceProperty.IsContentWorkspaceVisible;

    private void AdvanceFilesPageRoute() => AdvanceFilesPageRoute(null);

    private void AdvanceFilesPageRoute(Func<bool>? continuation)
    {
        if (continuation?.Invoke() == false) return;
        var prior = Volatile.Read(ref filesPageSnapshot);
        Interlocked.Increment(ref filesPageRouteRevision);
        filesPageFlights?.RevokeCurrent();
        if (continuation?.Invoke() == false) return;
        if (prior.Phase is FilesPagePhase.Loading or FilesPagePhase.Publishing or
            FilesPagePhase.Ready)
        {
            var attempt = Interlocked.Increment(ref filesPageAttemptRevision);
            HoldFilesPageBeforeRead(attempt, FilesPagePhase.RetryRequired,
                "The Files workspace changed. Refresh its local results before using them.", continuation);
        }
    }

    private void BeginFilesSurfaceTransition()
    {
        AdvanceFilesSurfaceEpoch();
        filesSurfaceTransitionDepth = checked(filesSurfaceTransitionDepth + 1);
    }

    private void EndFilesSurfaceTransition()
    {
        filesSurfaceTransitionDepth--;
        if (filesSurfaceTransitionDepth == 0)
            DrainDeferredFilesPageHoldNotifications();
    }

    // A callback fault or superseded nested write revokes the whole visible
    // Files receipt immediately. Reset delivery waits for this setter stack
    // to finish so an older field notification cannot publish stale rows.
    private void PoisonFilesSurfaceAdmission(long expectedAttempt) => PoisonFilesSurfaceAdmission(expectedAttempt, null);

    private void PoisonFilesSurfaceAdmission(long expectedAttempt, Func<bool>? continuation)
    {
        // An older callback cannot revoke a newer page B. Reserve the held
        // attempt only if this setter still owns the page-attempt revision.
        var heldAttempt = checked(expectedAttempt + 1);
        if (Interlocked.CompareExchange(ref filesPageAttemptRevision,
                heldAttempt, expectedAttempt) != expectedAttempt) return;
        filesSurfaceAdmissionFaulted = true;
        filesPageFlights?.RevokeCurrent();
        HoldFilesPageBeforeRead(heldAttempt, FilesPagePhase.RetryRequired,
            "The Files workspace changed during notification. Refresh Files before using these results.", continuation);
    }

    private void DrainFilesSurfacePropertyNotification(int slot, string propertyName) =>
        DrainFilesSurfacePropertyNotification(slot, propertyName, null);

    private void DrainFilesSurfacePropertyNotification(int slot, string propertyName, Func<bool>? continuation)
    {
        if (filesSurfacePropertyNotificationDepth[slot] != 0) return;
        var deliveries = 0;
        while (filesSurfacePropertyNotificationDebt[slot] && deliveries++ < 16)
        {
            if (continuation?.Invoke() == false) return;
            filesSurfacePropertyNotificationDebt[slot] = false;
            filesSurfacePropertyNotificationDepth[slot]++;
            try
            {
                OnPropertyChanged(propertyName);
                if (continuation?.Invoke() == false)
                {
                    filesSurfacePropertyNotificationDebt[slot] = true;
                    return;
                }
            }
            catch
            {
                filesSurfacePropertyNotificationDebt[slot] = true;
                throw;
            }
            finally { filesSurfacePropertyNotificationDepth[slot]--; }
        }
        if (filesSurfacePropertyNotificationDebt[slot])
            throw new InvalidOperationException(
                $"Files surface {propertyName} changed repeatedly during notification.");
    }

    private bool TryReplayFilesSurfacePropertyDebtBeforePageRelease(long expectedAttempt) =>
        TryReplayFilesSurfacePropertyDebtBeforePageRelease(expectedAttempt, null);

    private bool TryReplayFilesSurfacePropertyDebtBeforePageRelease(long expectedAttempt, Func<bool>? continuation,
        Action<Exception>? retainFailure = null)
    {
        if (filesSurfaceTransitionDepth != 0 || continuation?.Invoke() == false) return false;
        for (var slot = 0; slot < filesSurfacePropertyNotificationDebt.Length; slot++)
        {
            if (!filesSurfacePropertyNotificationDebt[slot]) continue;
            if (continuation?.Invoke() == false || expectedAttempt != Volatile.Read(ref filesPageAttemptRevision) ||
                filesSurfacePropertyNotificationDepth[slot] != 0) return false;
            var propertySlot = slot;
            var propertyIntent = filesSurfacePropertyIntents[propertySlot];
            Func<bool>? current = continuation is null ? null : () =>
                propertyIntent == filesSurfacePropertyIntents[propertySlot] && continuation();
            try
            {
                DrainFilesSurfacePropertyNotification(propertySlot,
                    ((FilesSurfaceProperty)propertySlot).ToString(), current);
                if (current?.Invoke() == false) return false;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                retainFailure?.Invoke(error);
                System.Diagnostics.Debug.WriteLine(
                    $"Files surface field replay held: {error.GetType().Name}");
                return false;
            }
        }
        return continuation?.Invoke() != false && expectedAttempt == Volatile.Read(ref filesPageAttemptRevision) &&
            filesSurfacePropertyNotificationDebt.All(static pending => !pending);
    }

    private void HoldFilesSurfaceAfterNotificationFault(long expectedAttempt) =>
        HoldFilesSurfaceAfterNotificationFault(expectedAttempt, null);

    private void HoldFilesSurfaceAfterNotificationFault(long expectedAttempt, Func<bool>? continuation)
    {
        try { PoisonFilesSurfaceAdmission(expectedAttempt, continuation); }
        catch (Exception holdError) when (holdError is not OutOfMemoryException)
        {
            // The CAS and admission flag are installed before callbacks in
            // PoisonFilesSurfaceAdmission. Preserve the original field fault.
            System.Diagnostics.Debug.WriteLine(
                $"Files surface hold notification failed: {holdError.GetType().Name}");
        }
    }

    private static bool IsFilesQueryInput(FilesSurfaceProperty property) => property is
        FilesSurfaceProperty.AttachmentMemorySearchText or
        FilesSurfaceProperty.IsAttachmentMemoryCurrentAccountOnly or
        FilesSurfaceProperty.AttachmentMemoryTypeIndex or FilesSurfaceProperty.AttachmentMemorySenderText or
        FilesSurfaceProperty.AttachmentMemoryFromDateText or FilesSurfaceProperty.AttachmentMemoryThroughDateText or
        FilesSurfaceProperty.AttachmentMemoryMinimumKiBText or FilesSurfaceProperty.AttachmentMemoryMaximumKiBText;

    private bool SetFilesSurfaceProperty<T>(ref T storage, T value, FilesSurfaceProperty property,
        string propertyName, Action<T> changed) =>
        SetFilesSurfaceProperty(ref storage, value, property, propertyName, changed, null);

    private bool SetFilesSurfaceProperty<T>(
        ref T storage, T value, FilesSurfaceProperty property,
        string propertyName, Action<T> changed, Func<bool>? continuation,
        Action<T, Func<bool>>? ownedChanged = null)
    {
        if (statusPresentationActor is not null && !statusPresentationActor.IsCurrentActor)
            throw new StatusPresentationAffinityException();

        if (HasActiveOnboardingLocalReviewRequest && onboardingLocalReviewVisit is { } visit &&
            (property == FilesSurfaceProperty.CurrentOnboardingState && value is OnboardingState state && state != OnboardingState.Active ||
             property == FilesSurfaceProperty.SelectedNavigationItem &&
                !ReferenceEquals(value, visit.SettingsNavigation) && !(visit.Returning && ReferenceEquals(value, visit.PriorNavigation)) ||
             property == FilesSurfaceProperty.SelectedCompanionItem && value is not null &&
                !(visit.Returning && ReferenceEquals(value, visit.PriorCompanion)) ||
             property is FilesSurfaceProperty.IsCommandPaletteOpen or FilesSurfaceProperty.IsShortcutOverlayOpen && value is true))
            throw new InvalidOperationException("Use Back to Welcome before opening another workspace.");
        if (continuation?.Invoke() == false) return false;
        var slot = (int)property;
        var intent = checked(++filesSurfacePropertyIntents[slot]);
        try
        {
            if (!AllowsPreviewSurfaceValue(property, value)) return false;
            bool Current() => intent == filesSurfacePropertyIntents[slot] && continuation?.Invoke() != false;
            // An equal edit still revokes an older setter of this property, but
            // clicking an already selected pane must not discard a verified page.
            if (EqualityComparer<T>.Default.Equals(storage, value))
            {
                // Equal query ingress still supersedes an older read. Equal pane
                // selection keeps its original verified-page behavior.
                if (IsFilesQueryInput(property))
                {
                    InvalidateAttachmentMemoryQuery(null, Current);
                    if (!Current()) return false;
                }
                else if (ChangesFilesPageRoute(property) &&
                    Volatile.Read(ref filesPageSnapshot).Phase is FilesPagePhase.Loading or FilesPagePhase.Publishing)
                {
                    AdvanceFilesPageRoute(Current);
                    if (!Current()) return false;
                }
                if (filesSurfaceTransitionDepth == 0 &&
                    filesSurfacePropertyNotificationDebt[slot] &&
                    (continuation is null || Current()))
                {
                    var replayPageAttempt = Volatile.Read(ref filesPageAttemptRevision);
                    try { DrainFilesSurfacePropertyNotification(slot, propertyName, continuation is null ? null : Current); }
                    catch
                    {
                        if (continuation is null) HoldFilesSurfaceAfterNotificationFault(replayPageAttempt);
                        else
                        {
                            try { HoldFilesSurfaceAfterNotificationFault(replayPageAttempt, Current); }
                            catch (Exception) { /* Preserve the original failed owned announcement. */ }
                        }
                        throw;
                    }
                }
                return continuation is not null && Current();
            }
            if (ChangesFilesPageRoute(property)) AdvanceFilesPageRoute(continuation is null ? null : Current);
            if (continuation is not null && !Current()) return false;
            var pageAttempt = Volatile.Read(ref filesPageAttemptRevision);
            BeginFilesSurfaceTransition();
            Exception? failure = null;
            var stored = false;
            try
            {
                OnPropertyChanging(propertyName);
                if (!Current())
                {
                    PoisonFilesSurfaceAdmission(pageAttempt, continuation is null ? null : Current);
                    return false;
                }

                storage = value;
                stored = true;
                filesSurfacePropertyNotificationDebt[slot] = true;
                if (ownedChanged is not null) ownedChanged(value, Current);
                else changed(value);
                if (!Current())
                {
                    PoisonFilesSurfaceAdmission(pageAttempt, continuation is null ? null : Current);
                    return continuation is null;
                }
                return true;
            }
            catch (Exception error)
            {
                failure = error;
                if (continuation is null) HoldFilesSurfaceAfterNotificationFault(pageAttempt);
                else
                {
                    try { HoldFilesSurfaceAfterNotificationFault(pageAttempt, Current); }
                    catch (Exception) { /* Preserve the first fault and retire this transition. */ }
                }
                return false;
            }
            finally
            {
                if (stored && EqualityComparer<T>.Default.Equals(storage, value) &&
                    filesSurfacePropertyNotificationDebt[slot])
                {
                    try { DrainFilesSurfacePropertyNotification(slot, propertyName, continuation is null ? null : Current); }
                    catch (Exception error)
                    {
                        failure ??= error;
                        if (continuation is null) HoldFilesSurfaceAfterNotificationFault(pageAttempt);
                        else
                        {
                            try { HoldFilesSurfaceAfterNotificationFault(pageAttempt, Current); }
                            catch (Exception) { /* Preserve the first fault and retire this transition. */ }
                        }
                    }
                }
                try { EndFilesSurfaceTransition(); }
                catch (Exception error) { failure ??= error; }
                if (failure is not null)
                    ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }
        finally
        {
            if (property is FilesSurfaceProperty.SelectedNavigationItem or
                FilesSurfaceProperty.SelectedCompanionItem)
                ObserveObservedMailingListsContextAfterOriginalOwner();
        }
    }

    public ShellNavigationItem SelectedNavigationItem
    {
        get => selectedNavigationItem;
        set => SetFilesSurfaceProperty(
            ref selectedNavigationItem, value, FilesSurfaceProperty.SelectedNavigationItem,
            nameof(SelectedNavigationItem), OnSelectedNavigationItemChanged);
    }

    public string AttachmentMemorySearchText
    {
        get => attachmentMemorySearchText;
        set => SetFilesSurfaceProperty(
            ref attachmentMemorySearchText, value, FilesSurfaceProperty.AttachmentMemorySearchText,
            nameof(AttachmentMemorySearchText), OnAttachmentMemorySearchTextChanged);
    }

    public bool IsAttachmentMemoryCurrentAccountOnly
    {
        get => isAttachmentMemoryCurrentAccountOnly;
        set => SetFilesSurfaceProperty(
            ref isAttachmentMemoryCurrentAccountOnly, value, FilesSurfaceProperty.IsAttachmentMemoryCurrentAccountOnly,
            nameof(IsAttachmentMemoryCurrentAccountOnly), OnIsAttachmentMemoryCurrentAccountOnlyChanged,
            null, (next, current) => OnIsAttachmentMemoryCurrentAccountOnlyChanged(next, current));
    }

    public OnboardingState CurrentOnboardingState
    {
        get => currentOnboardingState;
        set => SetFilesSurfaceProperty(
            ref currentOnboardingState, value, FilesSurfaceProperty.CurrentOnboardingState,
            nameof(CurrentOnboardingState), OnCurrentOnboardingStateChanged);
    }

    public bool IsSidebarVisible
    {
        get => isSidebarVisible;
        set => SetFilesSurfaceProperty(
            ref isSidebarVisible, value, FilesSurfaceProperty.IsSidebarVisible,
            nameof(IsSidebarVisible), OnIsSidebarVisibleChanged);
    }

    public bool IsMessageListVisible
    {
        get => isMessageListVisible;
        set => SetFilesSurfaceProperty(
            ref isMessageListVisible, value, FilesSurfaceProperty.IsMessageListVisible,
            nameof(IsMessageListVisible), OnIsMessageListVisibleChanged);
    }

    public bool IsRightRailVisible
    {
        get => isRightRailVisible;
        set => SetFilesSurfaceProperty(
            ref isRightRailVisible, value, FilesSurfaceProperty.IsRightRailVisible,
            nameof(IsRightRailVisible), OnIsRightRailVisibleChanged);
    }

    public bool IsContentWorkspaceVisible
    {
        get => isContentWorkspaceVisible;
        set => SetFilesSurfaceProperty(
            ref isContentWorkspaceVisible, value, FilesSurfaceProperty.IsContentWorkspaceVisible,
            nameof(IsContentWorkspaceVisible), OnIsContentWorkspaceVisibleChanged);
    }

    public bool IsCompactMailboxLayout
    {
        get => isCompactMailboxLayout;
        set => SetFilesSurfaceProperty(
            ref isCompactMailboxLayout, value, FilesSurfaceProperty.IsCompactMailboxLayout,
            nameof(IsCompactMailboxLayout), OnIsCompactMailboxLayoutChanged);
    }

    public bool IsTabletMailboxLayout
    {
        get => isTabletMailboxLayout;
        set => SetFilesSurfaceProperty(
            ref isTabletMailboxLayout, value, FilesSurfaceProperty.IsTabletMailboxLayout,
            nameof(IsTabletMailboxLayout), OnIsTabletMailboxLayoutChanged);
    }

    public bool IsCompactMailboxReaderOpen
    {
        get => isCompactMailboxReaderOpen;
        set => SetFilesSurfaceProperty(
            ref isCompactMailboxReaderOpen, value, FilesSurfaceProperty.IsCompactMailboxReaderOpen,
            nameof(IsCompactMailboxReaderOpen), OnIsCompactMailboxReaderOpenChanged);
    }

    private bool TrySetIsCompactMailboxReaderOpenOwned(bool value, Func<bool> owns) =>
        SetFilesSurfaceProperty(ref isCompactMailboxReaderOpen, value,
            FilesSurfaceProperty.IsCompactMailboxReaderOpen, nameof(IsCompactMailboxReaderOpen),
            OnIsCompactMailboxReaderOpenChanged, owns,
            (next, current) => OnIsCompactMailboxReaderOpenChangedOwned(next, current));

    public bool IsCompactContextRailOpen
    {
        get => isCompactContextRailOpen;
        set => SetFilesSurfaceProperty(
            ref isCompactContextRailOpen, value, FilesSurfaceProperty.IsCompactContextRailOpen,
            nameof(IsCompactContextRailOpen), OnIsCompactContextRailOpenChanged);
    }

    public bool IsTabletContextRailOpen
    {
        get => isTabletContextRailOpen;
        set => SetFilesSurfaceProperty(
            ref isTabletContextRailOpen, value, FilesSurfaceProperty.IsTabletContextRailOpen,
            nameof(IsTabletContextRailOpen), OnIsTabletContextRailOpenChanged);
    }

    public CompanionRailItemViewModel? SelectedCompanionItem
    {
        get => selectedCompanionItem;
        set => SetSelectedCompanionItemWithContactsReadOwnership(value);
    }

    public bool IsCommandPaletteOpen
    {
        get => isCommandPaletteOpen;
        set => SetFilesSurfaceProperty(
            ref isCommandPaletteOpen, value, FilesSurfaceProperty.IsCommandPaletteOpen,
            nameof(IsCommandPaletteOpen), OnIsCommandPaletteOpenChanged);
    }

    public bool IsShortcutOverlayOpen
    {
        get => isShortcutOverlayOpen;
        set => SetFilesSurfaceProperty(
            ref isShortcutOverlayOpen, value, FilesSurfaceProperty.IsShortcutOverlayOpen,
            nameof(IsShortcutOverlayOpen), OnIsShortcutOverlayOpenChanged);
    }

    // The collection's default backing store is a List<T>. A staged page
    // preallocates its entire final capacity before changing any row. The
    // caller still owns the page attempt, row leases, and retired-row disposal.
    private readonly record struct FilesRowCommitResult(
        long Revision,
        IReadOnlyList<AttachmentMemoryItemViewModel>? RetiredRows,
        bool RowsCommitted,
        bool ViewConfirmed,
        string? FailedNotification,
        Exception? NotificationFailure,
        Exception? PreparationFailure);

    private sealed class FilesSurfaceRowCollection : ObservableCollection<AttachmentMemoryItemViewModel>
    {
        private long revision;
        private int pageCommitDepth;
        internal long Revision => Volatile.Read(ref revision);
        internal bool IsPageCommitActive => Volatile.Read(ref pageCommitDepth) != 0;
        private void Advance() => Interlocked.Increment(ref revision);

        internal FilesRowCommitResult CommitPage(
            IReadOnlyList<AttachmentMemoryItemViewModel> stagedRows,
            bool replace)
        {
            ArgumentNullException.ThrowIfNull(stagedRows);
            if (Interlocked.CompareExchange(ref pageCommitDepth, 1, 0) != 0)
                throw new InvalidOperationException("Files rows cannot change during a page commit.");
            try
            {
                AttachmentMemoryItemViewModel[] incoming;
                AttachmentMemoryItemViewModel[] retired;
                List<AttachmentMemoryItemViewModel> backing;
                long committedRevision;
                PropertyChangedEventArgs countChanged;
                PropertyChangedEventArgs itemChanged;
                NotifyCollectionChangedEventArgs reset;
                try
                {
                    // All enumerations, validation, snapshots, capacity growth,
                    // and event-argument allocations precede the first row write.
                    incoming = stagedRows.ToArray();
                    var identities = new HashSet<AttachmentMemoryItemViewModel>(ReferenceEqualityComparer.Instance);
                    foreach (var row in incoming)
                    {
                        if (row is null || !identities.Add(row))
                            throw new ArgumentException("A Files page contains a null or repeated row.", nameof(stagedRows));
                    }
                    backing = Items as List<AttachmentMemoryItemViewModel> ??
                        throw new InvalidOperationException("The Files row backing store is not a List.");
                    foreach (var row in backing)
                    {
                        if (identities.Contains(row))
                            throw new ArgumentException("A Files page reuses a retained row object.", nameof(stagedRows));
                    }

                    retired = replace ? backing.ToArray() : [];
                    var finalCount = replace ? incoming.Length : checked(backing.Count + incoming.Length);
                    committedRevision = checked(Revision + 1);
                    countChanged = new PropertyChangedEventArgs(nameof(Count));
                    itemChanged = new PropertyChangedEventArgs("Item[]");
                    reset = new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset);
                    backing.EnsureCapacity(finalCount);
                }
                catch (Exception error)
                {
                    // Even a capacity-allocation failure has an explicit
                    // untouched-row receipt and cannot retire an old lease.
                    return new(Revision, null, false, false, null, null, error);
                }

                // List<T>.Clear and Add within reserved capacity do not
                // allocate or invoke observers. Publish the lease revision
                // before the first externally visible notification.
                if (replace) backing.Clear();
                foreach (var row in incoming) backing.Add(row);
                Volatile.Write(ref revision, committedRevision);

                try { OnPropertyChanged(countChanged); }
                catch (Exception error)
                {
                    return new(committedRevision, retired, true, false, nameof(Count), error, null);
                }
                try { OnPropertyChanged(itemChanged); }
                catch (Exception error)
                {
                    return new(committedRevision, retired, true, false, "Item[]", error, null);
                }
                try { OnCollectionChanged(reset); }
                catch (Exception error)
                {
                    return new(committedRevision, retired, true, false, "Reset", error, null);
                }
                return new(committedRevision, retired, true, true, null, null, null);
            }
            finally { Volatile.Write(ref pageCommitDepth, 0); }
        }

        private void RejectPageCommitMutation()
        {
            if (IsPageCommitActive)
                throw new InvalidOperationException("Files rows cannot change during a page commit.");
        }

        protected override void ClearItems() { RejectPageCommitMutation(); Advance(); base.ClearItems(); }
        protected override void InsertItem(int index, AttachmentMemoryItemViewModel item)
        { RejectPageCommitMutation(); Advance(); base.InsertItem(index, item); }
        protected override void RemoveItem(int index)
        { RejectPageCommitMutation(); Advance(); base.RemoveItem(index); }
        protected override void SetItem(int index, AttachmentMemoryItemViewModel item)
        { RejectPageCommitMutation(); Advance(); base.SetItem(index, item); }
        protected override void MoveItem(int oldIndex, int newIndex)
        { RejectPageCommitMutation(); Advance(); base.MoveItem(oldIndex, newIndex); }
    }

    private sealed record FilesSurfaceRowTicket(
        long SurfaceEpoch,
        long RowCollectionRevision,
        AttachmentMemoryItemViewModel Row,
        AttachmentMemoryItem Item,
        AttachmentMemoryWindowReceipt Window,
        long VisibleGeneration,
        long QueryGeneration,
        long PageGeneration,
        string SearchText,
        bool CurrentAccountOnly,
        FilesFilterCapture Filters,
        SelectedAccountFlight AccountFlight,
        long AccountCollectionRevision,
        long MailViewGeneration,
        CompanionRailItemViewModel Companion,
        ShellNavigationItem Navigation);

    private bool IsFilesSurfaceTicketEligible() =>
        !Volatile.Read(ref disposed) &&
        statusPresentationActor is { IsCurrentActor: true } &&
        filesSurfaceTransitionDepth == 0 && !filesSurfaceAdmissionFaulted &&
        IsInboxSection && IsFilesInspector && IsCompanionInspectorOpen && IsMailWorkspaceVisible &&
        IsContentWorkspaceVisible && !IsCommandPaletteOpen && !IsShortcutOverlayOpen &&
        !IsCompactContextRailOpen && !IsTabletContextRailOpen && !IsCompactMailboxReaderOpen &&
        HasVerifiedFilesPagePresentation && attachmentMemoryHasPublishedPage;

    private FilesSurfaceRowTicket? CaptureFilesSurfaceRowTicket(AttachmentMemoryItemViewModel row)
    {
        if (row is null || !IsFilesSurfaceTicketEligible() ||
            !AttachmentMemoryItems.Any(candidate => ReferenceEquals(candidate, row)) ||
            SelectedCompanionItem is not { } companion ||
            SelectedNavigationItem is not { } navigation)
            return null;

        var ticket = new FilesSurfaceRowTicket(
            Volatile.Read(ref filesSurfaceEpoch), attachmentMemoryItems.Revision,
            row, row.Item, Volatile.Read(ref filesPageSnapshot).Window!,
            Volatile.Read(ref filesVisibleGeneration),
            attachmentMemoryQueryGeneration, attachmentMemoryPageGeneration,
            AttachmentMemorySearchText.Trim(), IsAttachmentMemoryCurrentAccountOnly,
            Volatile.Read(ref filesPageSnapshot).Filters!,
            CaptureSelectedAccountFlight(), historicalAccountNodes.Revision,
            mailWorkspaceSession.ViewGeneration, companion, navigation);
        return OwnsFilesSurfaceRowTicket(ticket) ? ticket : null;
    }

    private bool OwnsFilesSurfaceRowTicket(FilesSurfaceRowTicket ticket) =>
        ticket is not null && IsFilesSurfaceTicketEligible() &&
        Volatile.Read(ref filesSurfaceEpoch) == ticket.SurfaceEpoch &&
        attachmentMemoryItems.Revision == ticket.RowCollectionRevision &&
        Volatile.Read(ref filesVisibleGeneration) == ticket.VisibleGeneration &&
        Equals(Volatile.Read(ref filesPageSnapshot).Window, ticket.Window) &&
        ReferenceEquals(ticket.Row.Item, ticket.Item) &&
        AttachmentMemoryItems.Any(candidate => ReferenceEquals(candidate, ticket.Row)) &&
        attachmentMemoryQueryGeneration == ticket.QueryGeneration &&
        attachmentMemoryPageGeneration == ticket.PageGeneration &&
        string.Equals(AttachmentMemorySearchText.Trim(), ticket.SearchText, StringComparison.Ordinal) &&
        IsAttachmentMemoryCurrentAccountOnly == ticket.CurrentAccountOnly &&
        OwnsFilesFilterCapture(ticket.Filters) &&
        ReferenceEquals(Volatile.Read(ref filesPageSnapshot).Filters, ticket.Filters) &&
        OwnsSelectedAccountFlight(ticket.AccountFlight) &&
        historicalAccountNodes.Revision == ticket.AccountCollectionRevision &&
        mailWorkspaceSession.ViewGeneration == ticket.MailViewGeneration &&
        ReferenceEquals(SelectedCompanionItem, ticket.Companion) &&
        ReferenceEquals(SelectedNavigationItem, ticket.Navigation);
}
