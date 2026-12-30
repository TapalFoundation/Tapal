using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Tapal.App.ViewModels;

namespace Tapal.App.Views;

public partial class MainWindow
{
    private sealed record MailListViewportSnapshot(
        string? AnchorAccountId,
        string? AnchorMessageId,
        double AnchorY,
        double OffsetY,
        WeakReference<InputElement>? FocusedElement,
        bool WasListFocused);

    private sealed record MailListViewportRestore(
        long Generation,
        MainWindowViewModel ViewModel,
        MailListViewportWitness Target);

    private MainWindowViewModel? pendingMailListViewModel;
    private MailListSelectionWitness? pendingMailListSource;
    private MailListViewportSnapshot? pendingMailListViewport;
    private MailListViewportSnapshot? pendingMailListCurrentViewport;
    private MailListViewportSnapshot? viewportBeforeAllMail;
    private MainWindowViewModel? viewportBeforeAllMailViewModel;
    private MailListSelectionWitness? viewportBeforeAllMailSource;
    // Zero means the saved anchor survived its creating transition. A nonzero
    // ID makes an aborted Starting transaction release only its own anchor.
    private long viewportBeforeAllMailPendingTransitionId;
    private long mailListViewportGeneration;
    private long pendingMailListTransitionId;

    private void InvalidateMailListViewport()
    {
        // Revoke queued work before detach invokes cancellation callbacks.
        ++mailListViewportGeneration;
        pendingMailListViewModel = null;
        pendingMailListSource = null;
        pendingMailListViewport = null;
        pendingMailListCurrentViewport = null;
        pendingMailListTransitionId = 0;
        ClearViewportBeforeAllMail();
    }

    private bool OwnsMailListViewport(MailListViewportRestore owner) =>
        Dispatcher.UIThread.CheckAccess() && isAttached &&
        owner.Generation == mailListViewportGeneration &&
        ReferenceEquals(DataContext, owner.ViewModel) &&
        owner.ViewModel.OwnsMailListViewportWitness(owner.Target);

    private void ClearViewportBeforeAllMail()
    {
        viewportBeforeAllMail = null;
        viewportBeforeAllMailViewModel = null;
        viewportBeforeAllMailSource = null;
        viewportBeforeAllMailPendingTransitionId = 0;
    }

    private bool OwnsViewportBeforeAllMail(
        MainWindowViewModel? viewModel, MailListSelectionWitness source) =>
        viewportBeforeAllMail is not null &&
        ReferenceEquals(viewportBeforeAllMailViewModel, viewModel) &&
        viewportBeforeAllMailSource is { } saved &&
        ReferenceEquals(saved.Account, source.Account) &&
        saved.AccountIntentRevision == source.AccountIntentRevision &&
        string.Equals(saved.AccountId, source.AccountId, StringComparison.Ordinal) &&
        viewModel?.IsMailListTransitionAccountCurrent(saved) == true;

    private void OnMailListTransitionStarting(object? sender, MailListTransitionEventArgs args)
    {
        if (!Dispatcher.UIThread.CheckAccess() || !isAttached ||
            sender is not MainWindowViewModel viewModel ||
            !ReferenceEquals(DataContext, viewModel) ||
            !viewModel.OwnsMailListTransitionStarting(args.Source))
            return;
        // A saved All Mail return anchor cannot cross an explicit account
        // intent, even A→B→A, or follow a new non-All-Mail source folder.
        if (viewportBeforeAllMail is not null &&
            (!OwnsViewportBeforeAllMail(viewModel, args.Source) ||
             args.Source.Folder?.IsAllMailAggregate != true))
            ClearViewportBeforeAllMail();

        var generation = checked(++mailListViewportGeneration);
        pendingMailListTransitionId = args.TransitionId;
        pendingMailListViewModel = viewModel;
        pendingMailListSource = args.Source;
        pendingMailListViewport = null;
        pendingMailListCurrentViewport = null;
        var current = CaptureMailListViewport();
        if (!isAttached || generation != mailListViewportGeneration ||
            pendingMailListTransitionId != args.TransitionId ||
            !ReferenceEquals(DataContext, viewModel) ||
            !ReferenceEquals(pendingMailListViewModel, viewModel) ||
            !ReferenceEquals(pendingMailListSource, args.Source) ||
            !viewModel.OwnsMailListTransitionStarting(args.Source))
            return; // Capture reentered; the newer transition owns the view.

        pendingMailListCurrentViewport = current;
        if (args.Kind == MailListTransitionKind.AllMail && viewportBeforeAllMail is null &&
            current is not null)
        {
            viewportBeforeAllMail = current;
            viewportBeforeAllMailViewModel = viewModel;
            viewportBeforeAllMailSource = args.Source;
            viewportBeforeAllMailPendingTransitionId = args.TransitionId;
        }
        else if (viewportBeforeAllMailPendingTransitionId != 0 &&
                 viewportBeforeAllMail is not null)
        {
            // A nested transition now starts from this exact account's All
            // Mail scope. Its own failed Starting must not erase the earlier
            // pre-All-Mail anchor that Return can still use.
            viewportBeforeAllMailPendingTransitionId = 0;
        }

        pendingMailListViewport = args.Kind == MailListTransitionKind.Return
            ? viewportBeforeAllMail ?? current
            : current;
        args.AnchorAccountId = pendingMailListViewport?.AnchorAccountId;
        args.AnchorMessageId = pendingMailListViewport?.AnchorMessageId;
    }

