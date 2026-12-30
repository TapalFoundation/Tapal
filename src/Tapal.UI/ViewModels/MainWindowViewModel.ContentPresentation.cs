using System.Runtime.ExceptionServices;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // The presentation actor reserves this lease before context callbacks and
    // releases it only for a verified complete page plus selected reader.
    private readonly MailContentPresentationLeaseGate mailContentPresentationLeaseGate = new();
    // A public two-way selection attempt is input even when a held page refuses
    // to store it. Page projection writes use SetSelectedMessageFromPage instead.
    private long visibleSelectedMessageInputRevision;

    private bool HasVerifiedMailContentPresentation =>
        !mailContentPresentationLeaseGate.IsHeld &&
        mailContentListReceipt is { } receipt &&
        OwnsMailContentListReceipt(receipt);

    // A selection-only reader hold leaves the verified row list intact while
    // masking reader detail and actions until the selected message loads.
    private bool HasVerifiedMailContentListRows =>
        mailContentListReceipt is { } receipt &&
        OwnsMailContentListReceipt(receipt) &&
        (!mailContentPresentationLeaseGate.IsHeld ||
         (selectionOnlyContentHoldOwner != 0 &&
          mailContentPresentationLeaseGate.IsOwner(selectionOnlyContentHoldOwner)));

    // This stable read-only ItemsSource masks staged rows while held. It keeps
    // Avalonia's non-generic IList and collection-notification contracts.
    public IReadOnlyList<MessageRowViewModel> VisibleMessages => messageRows;

    // Keep the ListBox's two-way selection contract. A held lease rejects UI
    // selection writes while direct readers see no row or old reader detail.
    public MessageRowViewModel? VisibleSelectedMessage
    {
        get => HasVerifiedMailContentPresentation ? SelectedMessage : null;
        set
        {
            if (HasVerifiedMailContentPresentation)
            {
                // Ignore only the page's own null echo. A nonnull same-row
                // write remains a real selection attempt for all existing
                // selected-row owners, even when its object identity matches.
                if (value is null && selectedMessage is null) return;
                SelectedMessage = value;
            }
            else if (value is not null)
            {
                // A held ListBox exposes null and may echo that null when its
                // own page clears ItemsSource. A distinct requested row is a
                // rejected input and must still revoke the old action.
                Interlocked.Increment(ref visibleSelectedMessageInputRevision);
                if (openedMailReader is not null)
                    _ = NotifyMailContentPresentationLeaseChanged(
                        mailContentPresentationLeaseGate.Generation);
            }
        }
    }

    public MessageDetailViewModel VisibleSelectedMessageDetail =>
        CurrentOpenedMailReader is { } opened ? opened.Detail :
        !HasVerifiedMailContentPresentation ? MessageDetailViewModel.Empty : SelectedMessageDetail;

    public bool HasVisibleSelectedMessage => VisibleSelectedMessage is not null ||
        CurrentOpenedMailReader is not null;

    // The current actor raises these before a callback-capable context change.
    private bool NotifyMailContentPresentationLeaseChanged(long generation, bool notifyListRows = true)
    {
        bool Current() => mailContentPresentationLeaseGate.Generation == generation;
        try
        {
            ExceptionDispatchInfo? firstFailure = null;
            Action[] notifications =
            [
                () => { if (notifyListRows) messageRows.NotifyVisibleStateChanged(); },
                () => OnPropertyChanged(nameof(SelectedMessage)),
                () => OnPropertyChanged(nameof(SelectedMessageDetail)),
                () => OnPropertyChanged(nameof(SelectedMessageLink)),
                () => OnPropertyChanged(nameof(HasSelectedMessage)),
                () => OnPropertyChanged(nameof(HasMessages)),
                () => OnPropertyChanged(nameof(IsSearchNoResultsState)),
                () => OnPropertyChanged(nameof(IsMailboxEmptyState)),
                () => OnPropertyChanged(nameof(MailboxScopeStatus)),
                () => OnPropertyChanged(nameof(MailboxScopeAccessibilityLabel)),
                () => { if (notifyListRows) OnPropertyChanged(nameof(VisibleMessages)); },
                () => OnPropertyChanged(nameof(VisibleSelectedMessage)),
                () => OnPropertyChanged(nameof(VisibleSelectedMessageDetail)),
                () => OnPropertyChanged(nameof(HasVisibleSelectedMessage)),
                () => OnPropertyChanged(nameof(SpatialQuickReplyPlaceholder)),
                () => OnPropertyChanged(nameof(OpenedReaderContextLabel)),
                () => OnPropertyChanged(nameof(HasOpenedReaderContext)),
                () => OnPropertyChanged(nameof(IsNoMessageSelectedState)),
                () => OnPropertyChanged(nameof(DetailPaneTitle)),
                () => OnPropertyChanged(nameof(IsReaderHeaderCcVisible)),
                () => OnPropertyChanged(nameof(ReaderHeaderConversationCountLabel)),
                () => OnPropertyChanged(nameof(IsReaderSummaryPreviewVisible)),
                () => OnPropertyChanged(nameof(MessageLinkCountLabel)),
                () => _ = TryNotifyRemoteMessageContentChanged(Current),
                () => NotifyResponsiveMailboxLayoutChanged(Current),
                () => NotifySearchFolderExpansionChanged(Current),
                () => OnPropertyChanged(nameof(ReaderRecoveryBulkActionLabel)),
                () => OnPropertyChanged(nameof(ReaderRecoveryActionNotice)),
                () => OnPropertyChanged(nameof(IsMailListInteractionEnabled)),
                NotifyMessageToolsChanged,
                () => OnPropertyChanged(nameof(CanRunSelectedCommandPaletteAction)),
                () => RunSelectedCommandPaletteActionCommand.NotifyCanExecuteChanged(),
                NotifyMailSafetyChanged,
                () => NotifyMessagePagingChanged(Current)
            ];
            foreach (var notify in notifications)
            {
                if (!Current()) break;
                try { notify(); }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    firstFailure ??= ExceptionDispatchInfo.Capture(exception);
                }
            }
            firstFailure?.Throw();
            return Current();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A later B can finish its own queued actor turn after A. A's
            // callback fault must not erase that independently verified B.
            var currentGeneration = mailContentPresentationLeaseGate.Generation;
            if (currentGeneration == generation &&
                mailContentPresentationLeaseGate.CanRead(currentGeneration))
            {
                try { HoldFailedCurrentMailContentPublication(); }
                catch (Exception cleanup)
                {
                    ReportSelectedMessageDetailCleanupFailure(
                        "Mail content publication", exception, cleanup);
                }
            }
            throw;
        }
    }

    private void HoldFailedCurrentMailContentPublication()
    {
        var owner = mailContentPresentationLeaseGate.ReserveHold();
        RetireOpenedMailReaderUnless(null);
        RetireReaderRecoveryArmWithoutNotifications();
        selectionOnlyContentHoldOwner = 0;
        mailContentListReceipt = null;
        var priorDetail = selectedMessageDetail;
        selectedMessage = null;
        selectedMessageDetail = MessageDetailViewModel.Empty;
        selectedMessageLink = null;
        selectedMessageLabel = null;
        loadedMessageRows = [];
        mailWorkspaceSession.Select(null);
        mailWorkspaceSession.AdvanceReaderGeneration();
        Volatile.Write(ref verifiedMailReaderReceipt, null);
        if (!mailContentPresentationLeaseGate.IsOwner(owner)) return;
        try { RetirePreviousMessageDetail(priorDetail, MessageDetailViewModel.Empty); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Mail detail retirement held: {exception.GetType().Name}");
        }
        if (!mailContentPresentationLeaseGate.IsOwner(owner)) return;
        messageRows.Clear();
        try
        {
            // A failed release may have reached only some ListBox/reader
            // observers. Re-emit the held facade and action notifications so
            // cached bindings cannot keep presenting A's partial release.
            // A second fault stays held and cannot recurse into another hold.
            _ = NotifyMailContentPresentationLeaseChanged(owner);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Mail content held reset failed: {exception.GetType().Name}");
        }
        if (!mailContentPresentationLeaseGate.IsOwner(owner)) return;
        try
        {
            var current = CaptureMailProjectionContinuation(() =>
                mailContentPresentationLeaseGate.IsOwner(owner));
            _ = MailLoading.TrySetErrorOwned(
                "Mailbox content could not be confirmed after a presentation callback. Refresh the current view.",
                current, error => System.Diagnostics.Debug.WriteLine(
                    $"Mail content hold notification failed: {error.GetType().Name}"));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Mail content hold notification failed: {exception.GetType().Name}");
        }
    }

    private long ReserveMailContentHoldBeforeContextNotification(
        bool cancelCurrentLoad = true, Func<bool>? continuation = null,
        OpenedMailReaderCustody? retainedOpened = null)
    {
        if (statusPresentationActor is { IsCurrentActor: false })
            throw new global::Tapal.App.ViewModels.StatusPresentationAffinityException();
        var owner = mailContentPresentationLeaseGate.ReserveHold();
        RetireOpenedMailReaderUnless(retainedOpened);
        RetireReaderRecoveryArmWithoutNotifications();
        selectionOnlyContentHoldOwner = 0;
        mailContentListReceipt = null;
        // Raw storage is cleared before a CollectionChanged/PropertyChanged
        // observer can read the old account's row under a new header.
        var priorDetail = selectedMessageDetail;
        selectedMessage = null;
        selectedMessageDetail = MessageDetailViewModel.Empty;
        selectedMessageLink = null;
        selectedMessageLabel = null;
        loadedMessageRows = [];
        mailWorkspaceSession.Select(null);
        mailWorkspaceSession.AdvanceReaderGeneration();
        Volatile.Write(ref verifiedMailReaderReceipt, null);
        if (cancelCurrentLoad) mailWorkspaceSession.CancelLoad();
        if (!mailContentPresentationLeaseGate.IsOwner(owner) ||
            continuation?.Invoke() == false) return owner;
        RetirePreviousMessageDetail(priorDetail, MessageDetailViewModel.Empty);
        if (!mailContentPresentationLeaseGate.IsOwner(owner) ||
            continuation?.Invoke() == false) return owner;
        messageRows.Clear();
        if (!mailContentPresentationLeaseGate.IsOwner(owner) ||
            continuation?.Invoke() == false) return owner;
        _ = NotifyMailContentPresentationLeaseChanged(owner);
        return owner;
    }

    private bool ReleaseMailContentHoldAfterVerifiedReader(
        long owner, MailReaderCompletion reader)
    {
        if (statusPresentationActor is { IsCurrentActor: false } ||
            !mailContentPresentationLeaseGate.IsOwner(owner) ||
            reader.AccountSetterRevision != selectedAccountSetterRevision ||
            !ReferenceEquals(reader.Account, selectedAccount) ||
            reader.ReaderGeneration != mailWorkspaceSession.ReaderGeneration ||
            !ReferenceEquals(reader.Row, selectedMessage)) return false;
        if (reader.Kind == MailReaderCompletionKind.VerifiedContent)
        {
            if (reader.VerifiedDetail is null ||
                !ReferenceEquals(reader.VerifiedDetail, selectedMessageDetail) ||
                !reader.VerifiedDetail.HasUsableProjection) return false;
        }
        else if (reader.Kind == MailReaderCompletionKind.RetainedOpenedContent)
        {
            if (reader.Opened is not { } opened || !OwnsOpenedMailReader(opened) ||
                selectedMessage is not null ||
                !ReferenceEquals(selectedMessageDetail, MessageDetailViewModel.Empty) ||
                !ReferenceEquals(reader.VerifiedDetail, opened.Detail)) return false;
        }
        else if (reader.Kind == MailReaderCompletionKind.EmptySelection)
        {
            if (selectedMessage is not null ||
                !ReferenceEquals(selectedMessageDetail, MessageDetailViewModel.Empty)) return false;
        }
        else return false;

        var wasSelectionOnlyHold = selectionOnlyContentHoldOwner == owner &&
            mailContentListReceipt is { } list && OwnsMailContentListReceipt(list);
        if (!mailContentPresentationLeaseGate.ReleaseHold(owner)) return false;
        return NotifyMailContentPresentationLeaseChanged(
            mailContentPresentationLeaseGate.Generation,
            notifyListRows: !wasSelectionOnlyHold);
    }

    private sealed class MailContentPresentationLeaseGate
    {
        private sealed record State(long Generation, long? HeldOwner);
        private State state = new(0, null);

        public long Generation => Volatile.Read(ref state).Generation;
        public bool IsHeld => Volatile.Read(ref state).HeldOwner is not null;
        public bool IsOwner(long owner) => Volatile.Read(ref state).HeldOwner == owner;

        public bool CanRead(long observedGeneration)
        {
            var current = Volatile.Read(ref state);
            return current.HeldOwner is null && current.Generation == observedGeneration;
        }

        // The caller must be the presentation actor and notify XAML and
        // direct action surfaces before callback-capable context changes.
        public long ReserveHold()
        {
            var current = Volatile.Read(ref state);
            var next = checked(current.Generation + 1);
            Volatile.Write(ref state, new State(next, next));
            return next;
        }

        public bool ReleaseHold(long owner)
        {
            var current = Volatile.Read(ref state);
            if (current.HeldOwner != owner) return false;
            var next = checked(current.Generation + 1);
            Volatile.Write(ref state, new State(next, null));
            return true;
        }
    }
}
