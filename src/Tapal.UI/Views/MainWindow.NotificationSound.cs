using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Tapal.App.ViewModels;
using Tapal.Platform;

namespace Tapal.App.Views;

public partial class MainWindow
{
    private async void OnImportNotificationSoundClicked(object? sender, RoutedEventArgs e)
    {
        if (!isAttached || DataContext is not MainWindowViewModel viewModel ||
            !viewModel.CanImportNotificationSound) return;
        var revision = viewModel.NotificationSoundIntentRevision;
        long? importedDraftIntentReceipt = null;
        var accountRevision = viewModel.NotificationSoundAccountIntentRevision;
        var account = viewModel.SelectedAccount;
        var capability = viewModel.NotificationSoundCapability;
        var viewGeneration = startupAttachmentGeneration;
        using var viewLifetime = new CancellationTokenSource();
        var viewInvalidated = false;
        void InvalidateView()
        {
            viewInvalidated = true;
            try { viewLifetime.Cancel(); }
            catch (Exception) { /* Predicate still rejects an invalid view. */ }
        }
        void ObserveDataContextChange(object? source, EventArgs args) => InvalidateView();
        void ObserveDetach(object? source, VisualTreeAttachmentEventArgs args) => InvalidateView();
        DataContextChanged += ObserveDataContextChange;
        DetachedFromVisualTree += ObserveDetach;
        bool IsCurrentView() => isAttached &&
            viewGeneration == startupAttachmentGeneration && !viewInvalidated &&
            !viewLifetime.IsCancellationRequested &&
            ReferenceEquals(DataContext, viewModel);
        IReadOnlyList<IStorageFile>? selected = null;
        try
        {
            var ownedSelection = viewModel.TryImportOwnedNotificationSoundAsync(this, viewLifetime.Token, IsCurrentView);
            if (ownedSelection is not null)
            {
                importedDraftIntentReceipt = await ownedSelection;
                return;
            }
            var storageProvider = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storageProvider is null || !storageProvider.CanOpen)
            {
                TryPublishNotificationSoundPickerStatus(viewModel, IsCurrentView,
                    revision, accountRevision,
                    account, capability, "The file picker is unavailable on this device.");
                return;
            }
            selected = await storageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Import a short WAVE notification sound",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("PCM WAVE audio")
                {
                    Patterns = ["*.wav"],
                    MimeTypes = ["audio/wav", "audio/x-wav", "audio/wave"]
                }]
            });
            if (!IsCurrentView() ||
                !viewModel.CanContinueNotificationSoundPicker(revision, accountRevision, account,
                    capability)) return;
            var file = selected.FirstOrDefault();
            if (file is null) return;
            await using var stream = await file.OpenReadAsync();
            if (!IsCurrentView() ||
                !viewModel.CanContinueNotificationSoundPicker(revision, accountRevision, account,
                    capability)) return;
            importedDraftIntentReceipt = await viewModel.ImportNotificationSoundFromPickerAsync(
                stream, viewLifetime.Token, IsCurrentView);
        }
        catch (OperationCanceledException)
        {
            // A cancelled picker has not changed the saved or draft selection.
        }
        catch (Exception)
        {
            TryPublishNotificationSoundPickerStatus(viewModel, IsCurrentView,
                revision, accountRevision,
                account, capability, "The selected sound could not be read from the file picker.");
        }
        finally
        {
            try
            {
                // Picker grants remain OS resources even when the view or draft
                // becomes stale before OpenRead. A provider may repeat a grant;
                // release each distinct one and continue after a provider failure.
                if (selected is not null)
                {
                    var seen = new HashSet<IStorageItem>(ReferenceEqualityComparer.Instance);
                    var cleanupFailed = false;
                    foreach (var file in selected)
                    {
                        if (file is null || !seen.Add(file)) continue;
                        try { file.Dispose(); }
                        catch (Exception) { cleanupFailed = true; }
                    }
                    if (cleanupFailed)
                    {
                        // A successful import and a failed grant release are two
                        // outcomes. Always retain a content-free audit; update the
                        // headline only for this exact picker/draft intent.
                        try { viewModel.RecordNotificationSoundPickerCleanupFailure(); }
                        catch (Exception) { /* Grant cleanup must not escape async void. */ }
                        TryPublishNotificationSoundPickerStatus(viewModel, IsCurrentView,
                            importedDraftIntentReceipt ?? revision, accountRevision,
                            account, capability,
                            "Selected-sound access cleanup was incomplete. Review the current sound selection before continuing.");
                    }
                }
            }
            finally
            {
                DataContextChanged -= ObserveDataContextChange;
                DetachedFromVisualTree -= ObserveDetach;
            }
        }
    }

    private void TryPublishNotificationSoundPickerStatus(
        MainWindowViewModel viewModel, Func<bool> isCurrentView,
        long revision, long accountRevision,
        AccountNodeViewModel? account, NotificationSoundStatus capability, string message)
    {
        try
        {
            if (isCurrentView() &&
                viewModel.CanContinueNotificationSoundPicker(revision, accountRevision, account,
                    capability))
                viewModel.StatusText = message;
        }
        catch (Exception)
        {
            // Picker and property observers are external to this async-void
            // event boundary; they cannot bypass grant cleanup.
        }
    }
}
