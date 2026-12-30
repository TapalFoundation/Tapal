using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Input;
using Avalonia.Threading;
using Tapal.App.ViewModels;

namespace Tapal.App.Diagnostics;

internal static partial class MacNativeAccessibilityBridge
{
    private static long nativeFilesSubscriptionEpoch;
    private static long nativeFilesNotificationRevision;
    private static long nativeFilesAppliedRevision;
    private static MainWindowViewModel? subscribedNativeFilesOwner;
    private static INotifyCollectionChanged? subscribedNativeFilesSource;
    private static NativeFilesItemSubscription? subscribedNativeFilesFirstItem;
    private static MainWindowViewModel? pendingNativeFilesOwner;
    private static long pendingNativeFilesEpoch;
    private static long pendingNativeFilesRevision;
    private static bool pendingNativeFilesWork;
    private static NativeFilesFirstPublication? publishedNativeFilesFirst;
    private static bool nativeFilesFirstTokenUnavailable;
    private static bool nativeFilesFirstTokenCapabilityVerified;
    private static bool nativeFilesRecoveryConfirmationUnavailable;
    private static bool nativeFilesRecoveryConfirmationCapabilityVerified;

    private sealed record NativeFilesFirstPublication(
        MainWindowViewModel Owner, MainWindowViewModel.NativeFilesFirstSnapshot Snapshot,
        long Epoch, long Revision, string Token);

    private sealed class NativeFilesItemSubscription
    {
        internal NativeFilesItemSubscription(MainWindowViewModel owner,
            AttachmentMemoryItemViewModel item, long epoch)
        {
            Owner = owner;
            Item = item;
            Actions = item.AttachmentActions;
            Epoch = epoch;
            var lifetime = owner.NativeManagedBridgeLifetime;
            ICommand[] commandSources = [Actions.PreviewCommand, Actions.SaveCommand, Actions.OpenCommand,
                Actions.RecoverCommand, item.UseInComposerCommand, item.OpenSourceCommand];
            CommandLeases = commandSources.Select(command =>
                (Command: command, Handler: new EventHandler((sender, _) =>
                {
                    TryRunNativeManaged(lifetime, () =>
                    {
                        if (ReferenceEquals(sender, command)) QueueNativeFilesNotification(Owner, Epoch, this);
                    });
                }))).ToArray();
            ItemHandler = (sender, _) =>
            {
                TryRunNativeManaged(lifetime, () =>
                {
                    if (ReferenceEquals(sender, Item)) QueueNativeFilesNotification(Owner, Epoch, this);
                });
            };
            ActionsHandler = (sender, _) =>
            {
                TryRunNativeManaged(lifetime, () =>
                {
                    if (ReferenceEquals(sender, Actions)) QueueNativeFilesNotification(Owner, Epoch, this);
                });
            };
        }

        internal MainWindowViewModel Owner { get; }
        internal AttachmentMemoryItemViewModel Item { get; }
        internal AttachmentViewModel Actions { get; }
        internal long Epoch { get; }
        private (ICommand Command, EventHandler Handler)[] CommandLeases { get; }
        private PropertyChangedEventHandler ItemHandler { get; }
        private PropertyChangedEventHandler ActionsHandler { get; }
        private int retired;
        private readonly Innvt.Framework.Avalonia.Presentation.PresentationSubscriptions subscriptions = new();
        private Exception? cleanupFailure;
        internal bool IsRetired => Volatile.Read(ref retired) != 0;

        internal void Attach()
        {
            subscriptions.Begin();
            if (!Owner.NativeManagedBridgeLifetime.IsOpen ||
                !subscriptions.TryAdd(() => Item.PropertyChanged += ItemHandler,
                    () => Item.PropertyChanged -= ItemHandler)) return;
            if (!Owner.NativeManagedBridgeLifetime.IsOpen ||
                !subscriptions.TryAdd(() => Actions.PropertyChanged += ActionsHandler,
                    () => Actions.PropertyChanged -= ActionsHandler)) return;
            foreach (var lease in CommandLeases)
                if (!Owner.NativeManagedBridgeLifetime.IsOpen ||
                    !subscriptions.TryAdd(() => lease.Command.CanExecuteChanged += lease.Handler,
                        () => lease.Command.CanExecuteChanged -= lease.Handler)) return;
        }

