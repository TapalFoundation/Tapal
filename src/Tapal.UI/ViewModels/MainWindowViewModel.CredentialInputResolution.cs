// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using CommunityToolkit.Mvvm.Input;
using System.ComponentModel;
using Avalonia.Threading;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private Exception? credentialInputResolutionPresentationFailure;

    public bool HasRetainedSetupPassword => !string.IsNullOrEmpty(Onboarding.Secret);
    public bool HasRetainedReconnectPassword => !string.IsNullOrEmpty(selectedAccountReconnectSecret);
    public string CredentialInputResolutionHelp =>
        "Discard an entered password when you no longer need it here, including after connecting or cancelling sign-in. Saved credentials and connected accounts stay unchanged. Wait for an active connection or sign-in to finish first.";
    public string DiscardSetupPasswordLabel => "Discard entered setup password";
    public string DiscardReconnectPasswordLabel => "Discard entered reconnect password";

    private bool CanPublishCredentialInputResolution() => (global::Avalonia.Application.Current is null || Dispatcher.UIThread.CheckAccess()) &&
        !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        !Volatile.Read(ref backgroundOwnedWorkClosed) && !Volatile.Read(ref onboardingOperationsClosed) &&
        !mailContentActorHandoffUnavailable &&
        (statusPresentationActor is null || !statusPresentationActor.IsHeadless && statusPresentationActor.IsCurrentActor);

    private bool CanAdmitCredentialInputResolution() => CanPublishCredentialInputResolution() &&
        Volatile.Read(ref protectedCredentialActionsInProgress) == 0 &&
        !IsAccountSetupBusy && !IsAccountLifecycleBusy &&
        !Onboarding.IsSetupInputTransitionActive &&
        Volatile.Read(ref selectedAccountReconnectSecretInputTransitionDepth) == 0 &&
        Volatile.Read(ref selectedAccountSelectionTransitionDepth) == 0;

    public bool CanDiscardSetupPassword => CanAdmitCredentialInputResolution() && HasRetainedSetupPassword;
    public bool CanDiscardReconnectPassword => CanAdmitCredentialInputResolution() && HasRetainedReconnectPassword;

    private void InitializeCredentialInputResolution()
    {
        Onboarding.PropertyChanged += OnCredentialSetupInputChanged;
        Onboarding.SetupInputTransitionExited += NotifyCredentialInputResolutionSafely;
        PropertyChanged += OnCredentialReconnectInputChanged;
    }

    private void CloseCredentialInputResolution()
    {
        Onboarding.PropertyChanged -= OnCredentialSetupInputChanged;
        Onboarding.SetupInputTransitionExited -= NotifyCredentialInputResolutionSafely;
        PropertyChanged -= OnCredentialReconnectInputChanged;
    }

    private void OnCredentialSetupInputChanged(object? sender, PropertyChangedEventArgs args) =>
        NotifyCredentialInputResolutionSafely();

    private void OnCredentialReconnectInputChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(SelectedAccountReconnectSecret) or nameof(SelectedAccount) or
            nameof(IsAccountSetupBusy) or nameof(IsAccountLifecycleBusy))
            NotifyCredentialInputResolutionSafely();
    }

    // These notifications carry no password or operation outcome. An optional
    // observer fault cannot replace the original setter/handoff's first fault.
    private void NotifyCredentialInputResolutionSafely()
    {
        try
        {
            if (!CanPublishCredentialInputResolution()) return;
            var actor = statusPresentationActor;
            var input = Onboarding.SetupInputRevision; var presentation = Onboarding.SetupPresentationRevision;
            var reconnect = Volatile.Read(ref selectedAccountReconnectSecretRefreshRevision);
            var accountIntent = selectedAccountSelectionIntentRevision;
            var actions = Volatile.Read(ref protectedCredentialActionsInProgress);
            bool Current() => CanPublishCredentialInputResolution() && ReferenceEquals(actor, statusPresentationActor) &&
                input == Onboarding.SetupInputRevision && presentation == Onboarding.SetupPresentationRevision &&
                reconnect == Volatile.Read(ref selectedAccountReconnectSecretRefreshRevision) &&
                accountIntent == selectedAccountSelectionIntentRevision &&
                actions == Volatile.Read(ref protectedCredentialActionsInProgress);
            foreach (var property in new[] { nameof(HasRetainedSetupPassword), nameof(HasRetainedReconnectPassword),
                nameof(CanDiscardSetupPassword), nameof(CanDiscardReconnectPassword), nameof(CredentialInputResolutionHelp),
                nameof(DiscardSetupPasswordLabel), nameof(DiscardReconnectPasswordLabel) })
            {
                if (!Current()) return;
                OnPropertyChanged(property);
            }
            if (!Current()) return;
            DiscardSetupPasswordCommand.NotifyCanExecuteChanged();
            if (!Current()) return;
            DiscardReconnectPasswordCommand.NotifyCanExecuteChanged();
            if (Current()) _ = NotifyAccountSetupRecovery(Current);
        }
        catch (Exception error) { credentialInputResolutionPresentationFailure ??= error; }
        finally { NotifyAccountSetupCloseNoticeAfterInput(); }
    }

    [RelayCommand(CanExecute = nameof(CanDiscardSetupPassword))]
    private void DiscardSetupPassword()
    {
        if (!CanDiscardSetupPassword) return;
        var actor = statusPresentationActor;
        var account = CaptureSelectedAccountFlight(); var accountIntent = selectedAccountSelectionIntentRevision;
        var accountId = account.Account?.Id; var incarnation = account.Account?.AccountIncarnationId;
        var expectedInput = Onboarding.SetupInputRevision;
        var input = expectedInput; var presentation = Onboarding.SetupPresentationRevision;
        var reconnect = Volatile.Read(ref selectedAccountReconnectSecretRefreshRevision);
        bool Owns() => CanPublishCredentialInputResolution() && ReferenceEquals(actor, statusPresentationActor) &&
            Volatile.Read(ref protectedCredentialActionsInProgress) == 0 &&
            !IsAccountSetupBusy && !IsAccountLifecycleBusy &&
            Volatile.Read(ref selectedAccountSelectionTransitionDepth) == 0 &&
            OwnsSelectedAccountFlight(account) && accountIntent == selectedAccountSelectionIntentRevision &&
            account.Account?.Id == accountId && account.Account?.AccountIncarnationId == incarnation &&
            input == Onboarding.SetupInputRevision && presentation == Onboarding.SetupPresentationRevision &&
            reconnect == Volatile.Read(ref selectedAccountReconnectSecretRefreshRevision);
        if (!Onboarding.TryClearSecretAtRevision(expectedInput, Owns,
                (nextInput, nextPresentation) => { input = nextInput; presentation = nextPresentation; }) ||
            !Owns()) return;
        _ = SetStatusText("Entered setup password discarded. Saved credentials and accounts stay unchanged.", _ => Owns());
    }

    [RelayCommand(CanExecute = nameof(CanDiscardReconnectPassword))]
    private void DiscardReconnectPassword()
    {
        if (!CanDiscardReconnectPassword) return;
        var actor = statusPresentationActor;
        var account = CaptureSelectedAccountFlight(); var accountIntent = selectedAccountSelectionIntentRevision;
        var accountId = account.Account?.Id; var incarnation = account.Account?.AccountIncarnationId;
        var expectedReconnect = Volatile.Read(ref selectedAccountReconnectSecretRefreshRevision);
        var clearAttempt = checked(expectedReconnect + 1);
        long? recordedClear = null;
        var input = Onboarding.SetupInputRevision; var presentation = Onboarding.SetupPresentationRevision;
        bool Owns() => CanPublishCredentialInputResolution() && ReferenceEquals(actor, statusPresentationActor) &&
            Volatile.Read(ref protectedCredentialActionsInProgress) == 0 &&
            !IsAccountSetupBusy && !IsAccountLifecycleBusy &&
            Volatile.Read(ref selectedAccountSelectionTransitionDepth) == 0 &&
            OwnsSelectedAccountFlight(account) && accountIntent == selectedAccountSelectionIntentRevision &&
            account.Account?.Id == accountId && account.Account?.AccountIncarnationId == incarnation &&
            input == Onboarding.SetupInputRevision && presentation == Onboarding.SetupPresentationRevision &&
            (Volatile.Read(ref selectedAccountReconnectSecretRefreshRevision) == expectedReconnect ||
             Volatile.Read(ref selectedAccountReconnectSecretRefreshRevision) == clearAttempt);
        if (!TryClearSelectedAccountReconnectSecretAtRevision(expectedReconnect, Owns,
                next => recordedClear = next) || recordedClear != clearAttempt ||
            Volatile.Read(ref selectedAccountReconnectSecretRefreshRevision) != clearAttempt || !Owns()) return;
        _ = SetStatusText("Entered reconnect password discarded. The saved credential stays unchanged.", _ => Owns());
    }
}
