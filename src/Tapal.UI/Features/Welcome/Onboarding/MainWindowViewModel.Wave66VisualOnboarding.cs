// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 Tapal Foundation contributors.

using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Abstractions.Onboarding;
using Innvt.Framework.Avalonia.Controls;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private InnvtOnboardingStep onboardingFlowStep = InnvtOnboardingStep.Welcome;
    private InnvtBackupProvider selectedBackupProvider = InnvtBackupProvider.LocalOnly;
    private string? backupCustomPath;
    private InnvtBackupCadence selectedBackupCadence = InnvtBackupCadence.Daily;
    private bool isWhatsNewDialogOpen;
    private string backupDestinationStatus = "Encrypted on this device until you choose another destination.";

    public event EventHandler? BackupFolderPickerRequested;

    public InnvtOnboardingStep OnboardingFlowStep
    {
        get => onboardingFlowStep;
        set => SetProperty(ref onboardingFlowStep, value);
    }

    public IReadOnlyList<InnvtOnboardingStoryItem> OnboardingStoryItems =>
        TapalOnboardingGateService.DefaultStoryItems;

    public string OnboardingTermsSummary =>
        TapalOnboardingGateService.TermsSummaryText;

    public string OnboardingFullAgreementText =>
        TapalOnboardingGateService.FullAgreementText;

    public IReadOnlyList<InnvtDetectedBackupLocation> DetectedBackupLocations { get; private set; } = [];

    public InnvtBackupProvider SelectedBackupProvider
    {
        get => selectedBackupProvider;
        set
        {
            var normalized = Enum.IsDefined(value) && value != InnvtBackupProvider.InnvtOneFuture
                ? value
                : InnvtBackupProvider.LocalOnly;
            if (SetProperty(ref selectedBackupProvider, normalized))
            {
                OnPropertyChanged(nameof(BackupPreferenceSummary));
            }
        }
    }

    public string? BackupCustomPath
    {
        get => backupCustomPath;
        set
        {
            if (SetProperty(ref backupCustomPath, value))
            {
                OnPropertyChanged(nameof(BackupPreferenceSummary));
            }
        }
    }

    public InnvtBackupCadence SelectedBackupCadence
    {
        get => selectedBackupCadence;
        set
        {
            if (SetProperty(ref selectedBackupCadence, value))
            {
                OnPropertyChanged(nameof(BackupPreferenceSummary));
            }
        }
    }

    public bool IsWhatsNewDialogOpen
    {
        get => isWhatsNewDialogOpen;
        set => SetProperty(ref isWhatsNewDialogOpen, value);
    }

    public InnvtWhatsNewRelease CurrentWhatsNewRelease =>
        TapalOnboardingGateService.CurrentWhatsNewRelease;

    public string BackupPreferenceSummary =>
        TapalOnboardingGateService.FormatPreferenceSummary(SelectedBackupProvider, BackupCustomPath, SelectedBackupCadence);

    public string BackupDestinationStatus
    {
        get => backupDestinationStatus;
        private set => SetProperty(ref backupDestinationStatus, value);
    }

    private void InitializeWave66VisualOnboardingState()
    {
        DetectedBackupLocations = tapalOnboardingGate.DetectBackupLocations();
        var route = tapalOnboardingGate.EvaluateStartupRoute();
        var persisted = tapalOnboardingGate.CurrentState;

        selectedBackupProvider = persisted.BackupProvider == InnvtBackupProvider.InnvtOneFuture
            ? InnvtBackupProvider.LocalOnly
            : persisted.BackupProvider;
        backupCustomPath = persisted.BackupCustomPath;
        selectedBackupCadence = persisted.BackupCadence;

        switch (route)
        {
            case InnvtStartupRouteDecision.FirstTimeOnboarding:
                currentOnboardingState = OnboardingState.Active;
                isOnboardingOpen = true;
                isWhatsNewDialogOpen = false;
                break;

            case InnvtStartupRouteDecision.WhatsNewUpdate:
                currentOnboardingState = OnboardingState.Completed;
                isOnboardingOpen = false;
                isWhatsNewDialogOpen = true;
                break;

            default:
                currentOnboardingState = OnboardingState.Completed;
                isOnboardingOpen = false;
                isWhatsNewDialogOpen = false;
                break;
        }

        if (tapalOnboardingGate.TryResolveActiveBackupDirectory(out _, out var summary))
        {
            backupDestinationStatus = summary;
        }
    }

    [RelayCommand]
    private async Task CompleteVisualOnboardingAsync(InnvtOnboardingCompletionArgs? args)
    {
        if (args is not null)
        {
            if (args.BackupProvider == InnvtBackupProvider.CustomFolder &&
                string.IsNullOrWhiteSpace(args.BackupCustomPath))
            {
                BackupDestinationStatus = "Please choose or enter a backup folder path, or tap Set up later.";
                return;
            }

            SelectedBackupProvider = args.BackupProvider;
            BackupCustomPath = args.BackupCustomPath;
            SelectedBackupCadence = args.BackupCadence;
        }

        await StartOnboardingNavigationAsync(OnboardingNavigationAction.SkipAll);
    }

    [RelayCommand]
    private void StartQuickProviderSetup(string? providerId)
    {
        TryPersistStep2BackupPreference();

        var targetId = string.IsNullOrWhiteSpace(providerId) ? null : providerId.Trim();
        var profile = targetId is null
            ? null
            : Onboarding.ProviderOptions.FirstOrDefault(p =>
                string.Equals(p.Id, targetId, StringComparison.OrdinalIgnoreCase));
        var card = targetId is null
            ? null
            : Onboarding.ProviderChoiceCards.FirstOrDefault(c =>
                string.Equals(c.ProviderId, targetId, StringComparison.OrdinalIgnoreCase));

        _ = RunSynchronousOnboardingAction(original =>
        {
            if (!GetStartedCore(original))
            {
                return false;
            }

            if (profile is null)
            {
                return true;
            }

            var display = card?.Title ?? profile.DisplayName;
            return SelectOnboardingProviderOwned(original, profile, card, display);
        }, "Guided setup started");
    }

    [RelayCommand]
    private void DismissWhatsNew()
    {
        tapalOnboardingGate.MarkWhatsNewSeen();
        IsWhatsNewDialogOpen = false;
        StatusText = "Mailbox ready";
        AddAudit("User", "What's New acknowledged", $"Version {TapalOnboardingGateService.CurrentAppVersion}");
    }

    [RelayCommand]
    private void ShowWhatsNew()
    {
        IsWhatsNewDialogOpen = true;
        StatusText = $"What's New in Tapal v{TapalOnboardingGateService.CurrentAppVersion}";
    }

    [RelayCommand]
    private void SaveBackupPreference()
    {
        if (SelectedBackupProvider == InnvtBackupProvider.CustomFolder &&
            string.IsNullOrWhiteSpace(BackupCustomPath))
        {
            BackupDestinationStatus = "Please enter or choose a custom backup folder path, or reset to This Device Only.";
            return;
        }

        tapalOnboardingGate.UpdateBackupPreference(
            SelectedBackupProvider,
            SelectedBackupProvider == InnvtBackupProvider.CustomFolder ? BackupCustomPath?.Trim() : null,
            SelectedBackupCadence);

        DetectedBackupLocations = tapalOnboardingGate.DetectBackupLocations();
        OnPropertyChanged(nameof(DetectedBackupLocations));
        BackupDestinationStatus = tapalOnboardingGate.TryResolveActiveBackupDirectory(out var resolvedPath, out var detail)
            ? $"Saved: {detail} ({resolvedPath})"
            : $"Saved preference ({BackupPreferenceSummary}) — destination folder will be created on export.";
        StatusText = "Backup destination saved";
        AddAudit("User", "Backup destination updated", BackupPreferenceSummary);
    }

    [RelayCommand]
    private void UseLocalBackupOnly()
    {
        SelectedBackupProvider = InnvtBackupProvider.LocalOnly;
        BackupCustomPath = null;
        SaveBackupPreference();
    }

    [RelayCommand]
    private void BrowseBackupFolder()
    {
        SelectedBackupProvider = InnvtBackupProvider.CustomFolder;
        BackupFolderPickerRequested?.Invoke(this, EventArgs.Empty);
    }

    internal void ApplySelectedBackupFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return;
        }

        SelectedBackupProvider = InnvtBackupProvider.CustomFolder;
        BackupCustomPath = folderPath.Trim();
        BackupDestinationStatus = $"Selected folder: {BackupCustomPath}";
    }

    private void TryPersistStep2BackupPreference()
    {
        if (SelectedBackupProvider == InnvtBackupProvider.CustomFolder &&
            string.IsNullOrWhiteSpace(BackupCustomPath))
        {
            SelectedBackupProvider = InnvtBackupProvider.LocalOnly;
            BackupCustomPath = null;
        }

        tapalOnboardingGate.UpdateBackupPreference(
            SelectedBackupProvider,
            SelectedBackupProvider == InnvtBackupProvider.CustomFolder ? BackupCustomPath?.Trim() : null,
            SelectedBackupCadence);
    }

    private void CompleteWave33OnboardingGate()
    {
        if (SelectedBackupProvider == InnvtBackupProvider.CustomFolder &&
            string.IsNullOrWhiteSpace(BackupCustomPath))
        {
            SelectedBackupProvider = InnvtBackupProvider.LocalOnly;
            BackupCustomPath = null;
        }

        tapalOnboardingGate.CompleteOnboarding(
            SelectedBackupProvider,
            SelectedBackupProvider == InnvtBackupProvider.CustomFolder ? BackupCustomPath?.Trim() : null,
            SelectedBackupCadence);
        IsWhatsNewDialogOpen = false;
        if (tapalOnboardingGate.TryResolveActiveBackupDirectory(out _, out var detail))
        {
            BackupDestinationStatus = detail;
        }
    }
}