        internal void Retire()
        {
            Volatile.Write(ref retired, 1);
            ClearNativeSubscriptions(subscriptions, ref cleanupFailure);
        }
    }

    private static (Action Add, Action Remove)[] CaptureNativeFilesSourceSubscriptions(
        MainWindowViewModel owner, long epoch, INotifyCollectionChanged source)
    {
        var lifetime = owner.NativeManagedBridgeLifetime;
        NotifyCollectionChangedEventHandler sourceHandler = (sender, _) => TryRunNativeManaged(lifetime, () =>
        {
            if (ReferenceEquals(sender, source) && ReferenceEquals(Volatile.Read(ref subscribedNativeFilesSource), source))
                QueueNativeFilesNotification(owner, epoch);
        });
        PropertyChangingEventHandler changingHandler = (sender, args) => TryRunNativeManaged(lifetime,
            () => OnNativeFilesOwnerPropertyChanged(sender, args.PropertyName, owner, epoch));
        return
        [
            (() => source.CollectionChanged += sourceHandler, () => source.CollectionChanged -= sourceHandler),
            (() => owner.PropertyChanging += changingHandler, () => owner.PropertyChanging -= changingHandler)
        ];
    }

    private static void OnNativeFilesOwnerPropertyChanged(
        object? sender, string? propertyName, MainWindowViewModel owner, long epoch)
    {
        if (!ReferenceEquals(sender, owner) ||
            !(string.IsNullOrEmpty(propertyName) ||
              string.Equals(propertyName, nameof(MainWindowViewModel.SelectedAccount), StringComparison.Ordinal) ||
              string.Equals(propertyName, nameof(MainWindowViewModel.SelectedCompanionItem), StringComparison.Ordinal) ||
              string.Equals(propertyName, nameof(MainWindowViewModel.AttachmentMemorySearchText), StringComparison.Ordinal) ||
              string.Equals(propertyName, nameof(MainWindowViewModel.IsAttachmentMemoryCurrentAccountOnly), StringComparison.Ordinal) ||
              string.Equals(propertyName, nameof(MainWindowViewModel.IsFilesInspector), StringComparison.Ordinal) ||
              string.Equals(propertyName, nameof(MainWindowViewModel.IsCompanionInspectorOpen), StringComparison.Ordinal) ||
              string.Equals(propertyName, nameof(MainWindowViewModel.CurrentOnboardingState), StringComparison.Ordinal) ||
              string.Equals(propertyName, nameof(MainWindowViewModel.IsFirstRunOnboardingActive), StringComparison.Ordinal) ||
              string.Equals(propertyName, nameof(MainWindowViewModel.IsMailWorkspaceVisible), StringComparison.Ordinal) ||
              string.Equals(propertyName, nameof(MainWindowViewModel.IsCommandPaletteOpen), StringComparison.Ordinal) ||
              string.Equals(propertyName, nameof(MainWindowViewModel.AttachmentMemoryCompanionSummary), StringComparison.Ordinal))) return;
        QueueNativeFilesNotification(owner, epoch);
    }

    private static void QueueNativeFilesNotification(
        MainWindowViewModel owner, long epoch, NativeFilesItemSubscription? item = null)
    {
        lock (AccessibilityRefreshGate)
        {
            if (Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0 ||
                epoch != Volatile.Read(ref nativeFilesSubscriptionEpoch) ||
                !ReferenceEquals(Volatile.Read(ref subscribedNativeFilesOwner), owner) ||
                item?.IsRetired == true) return;
            pendingNativeFilesOwner = owner;
            pendingNativeFilesEpoch = epoch;
            pendingNativeFilesWork = true;
            pendingNativeFilesRevision = Interlocked.Increment(ref nativeFilesNotificationRevision);
            // Immediate event-time revocation. No list, row values, commands,
            // visibility or event payloads are read on the publishing thread.
            Volatile.Write(ref publishedNativeFilesFirst, null);
        }
        QueueAccessibilityStateRefresh("Native Files first-item state changed");
    }

