using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Tapal.App.ViewModels;
using Tapal.Core.Domain;

namespace Tapal.App.Views;

public partial class MainWindow
{
    private async void OnSaveComposerRecoveryCopyClicked(object? sender, RoutedEventArgs e) =>
        await SaveRecoveryCopyAsync(sender, preparedDraft: false);

    private async void OnSavePreparedDraftRecoveryCopyClicked(object? sender, RoutedEventArgs e) =>
        await SaveRecoveryCopyAsync(sender, preparedDraft: true);

    private async void OnPreparedDraftPrivateCopyRequested(object? sender, EventArgs e) =>
        await SaveRecoveryCopyAsync(sender: null, preparedDraft: true);

    private async Task SaveRecoveryCopyAsync(object? sender, bool preparedDraft)
    {
        if (isSavingComposerRecoveryCopy || DataContext is not MainWindowViewModel viewModel ||
            !(preparedDraft ? viewModel.CanExportPreparedDraftRecovery : viewModel.CanExportComposerRecovery)) return;

        isSavingComposerRecoveryCopy = true;
        var writeStarted = false;
        var saved = false;
        string? sourceOperationId = null;
        var button = sender as Button;
        if (button is not null)
        {
            button.SetCurrentValue(IsEnabledProperty, false);
            button.Content = preparedDraft ? "Saving private draft copy…" : "Saving recovery copy…";
        }
        try
        {
            // Capture before showing native UI: later composer/recovery changes must
            // not change the document selected by this explicit export action.
            using var document = preparedDraft
                ? await viewModel.CapturePreparedDraftRecoveryExportAsync(CancellationToken.None)
                : await viewModel.CaptureComposerRecoveryExportAsync(CancellationToken.None);
            if (document is null)
            {
                ReportResult("unavailable");
                return;
            }

            sourceOperationId = document.SourceOperationId;
            var storageProvider = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storageProvider is null || !storageProvider.CanSave)
            {
                ReportResult("unavailable");
                return;
            }

            using var destination = await storageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = preparedDraft ? "Save private original draft copy" : "Save private recovery copy",
                SuggestedFileName = document.SuggestedFileName,
                DefaultExtension = "eml",
                ShowOverwritePrompt = true,
                FileTypeChoices = [new FilePickerFileType("Email message (.eml)")
                {
                    Patterns = ["*.eml"],
                    MimeTypes = ["message/rfc822"]
                }]
            });
            if (destination is null)
            {
                ReportResult("cancelled");
                return;
            }

            // Opening may itself replace/create a destination. From this point a
            // failure, including cancellation, can leave a partial copy behind.
            writeStarted = true;
            await using (var output = await destination.OpenWriteAsync())
            {
                if (output.CanSeek)
                {
                    output.SetLength(0);
                    output.Position = 0;
                }
                await document.WriteAsync(output, CancellationToken.None);
                await output.FlushAsync(CancellationToken.None);
            }
            saved = true;
        }
        catch (OperationCanceledException)
        {
            saved = false;
            ReportResult(writeStarted ? "failed" : "cancelled");
        }
        catch (Exception)
        {
            saved = false;
            // Never expose paths, message content or provider exception text.
            // Do not delete a possibly pre-existing user-selected destination.
            ReportResult("failed");
        }
        finally
        {
            isSavingComposerRecoveryCopy = false;
            if (button is not null)
            {
                button.Content = preparedDraft ? "Save private draft copy" : "Save recovery copy";
                button.SetCurrentValue(IsEnabledProperty,
                    preparedDraft ? viewModel.CanExportPreparedDraftRecovery : viewModel.CanExportComposerRecovery);
            }
        }
        // Both using declarations have finished before recording success.
        if (saved) ReportResult("saved");

        void ReportResult(string outcome)
        {
            if (preparedDraft) viewModel.ReportPreparedDraftRecoveryExportResult(outcome, sourceOperationId);
            else viewModel.ReportComposerRecoveryExportResult(outcome, sourceOperationId);
        }
    }

    private async void OnAttachFilesClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        if (!viewModel.TryCaptureComposerAttachmentIntake(out var ticket))
        {
            viewModel.StatusText = "Attachments cannot be added while the composer is closed or locked.";
            return;
        }

        using var inputAdmission = ticket.Composer?.TryBeginAttachmentInput();
        if (inputAdmission is null) return;
        var viewGeneration = startupAttachmentGeneration;
        bool IsCurrentView() => isAttached &&
            viewGeneration == startupAttachmentGeneration &&
            ReferenceEquals(DataContext, viewModel);
        try
        {
            if (!IsCurrentView())
            {
                viewModel.RecordStoppedComposerAttachmentIntake(0);
                return;
            }
            var storageProvider = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storageProvider is null)
            {
                if (IsCurrentView() && viewModel.IsCurrentComposerAttachmentIntake(ticket))
                    viewModel.StatusText = "Attachment picker is unavailable on this device.";
                else
                    viewModel.RecordStoppedComposerAttachmentIntake(0);
                return;
            }
            if (!IsCurrentView() || !viewModel.IsCurrentComposerAttachmentIntake(ticket))
            {
                viewModel.RecordStoppedComposerAttachmentIntake(0);
                return;
            }

            var files = await storageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Attach files",
                AllowMultiple = true
            });
            // The ticket predates the native picker await. The helper still
            // releases every returned grant when this selection has expired.
            await AddStorageItemsToComposerAsync(viewModel, files, ticket, IsCurrentView);
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentView() && viewModel.IsCurrentComposerAttachmentIntake(ticket))
                viewModel.StatusText = "Attachment selection was canceled. Check the attachment list for earlier additions.";
            else
                viewModel.RecordStoppedComposerAttachmentIntake(0);
        }
        catch (Exception)
        {
            if (IsCurrentView() && viewModel.IsCurrentComposerAttachmentIntake(ticket))
                viewModel.StatusText = "Attachment intake stopped. Check the attachment list before trying again.";
            else
                viewModel.RecordStoppedComposerAttachmentIntake(0);
        }
    }

    private async void OnMailImportSourcePickerRequested(
        object? sender,
        MailImportSourcePickerRequestedEventArgs e)
    {
        if (sender is not MainWindowViewModel viewModel)
        {
            return;
        }

        var viewGeneration = startupAttachmentGeneration;
        bool IsCurrentView() => isAttached &&
            viewGeneration == startupAttachmentGeneration &&
            ReferenceEquals(DataContext, viewModel);
        bool IsCurrentSelection() => IsCurrentView() &&
            viewModel.IsCurrentMailImportPickerTicket(e.PickerGeneration, e.SourceGeneration);

        var storageProvider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storageProvider is null)
        {
            if (IsCurrentSelection()) viewModel.ReportMailImportPickerNotice(
                MailImportPickerNotice.Unavailable, e.Kind, e.Presentation);
            return;
        }

        IReadOnlyList<IStorageItem>? items = null;
        IStorageItem? transferred = null;
        try
        {
            if (e.Kind == MailImportSourcePickerKind.File)
            {
                items = await storageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Choose a mail or contact export",
                    AllowMultiple = false,
                    FileTypeFilter =
                    [
                        new FilePickerFileType("Mail and contact exports")
                        {
                            Patterns = ["*.eml", "*.mbox", "*.mbx", "*.vcf", "*.vcard"]
                        },
                        FilePickerFileTypes.All
                    ]
                });
            }
            else
            {
                items = await storageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = "Choose a mail export or mail-app folder",
                    AllowMultiple = false
                });
            }

            if (!IsCurrentSelection()) return;
            if (items is null || items.Count == 0)
            {
                viewModel.ReportMailImportPickerNotice(
                    MailImportPickerNotice.Cancelled, e.Kind, e.Presentation);
                return;
            }
            // A provider can ignore AllowMultiple=false. Do not silently pick
            // one of several grants or retain an unbounded selection.
            if (items.Count != 1 || items[0] is null)
            {
                viewModel.ReportMailImportPickerNotice(
                    MailImportPickerNotice.AmbiguousSelection, e.Kind, e.Presentation);
                return;
            }

            var selected = items[0];
            if (e.Kind == MailImportSourcePickerKind.File)
            {
                if (selected is not IStorageFile file)
                {
                    viewModel.ReportMailImportPickerNotice(
                        MailImportPickerNotice.UnreadableFile, e.Kind, e.Presentation);
                    return;
                }

                // VM consumes this exact grant even if name/type admission fails.
                transferred = file;
                viewModel.ApplyAcceptedImportFileSelection(file, e.PickerGeneration, e.SourceGeneration, e.Presentation);
                return;
            }

            var path = selected.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path))
            {
                viewModel.ReportMailImportPickerNotice(
                    MailImportPickerNotice.NonLocalFolder, e.Kind, e.Presentation);
                return;
            }
            viewModel.ApplyMailImportSourceSelection(path, e.Kind, e.Presentation);
        }
        catch (Exception)
        {
            if (IsCurrentSelection()) viewModel.ReportMailImportPickerNotice(
                MailImportPickerNotice.Unavailable, e.Kind, e.Presentation);
        }
        finally
        {
            if (items is not null)
            {
                // Disposal continues after one provider failure. Reference-exact
                // deduplication handles a provider returning the same grant twice.
                var seen = new HashSet<IStorageItem>(ReferenceEqualityComparer.Instance);
                var cleanupFailed = false;
                foreach (var item in items)
                {
                    if (item is null || !seen.Add(item) || ReferenceEquals(item, transferred)) continue;
                    try { item.Dispose(); }
                    catch (Exception) { cleanupFailed = true; }
                }
                if (cleanupFailed && IsCurrentSelection())
                {
                    viewModel.ReportMailImportPickerNotice(
                        MailImportPickerNotice.CleanupIncomplete, e.Kind, e.Presentation);
                }
            }
        }
    }

    private void OnLocalModelFilePickerRequested(object? sender, EventArgs e)
    {
        if (sender is not MainWindowViewModel viewModel)
        {
            return;
        }

        // A stale queued event cannot reopen the retired model-file route.
        viewModel.ReportLocalModelFilePickerUnavailable();
    }

    private void OnComposerAttachmentDragOver(object? sender, DragEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel || !viewModel.IsComposerOpen ||
            !viewModel.IsComposerEditable || !e.DataTransfer.Contains(DataFormat.File))
        {
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private async void OnComposerAttachmentDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        if (DataContext is not MainWindowViewModel viewModel ||
            !viewModel.TryCaptureComposerAttachmentIntake(out var ticket))
        {
            return;
        }

        using var inputAdmission = ticket.Composer?.TryBeginAttachmentInput();
        if (inputAdmission is null) return;
        var viewGeneration = startupAttachmentGeneration;
        bool IsCurrentView() => isAttached &&
            viewGeneration == startupAttachmentGeneration &&
            ReferenceEquals(DataContext, viewModel);
        try
        {
            if (!IsCurrentView())
            {
                viewModel.RecordStoppedComposerAttachmentIntake(0);
                return;
            }
            // TryGetFiles materializes storage values for every transfer item.
            // Check the already-available item count before that extraction.
            if (e.DataTransfer.Items.Count > DraftRequestCapture.MaximumAttachments)
            {
                if (IsCurrentView() && viewModel.IsCurrentComposerAttachmentIntake(ticket))
                    viewModel.StatusText = "Too many items were dropped (limit 256). No files from this drop were attached.";
                else
                    viewModel.RecordStoppedComposerAttachmentIntake(0);
                return;
            }

            var files = e.DataTransfer.TryGetFiles();
            await AddStorageItemsToComposerAsync(viewModel, files, ticket, IsCurrentView);
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentView() && viewModel.IsCurrentComposerAttachmentIntake(ticket))
                viewModel.StatusText = "Attachment drop was canceled. Check the attachment list for earlier additions.";
            else
                viewModel.RecordStoppedComposerAttachmentIntake(0);
        }
        catch (Exception)
        {
            if (IsCurrentView() && viewModel.IsCurrentComposerAttachmentIntake(ticket))
                viewModel.StatusText = "Attachment intake stopped. Check the attachment list before trying again.";
            else
                viewModel.RecordStoppedComposerAttachmentIntake(0);
        }
    }

    private static async Task<ComposerAttachmentIntakeOutcome> AddStorageItemsToComposerAsync(
        MainWindowViewModel viewModel,
        IReadOnlyList<IStorageItem>? items,
        ComposerAttachmentIntakeTicket ticket,
        Func<bool> sourceViewCurrent)
    {
        // Keep each granted item alive until its own stream has been admitted.
        // A provider path or URI is never reopened as the selected file.
        if (items is null)
        {
            return await viewModel.AddComposerAcceptedAttachmentsAsync([], 0, ticket, sourceViewCurrent);
        }

        var cleanupFailed = false;
        try
        {
            var currentView = sourceViewCurrent();
            if (!currentView || !viewModel.IsCurrentComposerAttachmentIntake(ticket))
            {
                viewModel.RecordStoppedComposerAttachmentIntake(0);
                return ComposerAttachmentIntakeOutcome.StoppedComposerChanged;
            }

            // Picker and drop APIs supply indexed selections. Refuse an
            // oversized batch before allocating delegates or opening grants.
            var itemCount = items.Count;
            if (!sourceViewCurrent() || !viewModel.IsCurrentComposerAttachmentIntake(ticket))
            {
                viewModel.RecordStoppedComposerAttachmentIntake(0);
                return ComposerAttachmentIntakeOutcome.StoppedComposerChanged;
            }
            if (itemCount > DraftRequestCapture.MaximumAttachments)
            {
                viewModel.StatusText = "Too many items were selected (limit 256). No files from this selection were attached.";
                return ComposerAttachmentIntakeOutcome.Handled;
            }

            var sources = new List<AcceptedComposerAttachmentSource>(itemCount);
            var nonFileCount = 0;
            foreach (var item in items)
            {
                if (item is IStorageFile file)
                    sources.Add(new AcceptedComposerAttachmentSource(file.Name, file.OpenReadAsync));
                else
                    nonFileCount++;
            }

            return await viewModel.AddComposerAcceptedAttachmentsAsync(
                sources, nonFileCount, ticket, sourceViewCurrent);
        }
        finally
        {
            // Even an oversized picker result may repeat a granted object.
            // Dispose each distinct reference once, continuing after failure.
            var disposedItems = new HashSet<IStorageItem>(ReferenceEqualityComparer.Instance);
            foreach (var item in items)
            {
                if (item is null || !disposedItems.Add(item)) continue;
                try
                {
                    item.Dispose();
                }
                catch (Exception)
                {
                    cleanupFailed = true;
                }
            }

            if (cleanupFailed && sourceViewCurrent() && viewModel.IsCurrentComposerAttachmentIntake(ticket))
                viewModel.StatusText = "Selected-file access cleanup was incomplete. Check the attachment list for earlier additions.";
        }
    }

}
