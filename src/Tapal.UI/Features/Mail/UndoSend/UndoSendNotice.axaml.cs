using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Innvt.Framework.Avalonia.Presentation;
using Innvt.Framework.Core.Lifetime;
using System.ComponentModel;
using Tapal.App.ViewModels;

namespace Tapal.App.Views;

/// <summary>
/// Acknowledges this item's usable UI surface, not merely its presence in a collection.
/// Rendering/activation signals cannot prove human perception or OS-level occlusion.
/// </summary>
public partial class UndoSendNotice : UserControl
{
    private readonly List<Visual> observedAncestors = [];
    private readonly PresentationSubscriptions ancestorSubscriptions = new();
    private readonly PresentationVisit undoButtonVisit = new();
    private bool undoButtonAttached;
    private Button? undoButton;
    private UndoSendItemViewModel? item;
    private TopLevel? topLevel;
    private Window? window;
    private IInputPane? inputPane;
    private Rect effectiveViewport;
    private bool hasViewport;
    private bool attached;
    private bool hasLayout;
    private bool hasRendered;
    private bool framePending;
    private bool reportedPresented;
    private bool acknowledgementNeeded = true;
    private int attachmentGeneration;
    private (string Detail, bool CanUndo, bool CanResume)? observedItemState;

    public UndoSendNotice()
    {
        InitializeComponent();
        undoButton = this.FindControl<Button>("UndoSendButton");
        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;
        // Public property routes cover this view; the named button's current
        // visual path is acquired by its public attachment events below.
        PropertyChanged += OnSurfacePropertyChanged;
        EffectiveViewportChanged += OnViewportChanged;
        LayoutUpdated += OnLayoutUpdated;
        if (undoButton is not null)
        {
            undoButton.PropertyChanged += OnSurfacePropertyChanged;
            undoButton.AttachedToVisualTree += OnUndoButtonAttached;
            undoButton.DetachedFromVisualTree += OnUndoButtonDetached;
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        WithdrawPresentation(force: true);
        if (item is not null) item.PropertyChanged -= OnItemPropertyChanged;
        base.OnDataContextChanged(e);
        item = DataContext as UndoSendItemViewModel;
        observedItemState = null;
        if (attached && item is not null) item.PropertyChanged += OnItemPropertyChanged;
        acknowledgementNeeded = true;
        hasRendered = false;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        hasRendered = true;
        QueuePresentationFrame();
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        attached = true;
        if (item is not null) item.PropertyChanged += OnItemPropertyChanged;
        attachmentGeneration++;
        hasLayout = hasRendered = hasViewport = false;
        topLevel = TopLevel.GetTopLevel(this);
        window = topLevel as Window;
        inputPane = topLevel?.InputPane;
        if (inputPane is not null) inputPane.StateChanged += OnInputPaneChanged;
        if (window is not null)
        {
            window.Activated += OnWindowActivated;
            window.Deactivated += OnWindowDeactivated;
        }
        AcquireUndoButtonPath();
        InvalidateVisual();
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        attached = false;
        undoButtonAttached = false;
        undoButtonVisit.Leave();
        attachmentGeneration++;
        framePending = false;
        WithdrawPresentation(force: true);
        if (item is not null) item.PropertyChanged -= OnItemPropertyChanged;
        if (inputPane is not null) inputPane.StateChanged -= OnInputPaneChanged;
        if (window is not null)
        {
            window.Activated -= OnWindowActivated;
            window.Deactivated -= OnWindowDeactivated;
        }
        var cleanup = new PresentationCleanup();
        ancestorSubscriptions.Clear(cleanup);
        if (!ancestorSubscriptions.IsCleanupHeld) observedAncestors.Clear();
        inputPane = null;
        window = null;
        topLevel = null;
        hasLayout = hasRendered = hasViewport = false;
        cleanup.ThrowIfFailed();
    }

    private void OnWindowActivated(object? sender, EventArgs e) => QueuePresentationFrame();
    private void OnWindowDeactivated(object? sender, EventArgs e) => WithdrawPresentation(force: true);
    private void OnUndoButtonAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (!attached || !ReferenceEquals(sender, undoButton)) return;
        hasRendered = false;
        framePending = false;
        AcquireUndoButtonPath();
        InvalidateVisual();
    }

