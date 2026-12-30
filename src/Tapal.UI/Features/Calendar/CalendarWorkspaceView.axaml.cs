// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Innvt.Framework.Modules.Calendar;
using Tapal.App.ViewModels;

namespace Tapal.App.Views;

/// <summary>Original product templates and native Save forwarding; CalendarView owns rendering and cleanup.</summary>
public sealed partial class CalendarWorkspaceView : UserControl
{
    private readonly CalendarPresentationTemplates templates;
    private readonly CalendarView calendar;
    private bool ready;
    private bool attached;

    public CalendarWorkspaceView()
    {
        AvaloniaXamlLoader.Load(this);
        calendar = this.FindControl<CalendarView>("CalendarPresentation")!;
        var compactEntry = (IDataTemplate)Resources["CalendarMonthEntry"]!;
        templates = new((IDataTemplate)Resources["CalendarAgendaEntry"]!, compactEntry,
            (IDataTemplate)Resources["CalendarState"]!, compactEntry);
        ready = true;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (ready && attached && change.Property == DataContextProperty) PublishTemplates();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        attached = true;
        PublishTemplates();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        attached = false;
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>Explicit presentation repair only; does not query calendars or replay a business command.</summary>
    public void RefreshCalendarWorkspacePresentation()
    {
        Dispatcher.UIThread.VerifyAccess();
        calendar.RefreshPresentation();
        if (attached) PublishTemplates();
    }

    private void PublishTemplates()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (DataContext is MainWindowViewModel owner && owner.IsCalendarWorkspaceVisible)
            owner.SetCalendarWorkspaceTemplates(templates);
    }

    private bool TryGetCalendarJumpInput(object? sender, out MainWindowViewModel owner,
        out CalendarDateJumpProposal input, out CalendarDatePicker picker)
    {
        owner = null!; input = null!; picker = null!;
        if (!attached || sender is not CalendarDatePicker actual ||
            !ReferenceEquals(actual, this.FindControl<CalendarDatePicker>("CalendarJumpDatePicker")) ||
            DataContext is not MainWindowViewModel actualOwner || !actualOwner.IsCalendarWorkspaceVisible ||
            actual.DataContext is not CalendarDateJumpProposal actualInput ||
            !ReferenceEquals(actualInput, actualOwner.CalendarWorkspaceDateJump)) return false;
        owner = actualOwner; input = actualInput; picker = actual;
        return true;
    }

    private void OnCalendarJumpDateInputContextChanged(object? sender, EventArgs e)
    {
        if (!TryGetCalendarJumpInput(sender, out var owner, out var input, out var picker)) return;
        bool Current() => attached && ReferenceEquals(DataContext, owner) && owner.IsCalendarWorkspaceVisible &&
            ReferenceEquals(picker.DataContext, input) &&
            ReferenceEquals(picker, this.FindControl<CalendarDatePicker>("CalendarJumpDatePicker"));
        input.BindNativePicker(picker, Current);
    }

    private void OnCalendarJumpDateInputPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == CalendarDatePicker.TextProperty &&
            TryGetCalendarJumpInput(sender, out _, out var input, out var picker)) input.ObserveNativeText(picker);
    }

    private void OnCalendarJumpDateSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count == 1 && e.AddedItems[0] is DateTime selected &&
            TryGetCalendarJumpInput(sender, out _, out var input, out var picker)) input.AcceptNativeSelection(picker, selected);
    }

    private void OnCalendarJumpDateValidationError(object? sender, CalendarDatePickerDateValidationErrorEventArgs e)
    {
        if (TryGetCalendarJumpInput(sender, out _, out var input, out var picker)) input.RefuseNativeInput(picker, e.Text);
    }

    private void OnCalendarJumpGoClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || !ReferenceEquals(button, this.FindControl<Button>("CalendarJumpGoButton")) ||
            !TryGetCalendarJumpInput(this.FindControl<CalendarDatePicker>("CalendarJumpDatePicker"),
                out var owner, out var input, out _) || !ReferenceEquals(button.DataContext, input) || !input.CanRequestGo) return;
        var revision = input.Revision;
        // Explicit Go transfers focus to its button so the original picker can
        // finish native text parsing. No ordinary navigation focuses the input.
        if (!button.Focus() || input.Revision != revision || !attached || !ReferenceEquals(DataContext, owner) ||
            !ReferenceEquals(input, owner.CalendarWorkspaceDateJump) || !ReferenceEquals(button.DataContext, input) ||
            !owner.JumpCalendarWorkspaceDateCommand.CanExecute(input)) return;
        owner.JumpCalendarWorkspaceDateCommand.Execute(input);
    }

    private void OnNewCalendarClicked(object? sender, RoutedEventArgs e) =>
        this.FindControl<Expander>("CalendarTools")?.SetCurrentValue(Expander.IsExpandedProperty, true);

    private void OnCalendarSaveCopyClicked(object? sender, RoutedEventArgs e)
    {
        if (!attached || sender is not Button button || DataContext is not MainWindowViewModel owner ||
            !ReferenceEquals(button.DataContext, owner) || !owner.IsCalendarWorkspaceVisible) return;
        var host = this.GetVisualAncestors().OfType<MainWindow>().FirstOrDefault();
        if (host is not null && ReferenceEquals(host.DataContext, owner)) host.ForwardCalendarWorkspaceSave(button, e);
    }
}
