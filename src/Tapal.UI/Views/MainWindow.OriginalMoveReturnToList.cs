using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Tapal.App.ViewModels;

namespace Tapal.App.Views;

public partial class MainWindow
{
    private long originalMoveHostInputRevision;
    private long originalMoveHostContextRevision;
    private long originalMoveHostSelectionInputRevision;
    private WeakReference<KeyEventArgs>? originalMoveHandledKeyEvent;

    private bool IsOriginalMoveListInput(object? source) =>
        source is Avalonia.Visual visual &&
        FindVisualControl<ListBox>("ConversationMessageList") is { } list &&
        (ReferenceEquals(list, visual) || list.IsVisualAncestorOf(visual));

    private void ObserveOriginalMoveHostInput(object? source)
    {
        ++originalMoveHostInputRevision;
        try
        {
            if (IsOriginalMoveListInput(source))
                ++originalMoveHostSelectionInputRevision;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // A failed optional observer must not break unrelated keyboard or
            // pointer handling. It conservatively revokes an entered page.
            ++originalMoveHostSelectionInputRevision;
        }
    }

    private void OnOriginalMoveHostPointerIntent(object? sender, PointerPressedEventArgs e)
        => ObserveOriginalMoveHostInput(e.Source);

    private void OnOriginalMoveHostKeyIntent(object? sender, KeyEventArgs e)
    {
        // Only the exact event already stamped by the earlier original
        // command handler is the initiating input. Other handled matching
        // events still count as newer raw intent.
        if (originalMoveHandledKeyEvent?.TryGetTarget(out var initiating) == true &&
            ReferenceEquals(initiating, e))
        {
            originalMoveHandledKeyEvent = null;
            return;
        }
        originalMoveHandledKeyEvent = null;
        ObserveOriginalMoveHostInput(e.Source);
    }

    private void ObserveOriginalMoveHostActionKeyInput()
    {
        // A new original action request revokes the old selected-row page
        // decision even if the ListBox is held and the command cannot enter.
        ++originalMoveHostInputRevision;
        ++originalMoveHostSelectionInputRevision;
    }

    private void OnOriginalMoveHostFocusIntent(object? sender, FocusChangedEventArgs e) =>
        ++originalMoveHostInputRevision;

    private void OnOriginalMoveReturnToListCapture(
        object? sender,
        MainWindowViewModel.OriginalMoveReturnToListCaptureEventArgs args)
    {
        if (!Dispatcher.UIThread.CheckAccess() || !isAttached ||
            sender is not MainWindowViewModel viewModel ||
            !ReferenceEquals(DataContext, viewModel) ||
            currentAttachment is not { } attachment ||
            !ReferenceEquals(attachment.Owner, viewModel) ||
            FindVisualControl<ListBox>("ConversationMessageList") is not { } list)
            return;
        var generation = startupAttachmentGeneration;
        var context = originalMoveHostContextRevision;
        var input = originalMoveHostInputRevision;
        var selectionInput = originalMoveHostSelectionInputRevision;
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        // Producer continuations may execute off actor. This exact revision
        // witness has no Avalonia reads; the actor predicate below verifies
        // DataContext, attachment, and ListBox identity at publication.
        bool SourceCurrent() =>
            generation == Volatile.Read(ref startupAttachmentGeneration) &&
            context == Volatile.Read(ref originalMoveHostContextRevision) &&
            selectionInput == Volatile.Read(ref originalMoveHostSelectionInputRevision);
        bool OwnsContext() => Dispatcher.UIThread.CheckAccess() && isAttached &&
            ReferenceEquals(currentAttachment, attachment) &&
            generation == startupAttachmentGeneration &&
            context == originalMoveHostContextRevision &&
            ReferenceEquals(DataContext, viewModel) &&
            ReferenceEquals(FindVisualControl<ListBox>("ConversationMessageList"), list);
        bool OwnsSelectionInput() => OwnsContext() &&
            selectionInput == originalMoveHostSelectionInputRevision;
        bool OwnsInput() => OwnsContext() &&
            input == originalMoveHostInputRevision &&
            (ReferenceEquals(
                 TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement(), focused) ||
             TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is null);
        args.Witness = new MainWindowViewModel.OriginalMoveReturnToListHostWitness(
            SourceCurrent, OwnsSelectionInput, OwnsInput,
            () => OwnsInput() && CanRestoreWorkspaceFocus(list) &&
                list.Focus(NavigationMethod.Tab));
    }
}