    private void OnUndoButtonDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (!ReferenceEquals(sender, undoButton)) return;
        hasRendered = false;
        CloseUndoButtonPath();
    }

    private void CloseUndoButtonPath(bool forceWithdrawal = true)
    {
        // Deny positive acknowledgement before cancellation/removal. A failed
        // remover remains held; ordinary attachment never retries it silently.
        undoButtonAttached = false;
        undoButtonVisit.Leave();
        framePending = false;
        var cleanup = new PresentationCleanup();
        ancestorSubscriptions.Clear(cleanup);
        if (!ancestorSubscriptions.IsCleanupHeld) observedAncestors.Clear();
        cleanup.Attempt(() => WithdrawPresentation(force: forceWithdrawal));
        cleanup.ThrowIfFailed();
    }

    private void AcquireUndoButtonPath()
    {
        var generation = attachmentGeneration;
        var host = topLevel;
        var button = undoButton;
        // Acquiring the first path must preserve the prepared initial window.
        // An already-acknowledged older path still withdraws before replacement.
        CloseUndoButtonPath(forceWithdrawal: false);
        // A nested detach/attach or completed nested acquisition owns its path.
        if (!attached || generation != attachmentGeneration || undoButtonAttached ||
            ancestorSubscriptions.IsCleanupHeld || host is null || button is null ||
            !ReferenceEquals(host, topLevel) || !ReferenceEquals(button, undoButton) ||
            !button.IsAttachedToVisualTree() || !this.IsVisualAncestorOf(button) ||
            !ReferenceEquals(TopLevel.GetTopLevel(button), host)) return;
        ancestorSubscriptions.Begin();
        try
        {
            // This existing product bank now includes the actual inner template
            // containers as well as the external host path. The view and button
            // themselves keep their constructor-owned public property handlers.
            foreach (var ancestor in button.GetVisualAncestors())
            {
                if (ReferenceEquals(ancestor, this)) continue;
                var observed = ancestor;
                observedAncestors.Add(observed);
                if (!ancestorSubscriptions.TryAdd(
                    () => observed.PropertyChanged += OnSurfacePropertyChanged,
                    () => observed.PropertyChanged -= OnSurfacePropertyChanged)) return;
            }
            undoButtonVisit.Enter();
            undoButtonAttached = true;
        }
        catch (Exception error)
        {
            var cleanup = new PresentationCleanup(error);
            ancestorSubscriptions.Clear(cleanup);
            if (!ancestorSubscriptions.IsCleanupHeld) observedAncestors.Clear();
            cleanup.ThrowIfFailed();
            throw;
        }
    }

    private void OnInputPaneChanged(object? sender, InputPaneStateEventArgs e) => ReconsiderPresentation();

    private void OnSurfacePropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.Sender) || sender is not Visual source ||
            (!ReferenceEquals(source, this) && !ReferenceEquals(source, undoButton) &&
             !observedAncestors.Contains(source))) return;
        // A reported loss cannot certify continuous usability even if another
        // notification has already made the same current path visible again.
        if (e.Property == IsVisibleProperty &&
            (e.NewValue is false || !IsEffectivelyVisible || undoButton is { IsEffectivelyVisible: false }))
            WithdrawPresentation(force: true);
        if ((e.Property == IsEnabledProperty || e.Property == IsEffectivelyEnabledProperty) &&
            (!IsEffectivelyEnabled || undoButton is { IsEffectivelyEnabled: false }))
            WithdrawPresentation(force: true);
        if (e.Property == IsVisibleProperty || e.Property == VisualParentProperty ||
            e.Property == IsEnabledProperty ||
            e.Property == IsEffectivelyEnabledProperty || e.Property == IsHitTestVisibleProperty ||
            e.Property == OpacityProperty || e.Property == BoundsProperty ||
            e.Property == ClipProperty || e.Property == ClipToBoundsProperty ||
            e.Property == Window.WindowStateProperty || e.Property == WindowBase.IsActiveProperty)
            ReconsiderPresentation();
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (item is null || e.PropertyName is not (nameof(UndoSendItemViewModel.Detail) or
            nameof(UndoSendItemViewModel.CanUndo) or nameof(UndoSendItemViewModel.CanResume))) return;
        var current = (item.Detail, item.CanUndo, item.CanResume);
        if (observedItemState == current) return;
        observedItemState = current;
        acknowledgementNeeded = true;
        // Resume changes the item's presentation generation while the view stays attached.
        // Wait for the resulting content to render before acknowledging that new state.
        hasRendered = false;
        InvalidateVisual();
        ReconsiderPresentation();
    }

    private void OnViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        effectiveViewport = e.EffectiveViewport;
        hasViewport = true;
        ReconsiderPresentation();
    }

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        hasLayout = true;
        ReconsiderPresentation();
    }

    private void ReconsiderPresentation()
    {
        // Loss is synchronous; gaining a usable surface requires a later frame.
        if (!IsSurfaceUsable()) WithdrawPresentation(force: item?.ResumeCommand.IsRunning == true);
        QueuePresentationFrame();
    }

    private void QueuePresentationFrame()
    {
        if (!attached || !undoButtonAttached || topLevel is null || framePending || !hasLayout || !hasRendered) return;
        framePending = true;
        var generation = attachmentGeneration;
        var buttonVisit = undoButtonVisit.Capture();
        topLevel.RequestAnimationFrame(_ =>
        {
            if (generation != attachmentGeneration || !undoButtonVisit.IsCurrent(buttonVisit)) return;
            framePending = false;
            if (!IsSurfaceUsable())
            {
                WithdrawPresentation();
                return;
            }
            // A countdown text update awaits its next render but does not hide
            // the existing usable action. Delay a fresh acknowledgement without
            // treating that ordinary redraw as suspension of the current window.
            if (!hasLayout || !hasRendered) return;
            if (!reportedPresented || acknowledgementNeeded)
            {
                reportedPresented = true;
                acknowledgementNeeded = false;
                item?.UpdatePresentation(true);
            }
            // Recheck hit-testing during an active interval. Paused items do not
            // keep requesting frames; Resume/property/layout changes rearm them.
            if (item is { CanUndo: true, CanResume: false } && !item.PendingWindowTask.IsCompleted)
                QueuePresentationFrame();
        });
    }

    private bool IsSurfaceUsable()
    {
        if (!attached || !undoButtonAttached || ancestorSubscriptions.IsCleanupHeld || !hasLayout || !hasViewport || topLevel is null || item is not { CanUndo: true } ||
            undoButton is null || !IsEffectivelyVisible || !IsEffectivelyEnabled ||
            !undoButton.IsEffectivelyVisible || !undoButton.IsEffectivelyEnabled ||
            !undoButton.IsHitTestVisible || !undoButton.Focusable || !undoButton.IsTabStop ||
            !item.UndoCommand.CanExecute(null) || Bounds.Width < 100 || Bounds.Height < 36 ||
            undoButton.Bounds.Width < 80 || undoButton.Bounds.Height < 32 ||
            !effectiveViewport.Contains(new Rect(Bounds.Size))) return false;
        if (!ReferenceEquals(TopLevel.GetTopLevel(this), topLevel) ||
            !ReferenceEquals(TopLevel.GetTopLevel(undoButton), topLevel) ||
            !this.IsVisualAncestorOf(undoButton) ||
            !undoButton.GetVisualAncestors().Where(ancestor => !ReferenceEquals(ancestor, this))
                .SequenceEqual(observedAncestors)) return false;
        if (window is not null && (!window.IsActive || window.WindowState == WindowState.Minimized)) return false;
        if (Opacity < 1 || observedAncestors.Any(ancestor => ancestor.Opacity < 1 ||
            !ancestor.IsVisible || ancestor is InputElement { IsHitTestVisible: false })) return false;
        if (this.TranslatePoint(default, topLevel) is not { } origin) return false;
        var surface = new Rect(origin, Bounds.Size);
        if (!new Rect(topLevel.Bounds.Size).Contains(surface)) return false;
        if (inputPane is { State: InputPaneState.Open } &&
            surface.Intersect(inputPane.OccludedRect) is { Width: > 0, Height: > 0 }) return false;
        // Reject an in-app overlay covering the action. Native/OS occlusion is
        // bounded by the platform's activation/suspension signals, not inferred.
        var size = undoButton.Bounds.Size;
        Point[] points = [new(3, 3), new(size.Width - 3, 3), new(3, size.Height - 3),
            new(size.Width - 3, size.Height - 3), new(size.Width / 2, size.Height / 2)];
        foreach (var point in points)
        {
            if (undoButton.TranslatePoint(point, topLevel) is not { } target ||
                topLevel.InputHitTest(target) is not Visual hit ||
                !(ReferenceEquals(hit, undoButton) || undoButton.IsVisualAncestorOf(hit))) return false;
        }
        return true;
    }

    private void WithdrawPresentation(bool force = false)
    {
        if (!reportedPresented && !force) return;
        reportedPresented = false;
        acknowledgementNeeded = true;
        item?.UpdatePresentation(false);
    }
}