    private static void RefreshNativeFilesItemSubscriptionOnUi(MainWindowViewModel owner, long epoch)
    {
        owner.AssertNativeAccessibilityActor();
        if (!Dispatcher.UIThread.CheckAccess() || !owner.IsNativeAccessibilityBridgeBindingEligible ||
            !ReferenceEquals(subscribedViewModel, owner) ||
            epoch != Volatile.Read(ref nativeFilesSubscriptionEpoch) ||
            !ReferenceEquals(subscribedNativeFilesSource, owner.AttachmentMemoryItems)) return;
        var item = owner.AttachmentMemoryItems.Count == 0 ? null : owner.AttachmentMemoryItems[0];
        if (subscribedNativeFilesFirstItem is { } current && ReferenceEquals(current.Item, item)) return;
        subscribedNativeFilesFirstItem?.Retire();
        subscribedNativeFilesFirstItem = null;
        if (item is null) return;
        var subscription = new NativeFilesItemSubscription(owner, item, epoch);
        subscribedNativeFilesFirstItem = subscription;
        subscription.Attach();
    }

    private static void ApplyPendingNativeFilesNotificationOnUi()
    {
        MainWindowViewModel? owner;
        long epoch, revision;
        lock (AccessibilityRefreshGate)
        {
            if (!pendingNativeFilesWork) return;
            owner = pendingNativeFilesOwner;
            epoch = pendingNativeFilesEpoch;
            revision = pendingNativeFilesRevision;
        }
        if (!Dispatcher.UIThread.CheckAccess() || owner is null ||
            !ReferenceEquals(subscribedViewModel, owner) || !owner.IsNativeAccessibilityBridgeBindingEligible ||
            epoch != Volatile.Read(ref nativeFilesSubscriptionEpoch)) return;
        owner.AssertNativeAccessibilityActor();
        RefreshNativeFilesItemSubscriptionOnUi(owner, epoch);
        lock (AccessibilityRefreshGate)
        {
            if (epoch != Volatile.Read(ref nativeFilesSubscriptionEpoch)) return;
            Volatile.Write(ref nativeFilesAppliedRevision, revision);
            if (pendingNativeFilesRevision == revision)
            {
                pendingNativeFilesWork = false;
                pendingNativeFilesOwner = null;
            }
        }
    }

    private static void HoldNativeFilesFirstPublication(bool clearPending = false)
    {
        lock (AccessibilityRefreshGate)
        {
            Volatile.Write(ref publishedNativeFilesFirst, null);
            var revision = Interlocked.Increment(ref nativeFilesNotificationRevision);
            var owner = Volatile.Read(ref subscribedNativeFilesOwner);
            pendingNativeFilesWork = !clearPending && owner is not null;
            pendingNativeFilesOwner = pendingNativeFilesWork ? owner : null;
            pendingNativeFilesEpoch = Volatile.Read(ref nativeFilesSubscriptionEpoch);
            pendingNativeFilesRevision = revision;
        }
    }

