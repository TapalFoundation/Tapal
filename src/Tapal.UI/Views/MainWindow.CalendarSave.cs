using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Calendar;

namespace Tapal.App.Views;

public partial class MainWindow
{
    private async void OnSaveCalendarEventCopyClicked(object? sender, RoutedEventArgs e) =>
        await SaveCalendarCopyAsync(CalendarExportDocumentKind.Publish, CalendarInviteResponse.Accept, sender);

    private async void OnSaveCalendarAcceptReplyClicked(object? sender, RoutedEventArgs e) =>
        await SaveCalendarCopyAsync(CalendarExportDocumentKind.Reply, CalendarInviteResponse.Accept, sender);

    private async void OnSaveCalendarTentativeReplyClicked(object? sender, RoutedEventArgs e) =>
        await SaveCalendarCopyAsync(CalendarExportDocumentKind.Reply, CalendarInviteResponse.Tentative, sender);

    private async void OnSaveCalendarDeclineReplyClicked(object? sender, RoutedEventArgs e) =>
        await SaveCalendarCopyAsync(CalendarExportDocumentKind.Reply, CalendarInviteResponse.Decline, sender);

    private async Task SaveCalendarCopyAsync(CalendarExportDocumentKind kind,
        CalendarInviteResponse response, object? sender)
    {
        if (isSavingCalendarCopy || !isAttached || DataContext is not MainWindowViewModel viewModel) return;
        var attachmentGeneration = startupAttachmentGeneration;
        var contextChanged = false;
        void ObserveDataContextChange(object? sender, EventArgs args) => contextChanged = true;
        DataContextChanged += ObserveDataContextChange;
        bool IsCurrentView() => isAttached &&
            startupAttachmentGeneration == attachmentGeneration &&
            !contextChanged &&
            ReferenceEquals(DataContext, viewModel);
        isSavingCalendarCopy = true;
        var button = sender as Button;
        object? originalContent = null;
        var buttonContentCaptured = false;
        var outcome = CalendarSaveOutcome.Failed;
        string? operationId = null;
        var writeStarted = false;
        try
        {
            if (button is not null)
            {
                originalContent = button.Content;
                buttonContentCaptured = true;
                button.SetCurrentValue(IsEnabledProperty, false);
                button.Content = "Saving copy…";
            }

            // Capture the complete file before native UI can outlive the event selection.
            using var document = await viewModel.CaptureCalendarSaveDocumentAsync(
                kind, response, CancellationToken.None);
            if (document is null) return;
            operationId = document.SourceOperationId;
            if (!IsCurrentView())
            {
                outcome = CalendarSaveOutcome.Cancelled;
                return;
            }

            var storageProvider = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storageProvider is null || !storageProvider.CanSave)
            {
                outcome = CalendarSaveOutcome.Unavailable;
                return;
            }

            using var destination = await storageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = kind == CalendarExportDocumentKind.Reply ? "Save calendar reply copy" : "Save calendar event copy",
                SuggestedFileName = document.SuggestedFileName,
                DefaultExtension = "ics",
                ShowOverwritePrompt = true,
                FileTypeChoices = [new FilePickerFileType("iCalendar file (.ics)")
                {
                    Patterns = ["*.ics"],
                    MimeTypes = ["text/calendar"]
                }]
            });
            if (destination is null)
            {
                outcome = CalendarSaveOutcome.Cancelled;
                return;
            }
            // A native picker can outlive this attachment to the visual tree or
            // the ViewModel it opened for. Dispose its grant without writing.
            if (!IsCurrentView())
            {
                outcome = CalendarSaveOutcome.Cancelled;
                return;
            }

            // OpenWriteAsync may create or replace a user-selected destination.
            // A later failure must be reported as possibly partial, never undone.
            writeStarted = true;
            await using (var output = await destination.OpenWriteAsync())
            {
                if (!IsCurrentView()) return;
                if (output.CanSeek)
                {
                    output.SetLength(0);
                    output.Position = 0;
                }
                if (!IsCurrentView()) return;
                await document.WriteAsync(output, CancellationToken.None);
                if (!IsCurrentView()) return;
                await output.FlushAsync(CancellationToken.None);
            }
            if (!IsCurrentView()) return;
            // OpenWriteAsync does not promise truncation for every provider.
            // Confirm the exact complete bytes, including EOF, through the grant.
            await using (var verification = await destination.OpenReadAsync())
            {
                if (verification.CanSeek) verification.Position = 0;
                if (!await document.MatchesAsync(verification, CancellationToken.None)) return;
            }
            if (!IsCurrentView()) return;
            outcome = CalendarSaveOutcome.Saved;
        }
        catch (OperationCanceledException)
        {
            // A cancellation after picker selection may leave a partial file.
            outcome = writeStarted ? CalendarSaveOutcome.Failed : CalendarSaveOutcome.Cancelled;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Debug.WriteLine($"Calendar save held: {exception.GetType().Name}");
            outcome = CalendarSaveOutcome.Failed;
        }
        finally
        {
            DataContextChanged -= ObserveDataContextChange;
            try
            {
                if (button is not null)
                {
                    try { if (buttonContentCaptured) button.Content = originalContent; }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        Debug.WriteLine($"Calendar save button content restoration failed: {exception.GetType().Name}");
                    }
                    try
                    {
                        var currentViewModel = DataContext as MainWindowViewModel;
                        button.SetCurrentValue(IsEnabledProperty,
                            currentViewModel is not null &&
                            (kind == CalendarExportDocumentKind.Reply
                                ? currentViewModel.CanExportCalendarRsvpReply
                                : currentViewModel.CanExportSelectedCalendarInvite));
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        Debug.WriteLine($"Calendar save button enablement restoration failed: {exception.GetType().Name}");
                    }
                }
                if (operationId is not null)
                {
                    try { viewModel.ReportCalendarSaveResult(outcome, operationId); }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        Debug.WriteLine($"Calendar save status presentation failed: {exception.GetType().Name}");
                    }
                }
            }
            finally
            {
                isSavingCalendarCopy = false;
            }
        }
    }
}
