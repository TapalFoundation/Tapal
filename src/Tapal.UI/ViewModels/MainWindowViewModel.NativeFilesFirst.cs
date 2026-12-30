using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Diagnostics;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal enum NativeFilesFirstAction
    {
        Preview, Save, Open, ConfirmOpen, Recover, ConfirmRecover,
        AddToDraft, OpenSource
    }

    // Only the bridge's opaque token crosses the native boundary. This snapshot
    // retains the exact source, selection, row, commands and confirmation context.
    internal sealed record NativeFilesFirstSnapshot(
        FilesVisibleRowsCollection Source,
        AttachmentMemoryItemViewModel Row,
        AttachmentViewModel Actions,
        AccountNodeViewModel? Account,
        CompanionRailItemViewModel? Companion,
        long QueryGeneration,
        long PageGeneration,
        long VisibleGeneration,
        long SurfaceEpoch,
        string WindowCohortToken,
        string WindowQueryFingerprint,
        string AttachmentRowIncarnationToken,
        string SearchText,
        bool CurrentAccountOnly,
        bool OpenConfirmationArmed,
        bool RecoveryConfirmationArmed,
        IAsyncRelayCommand PreviewCommand,
        IAsyncRelayCommand SaveCommand,
        IAsyncRelayCommand OpenCommand,
        IAsyncRelayCommand RecoverCommand,
        IAsyncRelayCommand UseInComposerCommand,
        IAsyncRelayCommand OpenSourceCommand);

    private Task latestNativeFilesFirstPresentation = Task.CompletedTask;

    internal static bool IsNativeFilesFirstActionIdentifier(string actionId) =>
        NativeFilesFirstActionName(actionId) is not null;

    internal static string? NativeFilesFirstActionName(string actionId)
    {
        foreach (var name in new[]
        {
            "files-preview-first", "files-save-first", "files-open-first",
            "files-confirm-open-first", "files-recover-first",
            "files-confirm-recover-first",
            "files-add-first-to-draft", "files-open-first-source"
        })
        {
            if (string.Equals(actionId, name, StringComparison.OrdinalIgnoreCase) ||
                actionId.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase)) return name;
        }
        return null;
    }

    internal NativeFilesFirstSnapshot? CaptureNativeFilesFirstSnapshot()
    {
        AssertNativeAccessibilityActor();
        if (!Dispatcher.UIThread.CheckAccess() || !IsNativeAccessibilityBridgeBindingEligible ||
            !IsMailWorkspaceVisible || !IsFilesInspector || !IsCompanionInspectorOpen || IsFirstRunOnboardingActive ||
            IsCommandPaletteOpen || !HasVerifiedFilesPagePresentation ||
            AttachmentMemoryItems.Count == 0) return null;

        var row = AttachmentMemoryItems[0];
        if (CaptureFilesSurfaceRowTicket(row) is null ||
            Volatile.Read(ref filesPageSnapshot).Window is not { } window) return null;
        var attachmentRowIncarnation = row.Item.AttachmentRowIncarnationToken;
        if (string.IsNullOrWhiteSpace(attachmentRowIncarnation)) return null;
        var actions = row.AttachmentActions;
        return new NativeFilesFirstSnapshot(
            AttachmentMemoryItems, row, actions, SelectedAccount, SelectedCompanionItem,
            attachmentMemoryQueryGeneration, attachmentMemoryPageGeneration,
            Volatile.Read(ref filesVisibleGeneration), Volatile.Read(ref filesSurfaceEpoch),
            window.CohortToken, window.QueryFingerprint,
            attachmentRowIncarnation,
            AttachmentMemorySearchText, IsAttachmentMemoryCurrentAccountOnly,
            actions.IsOpenConfirmationArmed, actions.IsRecoveryConfirmationArmed,
            actions.PreviewCommand, actions.SaveCommand,
            actions.OpenCommand, actions.RecoverCommand, row.UseInComposerCommand, row.OpenSourceCommand);
    }

    internal bool IsNativeFilesFirstSnapshotCurrent(NativeFilesFirstSnapshot snapshot)
    {
        AssertNativeAccessibilityActor();
        return Dispatcher.UIThread.CheckAccess() && IsNativeAccessibilityBridgeBindingEligible &&
            HasVerifiedFilesPagePresentation &&
            IsMailWorkspaceVisible && IsFilesInspector && IsCompanionInspectorOpen && !IsFirstRunOnboardingActive &&
            !IsCommandPaletteOpen && ReferenceEquals(AttachmentMemoryItems, snapshot.Source) &&
            snapshot.Source.Count != 0 && ReferenceEquals(snapshot.Source[0], snapshot.Row) &&
            ReferenceEquals(snapshot.Row.AttachmentActions, snapshot.Actions) &&
            ReferenceEquals(SelectedAccount, snapshot.Account) &&
            ReferenceEquals(SelectedCompanionItem, snapshot.Companion) &&
            attachmentMemoryQueryGeneration == snapshot.QueryGeneration &&
            attachmentMemoryPageGeneration == snapshot.PageGeneration &&
            Volatile.Read(ref filesVisibleGeneration) == snapshot.VisibleGeneration &&
            Volatile.Read(ref filesSurfaceEpoch) == snapshot.SurfaceEpoch &&
            string.Equals(Volatile.Read(ref filesPageSnapshot).Window?.CohortToken,
                snapshot.WindowCohortToken, StringComparison.Ordinal) &&
            string.Equals(Volatile.Read(ref filesPageSnapshot).Window?.QueryFingerprint,
                snapshot.WindowQueryFingerprint, StringComparison.Ordinal) &&
            string.Equals(snapshot.Row.Item.AttachmentRowIncarnationToken,
                snapshot.AttachmentRowIncarnationToken, StringComparison.Ordinal) &&
            CaptureFilesSurfaceRowTicket(snapshot.Row) is not null &&
            string.Equals(AttachmentMemorySearchText, snapshot.SearchText, StringComparison.Ordinal) &&
            IsAttachmentMemoryCurrentAccountOnly == snapshot.CurrentAccountOnly &&
            snapshot.Actions.IsOpenConfirmationArmed == snapshot.OpenConfirmationArmed &&
            snapshot.Actions.IsRecoveryConfirmationArmed == snapshot.RecoveryConfirmationArmed &&
            ReferenceEquals(snapshot.Actions.PreviewCommand, snapshot.PreviewCommand) &&
            ReferenceEquals(snapshot.Actions.SaveCommand, snapshot.SaveCommand) &&
            ReferenceEquals(snapshot.Actions.OpenCommand, snapshot.OpenCommand) &&
            ReferenceEquals(snapshot.Actions.RecoverCommand, snapshot.RecoverCommand) &&
            ReferenceEquals(snapshot.Row.UseInComposerCommand, snapshot.UseInComposerCommand) &&
            ReferenceEquals(snapshot.Row.OpenSourceCommand, snapshot.OpenSourceCommand);
    }

    internal bool TryRunCapturedNativeFilesFirstAction(
        NativeFilesFirstSnapshot snapshot, NativeFilesFirstAction action,
        Func<bool> admissionCurrent, Func<bool> consumeAdmission)
    {
        AssertNativeAccessibilityActor();
        if (!Dispatcher.UIThread.CheckAccess() || !IsNativeAccessibilityBridgeBindingEligible) return false;

        // Never enqueue a first-row command behind another native operation.
        // All callback-capable command admission runs after this reservation.
        var reserved = nativeMailActionLock.Wait(0);
        if (!reserved) return false;
        try
        {
            if (!admissionCurrent() || !IsNativeFilesFirstSnapshotCurrent(snapshot)) return false;
            if ((action == NativeFilesFirstAction.Open && snapshot.OpenConfirmationArmed) ||
                (action == NativeFilesFirstAction.ConfirmOpen && !snapshot.OpenConfirmationArmed) ||
                (action == NativeFilesFirstAction.Recover && snapshot.RecoveryConfirmationArmed) ||
                (action == NativeFilesFirstAction.ConfirmRecover && !snapshot.RecoveryConfirmationArmed))
                return false;
            var command = action switch
            {
                NativeFilesFirstAction.Preview => snapshot.PreviewCommand,
                NativeFilesFirstAction.Save => snapshot.SaveCommand,
                NativeFilesFirstAction.Open or NativeFilesFirstAction.ConfirmOpen => snapshot.OpenCommand,
                NativeFilesFirstAction.Recover or NativeFilesFirstAction.ConfirmRecover =>
                    snapshot.RecoverCommand,
                NativeFilesFirstAction.AddToDraft => snapshot.UseInComposerCommand,
                NativeFilesFirstAction.OpenSource => snapshot.OpenSourceCommand,
                _ => null
            };
            if (command is null || !command.CanExecute(null) ||
                !IsNativeFilesFirstSnapshotCurrent(snapshot) || !admissionCurrent() ||
                !consumeAdmission()) return false;

            // Consumed before ExecuteAsync can synchronously reenter. The async
            // observer owns the semaphore until the real command task settles.
            var presentation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (nativeAccessibilityActionGate) latestNativeFilesFirstPresentation = presentation.Task;
            _ = ObserveNativeFilesFirstPresentationAsync(presentation.Task);
            var sourceTask = RunReservedNativeFilesFirstCommandAsync(command, action, presentation);
            reserved = false;
            TrackNativeAccessibilityAction(sourceTask);
            _ = ObserveNativeFilesFirstSourceAsync(sourceTask);
            return true;
        }
        finally
        {
            if (reserved) nativeMailActionLock.Release();
        }
    }

    private async Task RunReservedNativeFilesFirstCommandAsync(
        IAsyncRelayCommand command, NativeFilesFirstAction action,
        TaskCompletionSource presentation)
    {
        var handlerReturned = false;
        try
        {
            // Exceptions and cancellation retain the command's own task truth.
            // A subsequent presentation failure is recorded separately.
            await command.ExecuteAsync(null);
            handlerReturned = true;
            try
            {
                await PresentNativeFilesFirstHandlerReturn(action);
                presentation.TrySetResult();
            }
            catch (Exception exception)
            {
                presentation.TrySetException(exception);
            }
        }
        finally
        {
            if (!handlerReturned) presentation.TrySetCanceled();
            nativeMailActionLock.Release();
        }
    }

    private Task PresentNativeFilesFirstHandlerReturn(NativeFilesFirstAction action)
    {
        try
        {
            if (!Dispatcher.UIThread.CheckAccess() || !IsNativeAccessibilityBridgeBindingEligible)
            {
                AppStartupTrace.Write("Native Files handler returned; refresh held because its actor or owner is unavailable.");
                return Task.CompletedTask;
            }
            AssertNativeAccessibilityActor();
            // Source Mail intentionally leaves the Files pane. This receipt
            // reports the handler return, not a second Files page refresh.
            if (action == NativeFilesFirstAction.OpenSource && !IsFilesInspector)
                return Task.CompletedTask;
            var page = Volatile.Read(ref filesPageSnapshot);
            if (!HasVerifiedFilesPagePresentation ||
                !NotifyFilesPageProperties(page.Attempt))
                throw new InvalidOperationException(
                    "The Files action returned, but its current view could not be confirmed.");
            return Task.CompletedTask;
        }
        catch (Exception exception)
        {
            return Task.FromException(exception);
        }
    }

    private static async Task ObserveNativeFilesFirstPresentationAsync(Task presentation)
    {
        try { await presentation; }
        catch (OperationCanceledException)
        {
            AppStartupTrace.Write("Native Files refresh held; its source handler did not return.");
        }
        catch (Exception)
        {
            AppStartupTrace.Write("Native Files handler returned; presentation outcome unconfirmed.");
        }
    }

    private static async Task ObserveNativeFilesFirstSourceAsync(Task sourceTask)
    {
        try { await sourceTask; }
        catch (OperationCanceledException)
        {
            AppStartupTrace.Write("Native Files handler task canceled; source outcome unconfirmed.");
        }
        catch (Exception)
        {
            AppStartupTrace.Write("Native Files handler task faulted; source outcome unconfirmed.");
        }
    }

    internal Task WaitForNativeFilesFirstPresentationAsync(CancellationToken cancellationToken = default)
    {
        Task presentation;
        lock (nativeAccessibilityActionGate) presentation = latestNativeFilesFirstPresentation;
        return presentation.WaitAsync(cancellationToken);
    }
}