    private void OnMailListTransitionCompleted(object? sender, MailListTransitionCompletedEventArgs args)
    {
        // Transition IDs are local to a ViewModel. An old owner's completion
        // must not consume a new owner's snapshot with the same numeric ID.
        if (!Dispatcher.UIThread.CheckAccess() || !isAttached ||
            sender is not MainWindowViewModel viewModel ||
            !ReferenceEquals(DataContext, viewModel) ||
            !ReferenceEquals(pendingMailListViewModel, viewModel) ||
            args.TransitionId != pendingMailListTransitionId ||
            pendingMailListSource is not { } source)
            return;

        var target = viewModel.CaptureMailListViewportWitness(source);
        var owner = target is null ? null : new MailListViewportRestore(
            mailListViewportGeneration, viewModel, target);
        pendingMailListTransitionId = 0;
        pendingMailListViewModel = null;
        pendingMailListSource = null;
        var viewport = args.RestoreCurrentViewport
            ? pendingMailListCurrentViewport ?? pendingMailListViewport
            : pendingMailListViewport;
        pendingMailListCurrentViewport = null;
        pendingMailListViewport = null;
        if (viewportBeforeAllMailSource is { } saved &&
            (!ReferenceEquals(viewportBeforeAllMailViewModel, viewModel) ||
             !viewModel.IsMailListTransitionAccountCurrent(saved)))
            ClearViewportBeforeAllMail();
        else if (viewportBeforeAllMailPendingTransitionId == args.TransitionId)
        {
            if (args.AbortedBeforeEffect || !viewModel.IsAllMailScopeSelected)
                ClearViewportBeforeAllMail();
            else
                viewportBeforeAllMailPendingTransitionId = 0;
        }
        else if (viewportBeforeAllMail is not null && !viewModel.IsAllMailScopeSelected)
            ClearViewportBeforeAllMail();

        if (!args.Restore || viewport is null || owner is null ||
            !OwnsMailListViewport(owner))
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!OwnsMailListViewport(owner)) return;
            RestoreMailListViewport(viewport, owner);
            // Scroll/focus callbacks may synchronously admit another view.
            if (OwnsMailListViewport(owner) && !viewModel.IsAllMailScopeSelected)
                ClearViewportBeforeAllMail();
        }, DispatcherPriority.Loaded);
    }

    private MailListViewportSnapshot? CaptureMailListViewport()
    {
        if (FindVisualControl<ListBox>("ConversationMessageList") is not { } list)
            return null;
        var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as InputElement;
        var listFocused = focused is not null &&
            (ReferenceEquals(focused, list) || list.IsVisualAncestorOf(focused));
        MessageRowViewModel? anchor = null;
        var anchorY = 0d;
        if (scroll is not null)
        {
            var nearestY = double.PositiveInfinity;
            foreach (var container in list.GetRealizedContainers())
            {
                if (container is not ListBoxItem item ||
                    list.ItemFromContainer(item) is not MessageRowViewModel row ||
                    item.TranslatePoint(new Point(0, 0), scroll) is not { } point ||
                    point.Y + item.Bounds.Height <= 0 || point.Y >= scroll.Viewport.Height)
                    continue;
                if (point.Y < nearestY)
                {
                    nearestY = point.Y;
                    anchor = row;
                    anchorY = point.Y;
                }
            }
        }

        return new MailListViewportSnapshot(
            anchor?.AccountId, anchor?.Id, anchorY, scroll?.Offset.Y ?? 0,
            focused is null ? null : new WeakReference<InputElement>(focused), listFocused);
    }

    private void RestoreMailListViewport(
        MailListViewportSnapshot snapshot,
        MailListViewportRestore owner)
    {
        if (!OwnsMailListViewport(owner) ||
            FindVisualControl<ListBox>("ConversationMessageList") is not { } list)
            return;
        var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var anchorIndex = -1;
        for (var index = 0; index < list.ItemCount; index++)
        {
            if (!OwnsMailListViewport(owner)) return;
            if (list.Items[index] is MessageRowViewModel row &&
                string.Equals(row.AccountId, snapshot.AnchorAccountId, StringComparison.Ordinal) &&
                string.Equals(row.Id, snapshot.AnchorMessageId, StringComparison.Ordinal))
            {
                anchorIndex = index;
                break;
            }
        }

        if (!OwnsMailListViewport(owner)) return;
        if (anchorIndex >= 0)
            list.ScrollIntoView(anchorIndex);
        else if (list.SelectedItem is MessageRowViewModel selected)
            list.ScrollIntoView(selected);
        else if (scroll is not null)
            scroll.Offset = new Vector(scroll.Offset.X, Math.Clamp(snapshot.OffsetY, 0,
                Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height)));
        if (!OwnsMailListViewport(owner)) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (scroll is null || !OwnsMailListViewport(owner) ||
                FindVisualControl<ListBox>("ConversationMessageList") is not { } currentList ||
                !ReferenceEquals(list, currentList) ||
                !ReferenceEquals(scroll, list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault()))
                return;
            if (anchorIndex >= 0 && list.ContainerFromIndex(anchorIndex) is { } container &&
                list.ItemFromContainer(container) is MessageRowViewModel anchor &&
                string.Equals(anchor.AccountId, snapshot.AnchorAccountId, StringComparison.Ordinal) &&
                string.Equals(anchor.Id, snapshot.AnchorMessageId, StringComparison.Ordinal) &&
                container.TranslatePoint(new Point(0, 0), scroll) is { } point)
            {
                var adjusted = scroll.Offset.Y + point.Y - snapshot.AnchorY;
                if (!OwnsMailListViewport(owner)) return;
                scroll.Offset = new Vector(scroll.Offset.X,
                    Math.Clamp(adjusted, 0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height)));
            }
            if (!OwnsMailListViewport(owner)) return;
            RestoreMailListFocus(snapshot, list, owner);
        }, DispatcherPriority.Background);
    }

    private void RestoreMailListFocus(
        MailListViewportSnapshot snapshot, ListBox list, MailListViewportRestore owner)
    {
        if (!OwnsMailListViewport(owner)) return;
        var current = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as InputElement;
        InputElement? prior = null;
        snapshot.FocusedElement?.TryGetTarget(out prior);
        if (current is not null && CanRestoreWorkspaceFocus(current) && prior is not null &&
            !ReferenceEquals(current, prior) &&
            !(snapshot.WasListFocused &&
                (ReferenceEquals(current, list) || list.IsVisualAncestorOf(current))))
            return; // The user moved focus outside the mailbox list while it loaded.

        if (snapshot.WasListFocused && CanRestoreWorkspaceFocus(list))
        {
            // Virtualized containers can be reused for different messages. Focus
            // the newly selected identity, never the captured old row control.
            if (list.SelectedItem is { } selected && list.ContainerFromItem(selected) is InputElement row &&
                CanRestoreWorkspaceFocus(row))
            {
                if (OwnsMailListViewport(owner)) row.Focus(NavigationMethod.Tab);
            }
            else if (OwnsMailListViewport(owner))
                list.Focus(NavigationMethod.Tab);
            return;
        }
        if (prior is not null && CanRestoreWorkspaceFocus(prior) && OwnsMailListViewport(owner))
            prior.Focus(NavigationMethod.Tab);
    }
}