    private static void TryUpdateNativeFilesAccessibilityState(MainWindowViewModel owner, bool visible)
    {
        owner.AssertNativeAccessibilityActor();
        if (!Dispatcher.UIThread.CheckAccess() || !owner.IsNativeAccessibilityBridgeBindingEligible ||
            !ReferenceEquals(subscribedViewModel, owner) ||
            Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0)
        {
            HoldNativeFilesFirstPublication();
            return;
        }
        var revision = Volatile.Read(ref nativeFilesNotificationRevision);
        var epoch = Volatile.Read(ref nativeFilesSubscriptionEpoch);
        var snapshot = visible && revision == Volatile.Read(ref nativeFilesAppliedRevision)
            ? owner.CaptureNativeFilesFirstSnapshot() : null;
        var current = Volatile.Read(ref publishedNativeFilesFirst);
        var recoveryArmed = snapshot?.RecoveryConfirmationArmed == true;
        var recoveryConfirmationReady = !recoveryArmed;
        try
        {
            if (!nativeFilesRecoveryConfirmationUnavailable)
            {
                if (!nativeFilesRecoveryConfirmationCapabilityVerified)
                {
                    nativeFilesRecoveryConfirmationCapabilityVerified =
                        TapalGetAvaloniaNativeAccessibilityFilesRecoveryConfirmationCapabilitiesV1() == 1;
                    nativeFilesRecoveryConfirmationUnavailable =
                        !nativeFilesRecoveryConfirmationCapabilityVerified;
                }
                if (nativeFilesRecoveryConfirmationCapabilityVerified)
                    recoveryConfirmationReady =
                        TapalSetAvaloniaNativeAccessibilityFilesRecoveryConfirmationArmedV1(
                            recoveryArmed ? 1 : 0) == 1;
            }
        }
        catch (DllNotFoundException) { nativeFilesRecoveryConfirmationUnavailable = true; }
        catch (EntryPointNotFoundException) { nativeFilesRecoveryConfirmationUnavailable = true; }
        catch (Exception)
        {
            AppStartupTrace.Write(
                "Native Files recovery confirmation state unconfirmed; native confirmation held.");
        }
        // Old native libraries lack this optional V1 capability. They may
        // still offer the first check action, but cannot represent the distinct
        // full-sync confirmation; clear the token while that step is armed.
        var token = snapshot is null || !recoveryConfirmationReady ? string.Empty :
            current is not null && IsNativeFilesFirstAdmissionCurrent(current) && current.Snapshot == snapshot
                ? current.Token : "v1-" + Guid.NewGuid().ToString("N");
        Volatile.Write(ref publishedNativeFilesFirst, null);

        var tokenReady = false;
        try
        {
            if (!nativeFilesFirstTokenUnavailable)
            {
                if (!nativeFilesFirstTokenCapabilityVerified)
                {
                    nativeFilesFirstTokenCapabilityVerified =
                        TapalGetAvaloniaNativeAccessibilityFilesFirstActionCapabilitiesV1() == 1;
                    nativeFilesFirstTokenUnavailable = !nativeFilesFirstTokenCapabilityVerified;
                }
                if (nativeFilesFirstTokenCapabilityVerified)
                    tokenReady = TapalSetAvaloniaNativeAccessibilityFilesFirstActionTokenV1(token) == 1;
            }
        }
        catch (DllNotFoundException) { nativeFilesFirstTokenUnavailable = true; }
        catch (EntryPointNotFoundException) { nativeFilesFirstTokenUnavailable = true; }
        catch (Exception)
        {
            AppStartupTrace.Write("Native Files first-item token publication unconfirmed; actions held.");
        }

        var enabled = tokenReady && snapshot is not null;
        TapalSetAvaloniaNativeAccessibilityFilesState(
            visible ? 1 : 0, enabled ? 1 : 0,
            owner.CanScopeAttachmentMemoryToCurrentAccount ? 1 : 0,
            owner.IsAttachmentMemoryCurrentAccountOnly ? 1 : 0,
            owner.CanLoadMoreAttachmentMemory ? 1 : 0,
            enabled && snapshot!.Actions.CanPreview ? 1 : 0,
            enabled && snapshot!.Actions.CanSave ? 1 : 0,
            enabled && snapshot!.Actions.CanOpen ? 1 : 0,
            enabled && snapshot!.Actions.CanRecover ? 1 : 0,
            enabled && snapshot!.Row.CanUseInComposer ? 1 : 0,
            enabled && snapshot!.OpenConfirmationArmed ? 1 : 0,
            owner.AttachmentMemorySearchText);
        if (!enabled) return;

        var publication = new NativeFilesFirstPublication(owner, snapshot!, epoch, revision, token);
        if (owner.IsNativeFilesFirstSnapshotCurrent(snapshot!) &&
            epoch == Volatile.Read(ref nativeFilesSubscriptionEpoch) &&
            revision == Volatile.Read(ref nativeFilesNotificationRevision) &&
            revision == Volatile.Read(ref nativeFilesAppliedRevision) &&
            Volatile.Read(ref accessibilityDispatcherShuttingDown) == 0 &&
            ReferenceEquals(subscribedViewModel, owner))
        {
            lock (AccessibilityRefreshGate)
            {
                if (epoch == Volatile.Read(ref nativeFilesSubscriptionEpoch) &&
                    revision == Volatile.Read(ref nativeFilesNotificationRevision) &&
                    Volatile.Read(ref accessibilityDispatcherShuttingDown) == 0)
                    Volatile.Write(ref publishedNativeFilesFirst, publication);
            }
            return;
        }
        try { TapalSetAvaloniaNativeAccessibilityFilesFirstActionTokenV1(string.Empty); }
        catch (Exception) { }
        QueueAccessibilityStateRefresh("Native Files changed during publication; first-item actions held");
    }

