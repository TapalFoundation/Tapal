using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Innvt.Framework.Avalonia.Presentation;

namespace Tapal.App.Views;

/// <summary>
/// Reserves only the part of a docked input pane that overlaps the composer while
/// delegating shared <see cref="TopLevel.InputPane"/> subscription and generation-fenced
/// reveal coordination (<c>R103</c>) to Framework's <see cref="KeyboardViewportReflowHelper"/>.
/// </summary>
public sealed class KeyboardAwareComposerHost : Border
{
    public static readonly DirectProperty<KeyboardAwareComposerHost, double> AvailableComposerHeightProperty =
        AvaloniaProperty.RegisterDirect<KeyboardAwareComposerHost, double>(nameof(AvailableComposerHeight),
            host => host.AvailableComposerHeight);

    private readonly KeyboardViewportReflowHelper _reflowHelper = new();
    private TopLevel? topLevel;
    private IInputPane? inputPane;
    private bool bringIntoViewPending;
    private double availableComposerHeight = 650;

    public double AvailableComposerHeight => availableComposerHeight;

    internal double ReflowHelperBottomInset => _reflowHelper.CurrentBottomInset;

    internal bool IsInputPaneSubscribed => _reflowHelper.IsSubscribedToInputPane;

    public KeyboardAwareComposerHost()
    {
        ClipToBounds = true;
        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;
        AddHandler(GotFocusEvent, OnComposerGotFocus, RoutingStrategies.Bubble);
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs args)
    {
        topLevel = TopLevel.GetTopLevel(this);
        inputPane = topLevel?.InputPane;
        _reflowHelper.Attach(this, OnReflowBottomInsetChanged);

        LayoutUpdated += OnHostLayoutUpdated;
        UpdateOcclusion();
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs args)
    {
        _reflowHelper.Detach();
        LayoutUpdated -= OnHostLayoutUpdated;
        inputPane = null;
        topLevel = null;
        Padding = default;
    }

    private void OnReflowBottomInsetChanged(double _)
    {
        UpdateOcclusion();
        QueueFocusedInputIntoView();
    }

    internal double ApplyInputPaneStateForTest(InputPaneState state, Rect occludedRect)
    {
        _reflowHelper.ApplyInputPaneState(state, occludedRect);
        return UpdateOcclusionWithState(state, occludedRect);
    }

    private void OnHostLayoutUpdated(object? sender, EventArgs args) => UpdateOcclusion();

    private void OnComposerGotFocus(object? sender, FocusChangedEventArgs args)
    {
        _reflowHelper.ScheduleFocusedDescendantReveal();
        QueueFocusedInputIntoView();
    }

    private void UpdateOcclusion()
    {
        if (inputPane is not null)
        {
            UpdateOcclusionWithState(inputPane.State, inputPane.OccludedRect);
            return;
        }

        UpdateOcclusionWithState(InputPaneState.Closed, default);
    }

    private double UpdateOcclusionWithState(InputPaneState state, Rect occludedRect)
    {
        var inset = 0d;
        if (IsEffectivelyVisible && topLevel is not null &&
            this.TranslatePoint(default, topLevel) is { } origin)
        {
            // UIKit reports logical points. Bounds already exclude any native resize;
            // intersect with our unpadded bounds so safe-area gaps aren't counted twice.
            // Keep Tapal's docked-only floating keyboard filter alongside Framework's reflow helper.
            var dockedInset = CalculateBottomInset(new Rect(origin, Bounds.Size), topLevel.Bounds.Size,
                state, occludedRect);
            var frameworkOverlap = KeyboardViewportReflowHelper.ComputeBottomOcclusionInset(
                this, topLevel, state, occludedRect);
            inset = dockedInset > 0d && frameworkOverlap > 0d
                ? Math.Min(dockedInset, frameworkOverlap)
                : dockedInset;
        }

        if (Math.Abs(Padding.Bottom - inset) > 0.1)
        {
            Padding = new Thickness(0, 0, 0, inset);
            _reflowHelper.ScheduleFocusedDescendantReveal();
            QueueFocusedInputIntoView();
        }

        // Desktop/tablet has an explicit 650-unit composer Height. MaxHeight must
        // also constrain that branch when a keyboard or short window leaves less room.
        var composer = this.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(control => control.Classes.Contains("FloatingComposer"));
        var verticalMargin = composer is null ? 0 : composer.Margin.Top + composer.Margin.Bottom;
        SetAndRaise(AvailableComposerHeightProperty, ref availableComposerHeight,
            CalculateComposerHeight(Bounds.Height, inset, verticalMargin));
        return inset;
    }

    public static double CalculateComposerHeight(double hostHeight, double inset, double verticalMargin) =>
        Math.Clamp(hostHeight - inset - verticalMargin, 0, 650);

    public static double CalculateBottomInset(Rect viewport, Size topLevelSize, InputPaneState state, Rect occludedRect)
    {
        if (state != InputPaneState.Open || viewport.Width <= 0 || viewport.Height <= 0 ||
            !double.IsFinite(viewport.Bottom) || !double.IsFinite(topLevelSize.Height) ||
            occludedRect.Width <= 0 || occludedRect.Height <= 0 ||
            !double.IsFinite(occludedRect.Top) || !double.IsFinite(occludedRect.Bottom) ||
            // A floating keyboard must not consume the full-width editing viewport.
            occludedRect.Left > 1 || occludedRect.Right < topLevelSize.Width - 1 ||
            occludedRect.Bottom < topLevelSize.Height - 1)
        {
            return 0;
        }

        return Math.Clamp(viewport.Bottom - occludedRect.Top, 0, viewport.Height);
    }

    private void QueueFocusedInputIntoView()
    {
        if (bringIntoViewPending)
        {
            return;
        }

        bringIntoViewPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            bringIntoViewPending = false;
            if (topLevel?.FocusManager?.GetFocusedElement() is not Control focused ||
                !IsEffectivelyVisible || !this.IsVisualAncestorOf(focused))
            {
                return;
            }

            if (focused is TextBox textBox &&
                textBox.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault() is { } presenter)
            {
                // Scroll the caret, not the entire multiline body, without changing selection.
                presenter.BringIntoView(presenter.TextLayout.HitTestTextPosition(textBox.CaretIndex));
            }
            else
            {
                focused.BringIntoView();
            }
        }, DispatcherPriority.Loaded);
    }
}
