// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 Tapal Foundation contributors.

using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Onboarding;
using Innvt.Framework.Avalonia.Controls;
using Innvt.Framework.Avalonia.Controls.Onboarding;
using Tapal.App.Diagnostics;
using Tapal.App.Services;
using Tapal.Data.Store;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private InnvtOnboardingStep onboardingFlowStep = InnvtOnboardingStep.Welcome;
    private InnvtBackupProvider selectedBackupProvider = InnvtBackupProvider.LocalOnly;
    private string? backupCustomPath;
    private InnvtBackupCadence selectedBackupCadence = InnvtBackupCadence.Daily;
    private bool isWhatsNewDialogOpen;
    private bool isLocalStoreRecoveryBusy;
    private string backupDestinationStatus = "Encrypted on this device until you choose another destination.";

    public event EventHandler? BackupFolderPickerRequested;
    public event EventHandler? QuitApplicationRequested;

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
        set
        {
            if (SetProperty(ref isWhatsNewDialogOpen, value))
            {
                OnPropertyChanged(nameof(ActiveStartupStage));
            }
        }
    }

    public bool IsStartupRecoveryActive => !initialized && (MailLoading.IsError || isLocalStoreRecoveryBusy);

    public bool IsInitializedMailErrorState => initialized && MailLoading.IsError;

    public InnvtStartupStage ActiveStartupStage =>
        IsStartupRecoveryActive
            ? InnvtStartupStage.StartupRecovery
            : IsOnboardingWizardOpen
                ? InnvtStartupStage.FirstTimeOnboarding
                : IsWhatsNewDialogOpen
                    ? InnvtStartupStage.WhatsNew
                    : InnvtStartupStage.Workspace;

    public bool IsStartupRecoveryBusy => !initialized && isLocalStoreRecoveryBusy;

    public string StartupRecoveryBusyMessage =>
        IsStartupRecoveryBusy ? MailLoading.Detail : string.Empty;

    public InnvtStartupRecoveryReason StartupRecoveryReason
    {
        get
        {
            if (isMissingEncryptionKeyStartupFailure)
            {
                return InnvtStartupRecoveryReason.KeychainUnavailable;
            }

            if (startupStorageFailure?.Kind == LocalStoreFailureKind.Corrupt)
            {
                return InnvtStartupRecoveryReason.ProfileCorruptOrLocked;
            }

            var detail = MailLoading.Detail ?? string.Empty;
            if (detail.Contains("Keychain", StringComparison.OrdinalIgnoreCase) ||
                detail.Contains("secure store", StringComparison.OrdinalIgnoreCase))
            {
                return InnvtStartupRecoveryReason.KeychainUnavailable;
            }

            return InnvtStartupRecoveryReason.UnknownStartupFailure;
        }
    }

    public string StartupRecoveryTitle =>
        isMissingEncryptionKeyStartupFailure
            ? "Your mailbox needs a fresh start"
            : startupStorageFailure?.Kind == LocalStoreFailureKind.Corrupt
                ? "Your local mailbox needs recovery"
                : "We couldn't open your local mailbox";

    public string StartupRecoverySummary =>
        isMissingEncryptionKeyStartupFailure
            ? "Tapal found an older local mailbox from a previous build. Your existing files will be safely backed up before starting fresh."
            : startupStorageFailure?.Kind == LocalStoreFailureKind.Corrupt
                ? "Tapal couldn't open the local mailbox cache. Your existing files are untouched and will be safely backed up before rebuilding."
                : "Your saved files haven't been changed. Try again, or expand technical details below.";

    public string StartupRecoveryTechnicalDetails =>
        IsStartupRecoveryActive ? MailLoading.Detail : string.Empty;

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

    [RelayCommand]
    private void QuitApplication() => QuitApplicationRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private async Task ExecuteStartupArchiveAndStartFreshAsync()
    {
        if (!CanPreserveAndRebuildLocalMailbox)
        {
            return;
        }

        if (!isLocalStoreRecoveryConfirmationOpen)
        {
            RequestLocalStoreRecovery();
        }

        await ConfirmLocalStoreRecoveryAsync();
    }

    private void NotifyStartupRecoveryPresentationChanged(Func<bool>? owns = null)
    {
        if (owns?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsStartupRecoveryActive));
        if (owns?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsInitializedMailErrorState));
        if (owns?.Invoke() == false) return;
        OnPropertyChanged(nameof(ActiveStartupStage));
        if (owns?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsStartupRecoveryBusy));
        if (owns?.Invoke() == false) return;
        OnPropertyChanged(nameof(StartupRecoveryBusyMessage));
        if (owns?.Invoke() == false) return;
        OnPropertyChanged(nameof(StartupRecoveryReason));
        if (owns?.Invoke() == false) return;
        OnPropertyChanged(nameof(StartupRecoveryTitle));
        if (owns?.Invoke() == false) return;
        OnPropertyChanged(nameof(StartupRecoverySummary));
        if (owns?.Invoke() == false) return;
        OnPropertyChanged(nameof(StartupRecoveryTechnicalDetails));
    }

    private void ResetOnboardingForFreshStart(string? recoveryId)
    {
        tapalOnboardingGate.ResetForFreshStart();

        // Safely archive any pre-Wave-33 onboarding-state.json alongside the recovery snapshot
        // so RestoreOnboardingStateAsync sees a clean fresh-start state without deleting user files.
        var configDir = platformServices.Paths.ConfigDirectory;
        if (!string.IsNullOrWhiteSpace(configDir))
        {
            var legacyStatePath = Path.Combine(configDir, "onboarding-state.json");
            try
            {
                if (File.Exists(legacyStatePath) &&
                    (File.GetAttributes(legacyStatePath) & FileAttributes.ReparsePoint) == 0)
                {
                    var folderName = string.IsNullOrWhiteSpace(recoveryId)
                        ? $"legacy-key-archive-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}"
                        : recoveryId;
                    var configArchiveDir = Path.Combine(
                        platformServices.Paths.DataDirectory,
                        "recovery",
                        folderName,
                        "config");
                    Directory.CreateDirectory(configArchiveDir);
                    if (!OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(
                            configArchiveDir,
                            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    }

                    var archivedPath = Path.Combine(configArchiveDir, "onboarding-state.json");
                    try
                    {
                        File.Move(legacyStatePath, archivedPath, overwrite: true);
                    }
                    catch (IOException)
                    {
                        File.Copy(legacyStatePath, archivedPath, overwrite: true);
                        File.Delete(legacyStatePath);
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                AppStartupTrace.WriteException("MainWindowViewModel: archiving legacy onboarding state failed", error);
            }
        }

        completedOnboardingStepIds.Clear();
        skippedOnboardingStepIds.Clear();
        SelectedBackupProvider = InnvtBackupProvider.LocalOnly;
        BackupCustomPath = null;
        SelectedBackupCadence = InnvtBackupCadence.Daily;
        OnboardingFlowStep = InnvtOnboardingStep.Welcome;
        IsWhatsNewDialogOpen = false;
        BackupDestinationStatus = "Encrypted on this device until you choose another destination.";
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