    private static bool IsNativeFilesFirstAdmissionCurrent(NativeFilesFirstPublication publication) =>
        ReferenceEquals(Volatile.Read(ref publishedNativeFilesFirst), publication) &&
        ReferenceEquals(Volatile.Read(ref subscribedNativeFilesOwner), publication.Owner) &&
        publication.Epoch == Volatile.Read(ref nativeFilesSubscriptionEpoch) &&
        publication.Revision == Volatile.Read(ref nativeFilesNotificationRevision) &&
        publication.Revision == Volatile.Read(ref nativeFilesAppliedRevision) &&
        Volatile.Read(ref accessibilityDispatcherShuttingDown) == 0;

    private static bool TryConsumeNativeFilesFirstAdmission(NativeFilesFirstPublication publication)
    {
        lock (AccessibilityRefreshGate)
        {
            if (!IsNativeFilesFirstAdmissionCurrent(publication)) return false;
            Volatile.Write(ref publishedNativeFilesFirst, null);
            return true;
        }
    }

    private static bool TryRunNativeFilesFirstAction(MainWindowViewModel owner, string actionId,
        NativeFilesFirstPublication? receiptPublication)
    {
        owner.AssertNativeAccessibilityActor();
        if (!Dispatcher.UIThread.CheckAccess() || !owner.IsNativeAccessibilityBridgeBindingEligible ||
            !ReferenceEquals(subscribedViewModel, owner) || receiptPublication is null ||
            !ReferenceEquals(receiptPublication.Owner, owner)) return false;
        var name = MainWindowViewModel.NativeFilesFirstActionName(actionId);
        if (name is null || !actionId.StartsWith(name + ":", StringComparison.Ordinal)) return false;
        var token = actionId[(name.Length + 1)..];
        if (token.Length != 35 || !token.StartsWith("v1-", StringComparison.Ordinal) ||
            token[3..].Any(ch => !((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f'))) ||
            !string.Equals(token, receiptPublication.Token, StringComparison.Ordinal)) return false;
        var action = name switch
        {
            "files-preview-first" => MainWindowViewModel.NativeFilesFirstAction.Preview,
            "files-save-first" => MainWindowViewModel.NativeFilesFirstAction.Save,
            "files-open-first" => MainWindowViewModel.NativeFilesFirstAction.Open,
            "files-confirm-open-first" => MainWindowViewModel.NativeFilesFirstAction.ConfirmOpen,
            "files-recover-first" => MainWindowViewModel.NativeFilesFirstAction.Recover,
            "files-confirm-recover-first" => MainWindowViewModel.NativeFilesFirstAction.ConfirmRecover,
            "files-add-first-to-draft" => MainWindowViewModel.NativeFilesFirstAction.AddToDraft,
            _ => MainWindowViewModel.NativeFilesFirstAction.OpenSource
        };
        return owner.TryRunCapturedNativeFilesFirstAction(receiptPublication.Snapshot, action,
            () => IsNativeFilesFirstAdmissionCurrent(receiptPublication),
            () => TryConsumeNativeFilesFirstAdmission(receiptPublication));
    }

    [DllImport("libAvaloniaNative", CallingConvention = CallingConvention.Cdecl)]
    private static extern int TapalGetAvaloniaNativeAccessibilityFilesFirstActionCapabilitiesV1();

    [DllImport("libAvaloniaNative", CallingConvention = CallingConvention.Cdecl)]
    private static extern int TapalSetAvaloniaNativeAccessibilityFilesFirstActionTokenV1(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string token);

    [DllImport("libAvaloniaNative", CallingConvention = CallingConvention.Cdecl)]
    private static extern int TapalGetAvaloniaNativeAccessibilityFilesRecoveryConfirmationCapabilitiesV1();

    [DllImport("libAvaloniaNative", CallingConvention = CallingConvention.Cdecl)]
    private static extern int TapalSetAvaloniaNativeAccessibilityFilesRecoveryConfirmationArmedV1(
        int armed);
}
