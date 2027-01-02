// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 Tapal Foundation contributors.

using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Onboarding;
using Innvt.Framework.Avalonia.Controls;
using Innvt.Framework.Avalonia.Controls.Onboarding;
using Innvt.Framework.Core.Onboarding;
using Tapal.App.Diagnostics;
using Tapal.App.Services;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private InnvtOnboardingStep onboardingFlowStep = InnvtOnboardingStep.Welcome;
    private string? selectedQuickStartProviderId;
    private bool isQuickStartPasswordRevealed;
    private bool isQuickStartServerSettingsExpanded;
    private InnvtBackupProvider selectedBackupProvider = InnvtBackupProvider.LocalOnly;
    private string? backupCustomPath;
    private InnvtBackupCadence selectedBackupCadence = InnvtBackupCadence.Daily;
    private InnvtBackupProvider activeBackupProvider = InnvtBackupProvider.LocalOnly;
    private string? activeBackupDirectoryPath;
    private InnvtBackupCadence activeBackupCadence = InnvtBackupCadence.Daily;
    private DateTimeOffset? lastBackupUtc;
    private long? lastBackupSizeBytes;
    private bool isBackupDestinationPickerOpen;
    private InnvtBackupOldDestinationDisposition pendingBackupOldDisposition =
        InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit;
    private InnvtBackupMigrationResult? backupMigrationStatusResult;
    private InnvtBackupMigrationResult? lastAppliedBackupMigrationResult;
    private bool isWhatsNewDialogOpen;
    private bool isLocalStoreRecoveryBusy;
    private string? startupRecoveryStatusMessage;
    private string backupDestinationStatus = "Encrypted on this device until you choose another destination.";

    public event EventHandler? BackupFolderPickerRequested;
    public event EventHandler? QuitApplicationRequested;

    public InnvtOnboardingStep OnboardingFlowStep
    {
        get => onboardingFlowStep;
        set
        {
            if (SetProperty(ref onboardingFlowStep, value))
            {
                if (value != InnvtOnboardingStep.ProductQuickStart && selectedQuickStartProviderId is not null)
                {
                    ResetQuickStartUiState();
                }
                else
                {
                    NotifyQuickStartPresentationChanged();
                }
            }
        }
    }

    public string? SelectedQuickStartProviderId
    {
        get => selectedQuickStartProviderId;
        private set
        {
            if (SetProperty(ref selectedQuickStartProviderId, value))
            {
                NotifyQuickStartPresentationChanged();
            }
        }
    }

    public bool IsOnboardingQuickStartPickerVisible => selectedQuickStartProviderId is null;

    public bool IsOnboardingQuickStartFormVisible => selectedQuickStartProviderId is not null;

    public bool IsQuickStartOtherEmailSelected =>
        string.Equals(selectedQuickStartProviderId, "custom-imap-smtp", StringComparison.OrdinalIgnoreCase);

    public bool IsQuickStartPasswordRevealed
    {
        get => isQuickStartPasswordRevealed;
        set
        {
            if (SetProperty(ref isQuickStartPasswordRevealed, value))
            {
                OnPropertyChanged(nameof(OnboardingSecretPasswordChar));
                OnPropertyChanged(nameof(OnboardingPasswordToggleLabel));
            }
        }
    }

    public char OnboardingSecretPasswordChar => isQuickStartPasswordRevealed ? '\0' : '*';

    public string OnboardingPasswordToggleLabel => isQuickStartPasswordRevealed ? "Hide" : "Show";

    public bool IsQuickStartServerSettingsExpanded
    {
        get => isQuickStartServerSettingsExpanded;
        set => SetProperty(ref isQuickStartServerSettingsExpanded, value);
    }

    public bool HasQuickStartDetectedBadge =>
        IsOnboardingQuickStartFormVisible &&
        ((IsQuickStartOtherEmailSelected && Onboarding.HasUsableEmailAddress) ||
         (string.Equals(selectedQuickStartProviderId, "gmail", StringComparison.OrdinalIgnoreCase) &&
          string.Equals(Onboarding.SelectedProvider.Id, "gmail-imap", StringComparison.OrdinalIgnoreCase)));

    public string QuickStartDetectedBadgeText =>
        string.Equals(selectedQuickStartProviderId, "gmail", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Onboarding.SelectedProvider.Id, "gmail-imap", StringComparison.OrdinalIgnoreCase)
            ? "App Password"
            : Onboarding.DetectedMailServiceBadge;

    public bool IsQuickStartOAuthPrimaryVisible =>
        IsOnboardingQuickStartFormVisible &&
        Onboarding.IsNativeOAuthProvider &&
        Onboarding.IsSelectedProviderNativeOAuthConfigured;

    public bool IsQuickStartCredentialFormVisible =>
        IsOnboardingQuickStartFormVisible &&
        !Onboarding.IsSelectedProviderUnconfiguredOAuthNoticeVisible;

    public bool IsQuickStartSecretFieldVisible =>
        IsOnboardingQuickStartFormVisible &&
        !Onboarding.IsNativeOAuthProvider;

    public bool HasAccountSetupStatusMessage =>
        !string.IsNullOrWhiteSpace(AccountSetupStatus) &&
        !IsAccountSetupRecoveryVisible;

    public string OnboardingQuickStartTitle => selectedQuickStartProviderId switch
    {
        "gmail" => "Connect Gmail",
        "icloud" => "Connect iCloud Mail",
        "microsoft-graph" => "Connect Outlook / Microsoft 365",
        "custom-imap-smtp" => "Connect another account",
        _ => "Connect your email"
    };

    public string OnboardingQuickStartSubtitle => selectedQuickStartProviderId switch
    {
        "gmail" when string.Equals(Onboarding.SelectedProvider.Id, "gmail-imap", StringComparison.OrdinalIgnoreCase) =>
            "Enter your Gmail address and a 16-character Google App Password (requires Google 2-Step Verification).",
        "gmail" =>
            "Sign in with Google in your browser — your Google password stays with Google.",
        "icloud" =>
            "Enter your Apple Account email and an App-Specific Password from account.apple.com.",
        "microsoft-graph" when Onboarding.IsMicrosoftOAuthConfigured =>
            "Sign in securely with Microsoft in your browser.",
        "microsoft-graph" =>
            "Microsoft sign-in will be enabled once Microsoft app credentials are configured for this build.",
        "custom-imap-smtp" =>
            "Enter your email and password. Known hosts are detected automatically.",
        _ => "Add your first account now, or open Tapal and set it up anytime."
    };

    private void InitializeQuickStartOnboardingSubscriptions()
    {
        Onboarding.PropertyChanged += OnOnboardingQuickStartInputPropertyChanged;
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(AccountSetupStatus) or nameof(IsAccountSetupRecoveryVisible))
            {
                OnPropertyChanged(nameof(HasAccountSetupStatusMessage));
            }
        };
    }

    private void OnOnboardingQuickStartInputPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(OnboardingViewModel.SelectedProvider) or
            nameof(OnboardingViewModel.HasUsableEmailAddress) or
            nameof(OnboardingViewModel.IsManualServerEntry) or
            nameof(OnboardingViewModel.IsNativeOAuthProvider) or
            nameof(OnboardingViewModel.IsSelectedProviderNativeOAuthConfigured) or
            nameof(OnboardingViewModel.IsSelectedProviderUnconfiguredOAuthNoticeVisible) or
            nameof(OnboardingViewModel.DetectedMailServiceBadge) or
            nameof(OnboardingViewModel.SelectedAuthenticationKind))
        {
            if (IsQuickStartOtherEmailSelected &&
                Onboarding.HasUsableEmailAddress &&
                Onboarding.IsManualServerEntry &&
                !isQuickStartServerSettingsExpanded)
            {
                IsQuickStartServerSettingsExpanded = true;
            }
            else if (IsQuickStartOtherEmailSelected &&
                     Onboarding.HasUsableEmailAddress &&
                     !Onboarding.IsManualServerEntry &&
                     args.PropertyName == nameof(OnboardingViewModel.SelectedProvider))
            {
                IsQuickStartServerSettingsExpanded = false;
            }

            NotifyQuickStartPresentationChanged();
        }
    }

    private void NotifyQuickStartPresentationChanged()
    {
        OnPropertyChanged(nameof(IsOnboardingQuickStartPickerVisible));
        OnPropertyChanged(nameof(IsOnboardingQuickStartFormVisible));
        OnPropertyChanged(nameof(IsQuickStartOtherEmailSelected));
        OnPropertyChanged(nameof(HasQuickStartDetectedBadge));
        OnPropertyChanged(nameof(QuickStartDetectedBadgeText));
        OnPropertyChanged(nameof(IsQuickStartOAuthPrimaryVisible));
        OnPropertyChanged(nameof(IsQuickStartCredentialFormVisible));
        OnPropertyChanged(nameof(IsQuickStartSecretFieldVisible));
        OnPropertyChanged(nameof(OnboardingQuickStartTitle));
        OnPropertyChanged(nameof(OnboardingQuickStartSubtitle));
        OnPropertyChanged(nameof(HasAccountSetupStatusMessage));
    }

    private void ResetQuickStartUiState()
    {
        SelectedQuickStartProviderId = null;
        IsQuickStartPasswordRevealed = false;
        IsQuickStartServerSettingsExpanded = false;
        Onboarding.SetQuickStartProviderLock(false);
        Onboarding.IsAdvancedServerSettingsOpen = false;
        ClearAccountSetupRecovery();
        AccountSetupStatus = string.Empty;
    }

    public IReadOnlyList<InnvtOnboardingStoryItem> OnboardingStoryItems =>
        TapalOnboardingGateService.DefaultStoryItems;

    public string OnboardingTermsSummary =>
        TapalOnboardingGateService.TermsSummaryText;

    public IReadOnlyList<InnvtTermsHighlight> OnboardingTermsHighlights =>
        TapalOnboardingGateService.DefaultTermsHighlights;

    public string OnboardingFullAgreementText =>
        TapalOnboardingGateService.FullAgreementText;

    public string OnboardingFullTermsUrl =>
        TapalOnboardingGateService.FullTermsUrl;

    public IReadOnlyList<InnvtDetectedBackupLocation> DetectedBackupLocations { get; private set; } = [];

    public InnvtBackupProvider ActiveBackupProvider
    {
        get => activeBackupProvider;
        private set => SetProperty(ref activeBackupProvider, value);
    }

    public string? ActiveBackupDirectoryPath
    {
        get => activeBackupDirectoryPath;
        private set => SetProperty(ref activeBackupDirectoryPath, value);
    }

    public InnvtBackupCadence ActiveBackupCadence
    {
        get => activeBackupCadence;
        private set => SetProperty(ref activeBackupCadence, value);
    }

    public DateTimeOffset? LastBackupUtc
    {
        get => lastBackupUtc;
        private set => SetProperty(ref lastBackupUtc, value);
    }

    public long? LastBackupSizeBytes
    {
        get => lastBackupSizeBytes;
        private set => SetProperty(ref lastBackupSizeBytes, value);
    }

    public bool IsBackupDestinationPickerOpen
    {
        get => isBackupDestinationPickerOpen;
        set => SetProperty(ref isBackupDestinationPickerOpen, value);
    }

    public InnvtBackupOldDestinationDisposition PendingBackupOldDisposition
    {
        get => pendingBackupOldDisposition;
        set => SetProperty(ref pendingBackupOldDisposition, value);
    }

    public InnvtBackupMigrationResult? BackupMigrationStatusResult
    {
        get => backupMigrationStatusResult;
        set => SetProperty(ref backupMigrationStatusResult, value);
    }

    internal InnvtBackupMigrationResult? LastAppliedBackupMigrationResult => lastAppliedBackupMigrationResult;

    internal TapalBackupMigrationService? TryGetBackupMigrationService()
    {
        if (injectedBackupMigrationService is not null)
        {
            return injectedBackupMigrationService;
        }

        if (ownedBackupMigrationService is not null)
        {
            return ownedBackupMigrationService;
        }

        if (localStore is not SqliteLocalMailStore sqliteStore)
        {
            return null;
        }

        ownedBackupMigrationService = new TapalBackupMigrationService(
            platformServices,
            sqliteStore,
            tapalOnboardingGate,
            accountSettingsBackupService);
        return ownedBackupMigrationService;
    }

    public InnvtBackupDestinationMigrationCoordinator BackupMigrationCoordinator =>
        TryGetBackupMigrationService()?.Coordinator
        ?? throw new InvalidOperationException("Live backup switching requires SqliteLocalMailStore.");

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

    public string? StartupRecoveryStatusMessage => startupRecoveryStatusMessage;

    public bool IsDowngradeStartupFailure =>
        startupStorageFailure is not null &&
        SqliteLocalMailStore.IsDowngradeRequiredException(startupStorageFailure);

    public bool IsMigrationRestoredStartupFailure =>
        startupStorageFailure is not null &&
        SqliteLocalMailStore.IsMigrationFailedRestoredException(startupStorageFailure);

    private TapalOnboardingGateService.TapalDetectedBackupInfo? DetectedStartupRecoveryBackup =>
        IsStartupRecoveryActive &&
        !IsDowngradeStartupFailure &&
        tapalOnboardingGate.TryDetectLatestRecoveryBackup(out var found)
            ? found
            : null;

    public bool CanRestoreStartupFromBackup =>
        !isLocalStoreRecoveryBusy && DetectedStartupRecoveryBackup is not null;

    public string? StartupRecoveryBackupSummary =>
        DetectedStartupRecoveryBackup?.SummaryPreview;

    public InnvtStartupRecoveryReason StartupRecoveryReason
    {
        get
        {
            if (IsDowngradeStartupFailure)
            {
                return InnvtStartupRecoveryReason.DowngradeRequired;
            }

            if (IsMigrationRestoredStartupFailure)
            {
                return InnvtStartupRecoveryReason.MigrationFailedRestored;
            }

            if (isMissingEncryptionKeyStartupFailure)
            {
                return InnvtStartupRecoveryReason.KeychainUnavailable;
            }

            if (startupStorageFailure?.Kind == LocalStoreFailureKind.Corrupt)
            {
                return CanRestoreStartupFromBackup
                    ? InnvtStartupRecoveryReason.BackupAvailable
                    : InnvtStartupRecoveryReason.ProfileCorruptOrLocked;
            }

            var detail = MailLoading.Detail ?? string.Empty;
            if (detail.Contains("Keychain", StringComparison.OrdinalIgnoreCase) ||
                detail.Contains("secure store", StringComparison.OrdinalIgnoreCase))
            {
                return InnvtStartupRecoveryReason.KeychainUnavailable;
            }

            return CanRestoreStartupFromBackup
                ? InnvtStartupRecoveryReason.BackupAvailable
                : InnvtStartupRecoveryReason.UnknownStartupFailure;
        }
    }

    public string StartupRecoveryTitle =>
        StartupRecoveryReason switch
        {
            InnvtStartupRecoveryReason.DowngradeRequired => "Update Tapal to open this mailbox",
            InnvtStartupRecoveryReason.MigrationFailedRestored => "Update paused — your mailbox is safe",
            InnvtStartupRecoveryReason.BackupAvailable => "Restore your local mailbox",
            InnvtStartupRecoveryReason.ProfileCorruptOrLocked => "Your local mailbox needs recovery",
            InnvtStartupRecoveryReason.KeychainUnavailable when isMissingEncryptionKeyStartupFailure => "We couldn't unlock your local mailbox",
            _ => "We couldn't open your local mailbox",
        };

    public string StartupRecoverySummary =>
        StartupRecoveryReason switch
        {
            InnvtStartupRecoveryReason.DowngradeRequired =>
                "This local database was saved by a newer version of Tapal. Your existing files are untouched — install the latest version to continue without losing any mail or tasks.",
            InnvtStartupRecoveryReason.MigrationFailedRestored =>
                "A database update could not finish cleanly, so Tapal automatically restored your pre-update snapshot with zero data loss. Try again or inspect technical details below.",
            InnvtStartupRecoveryReason.BackupAvailable =>
                "Tapal couldn't finish opening the active local mailbox, and a verified backup is ready to restore. Your existing files remain untouched until you choose to restore.",
            InnvtStartupRecoveryReason.KeychainUnavailable when isMissingEncryptionKeyStartupFailure =>
                "Your saved mailbox files haven't been changed. Check system security permissions and try again, or restore from a verified backup if available.",
            InnvtStartupRecoveryReason.ProfileCorruptOrLocked =>
                "Tapal couldn't open the local mailbox right now. Your existing files haven't been changed — try again, restore from a verified backup, or expand technical details below.",
            _ => "Your saved files haven't been changed. Try again, or expand technical details below.",
        };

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
        activeBackupProvider = selectedBackupProvider;
        activeBackupCadence = selectedBackupCadence;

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

        if (tapalOnboardingGate.TryResolveActiveBackupDirectory(out var resolvedPath, out var summary))
        {
            activeBackupDirectoryPath = resolvedPath;
            backupDestinationStatus = summary;
        }

        if (TryGetBackupMigrationService() is { } migrationSvc &&
            migrationSvc.TryReadActiveBackupSnapshotInfo(out var snapshotUtc, out var snapshotBytes))
        {
            lastBackupUtc = snapshotUtc;
            lastBackupSizeBytes = snapshotBytes;
        }
    }

    private void SyncBackupDestinationStateFromGate()
    {
        DetectedBackupLocations = tapalOnboardingGate.DetectBackupLocations();
        OnPropertyChanged(nameof(DetectedBackupLocations));

        var persisted = tapalOnboardingGate.CurrentState;
        SelectedBackupProvider = persisted.BackupProvider == InnvtBackupProvider.InnvtOneFuture
            ? InnvtBackupProvider.LocalOnly
            : persisted.BackupProvider;
        BackupCustomPath = persisted.BackupCustomPath;
        SelectedBackupCadence = persisted.BackupCadence;

        ActiveBackupProvider = SelectedBackupProvider;
        ActiveBackupCadence = SelectedBackupCadence;

        if (tapalOnboardingGate.TryResolveActiveBackupDirectory(out var resolvedPath, out var detail))
        {
            ActiveBackupDirectoryPath = resolvedPath;
            BackupDestinationStatus = $"Saved: {detail} ({resolvedPath})";
        }
        else
        {
            ActiveBackupDirectoryPath = null;
            BackupDestinationStatus = $"Saved preference ({BackupPreferenceSummary}) — destination folder will be created on export.";
        }

        if (TryGetBackupMigrationService() is { } migrationSvc &&
            migrationSvc.TryReadActiveBackupSnapshotInfo(out var snapshotUtc, out var snapshotBytes))
        {
            LastBackupUtc = snapshotUtc;
            LastBackupSizeBytes = snapshotBytes;
        }
    }

    public bool TryValidateBackupDestinationChange(
        InnvtBackupDestinationChangeRequestedArgs args,
        out InnvtBackupMigrationResult? failureResult)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.TargetProvider == InnvtBackupProvider.CustomFolder &&
            string.IsNullOrWhiteSpace(args.CustomFolderPath))
        {
            failureResult = new InnvtBackupMigrationResult
            {
                Status = InnvtBackupMigrationStatus.DestinationUnavailable,
                Message = "Please choose or enter a backup folder path before switching.",
                ActiveEndpoint = TryGetBackupMigrationService()?.ResolveCurrentActiveEndpoint()
            };
            return false;
        }

        try
        {
            _ = tapalOnboardingGate.ResolveBackupDirectoryFor(args.TargetProvider, args.CustomFolderPath);
            failureResult = null;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            failureResult = new InnvtBackupMigrationResult
            {
                Status = InnvtBackupMigrationStatus.DestinationUnavailable,
                Message = ex.Message,
                ActiveEndpoint = TryGetBackupMigrationService()?.ResolveCurrentActiveEndpoint()
            };
            return false;
        }
    }

    public Task<InnvtBackupMigrationRequest> BuildBackupMigrationRequestAsync(
        InnvtBackupDestinationChangeRequestedArgs args,
        CancellationToken cancellationToken = default)
    {
        var migrationSvc = TryGetBackupMigrationService()
            ?? throw new InvalidOperationException("Live backup switching requires SqliteLocalMailStore.");
        return migrationSvc.BuildMigrationRequestAsync(
            args,
            InnvtBackupTargetConflictResolution.Prompt,
            cancellationToken);
    }

    public async Task ApplyBackupMigrationResultAsync(
        InnvtBackupMigrationResult result,
        bool wasRestoreFromTarget = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        lastAppliedBackupMigrationResult = result;
        BackupMigrationStatusResult = result;

        if (result.IsSuccess)
        {
            SyncBackupDestinationStateFromGate();
            if (result.CommittedManifest is { } committedManifest)
            {
                LastBackupUtc = committedManifest.CreatedUtc;
                LastBackupSizeBytes = committedManifest.Files.Sum(static f => f.SizeBytes);
            }

            IsBackupDestinationPickerOpen = false;
            var statusDetail = string.IsNullOrWhiteSpace(result.AsyncCloudSyncNote)
                ? result.Message
                : $"{result.Message} {result.AsyncCloudSyncNote}";
            BackupDestinationStatus = statusDetail;
            StatusText = wasRestoreFromTarget
                ? "Mailbox restored from backup"
                : "Backup destination updated";
            AddAudit(
                "User",
                wasRestoreFromTarget ? "Backup restored" : "Backup destination switched",
                result.ActiveEndpoint?.DirectoryPath ?? BackupPreferenceSummary);

            if (wasRestoreFromTarget && initialized)
            {
                await ReloadAccountsAsync(cancellationToken).ConfigureAwait(true);
            }
        }
        else if (result.Status != InnvtBackupMigrationStatus.TargetBackupConflict)
        {
            BackupDestinationStatus = result.Message;
            StatusText = result.Status == InnvtBackupMigrationStatus.Cancelled
                ? "Backup switch cancelled"
                : "Backup switch paused";
            AddAudit(
                "TAPAL",
                "Backup destination switch incomplete",
                result.Message);
        }
    }

    private async Task RecoverInterruptedBackupMigrationOnStartupAsync(CancellationToken cancellationToken)
    {
        var migrationSvc = TryGetBackupMigrationService();
        if (migrationSvc is null)
        {
            return;
        }

        try
        {
            var report = await migrationSvc.RecoverInterruptedMigrationAsync(cancellationToken).ConfigureAwait(true);
            if (report.FoundInterruptedMigration || report.CleanedStagingDirectoriesCount > 0)
            {
                AppStartupTrace.Write($"MainWindowViewModel: backup migration recovery -> {report.Message}");
                SyncBackupDestinationStateFromGate();
                BackupDestinationStatus = report.Message;
                AddAudit("TAPAL", "Backup migration recovery", report.Message);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppStartupTrace.WriteException("MainWindowViewModel: startup backup migration recovery failed", ex);
        }
    }

    [RelayCommand]
    private async Task BackupNowAsync(CancellationToken cancellationToken)
    {
        var migrationSvc = TryGetBackupMigrationService();
        if (migrationSvc is null)
        {
            BackupDestinationStatus = "Live backup export is unavailable for this store.";
            return;
        }

        var outcome = await migrationSvc.BackupNowAsync(cancellationToken).ConfigureAwait(true);
        lastAppliedBackupMigrationResult = outcome.MigrationResult;
        BackupMigrationStatusResult = outcome.MigrationResult;
        if (outcome.Succeeded)
        {
            SyncBackupDestinationStateFromGate();
            if (outcome.CompletedUtc is { } ts)
            {
                LastBackupUtc = ts;
            }

            if (outcome.TotalBytes is { } size)
            {
                LastBackupSizeBytes = size;
            }

            BackupDestinationStatus = string.IsNullOrWhiteSpace(outcome.MigrationResult.AsyncCloudSyncNote)
                ? outcome.Message
                : $"{outcome.Message} {outcome.MigrationResult.AsyncCloudSyncNote}";
            StatusText = "Encrypted backup saved";
            AddAudit("User", "Encrypted backup exported", outcome.DirectoryPath ?? BackupPreferenceSummary);
        }
        else
        {
            BackupDestinationStatus = outcome.Message;
            StatusText = "Encrypted backup failed";
            AddAudit("TAPAL", "Encrypted backup failed", outcome.Message);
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

        var requestedId = string.IsNullOrWhiteSpace(providerId)
            ? "custom-imap-smtp"
            : providerId.Trim().ToLowerInvariant();
        var effectiveProfileId = requestedId switch
        {
            "gmail" => Onboarding.IsGmailOAuthConfigured ? "gmail" : "gmail-imap",
            _ => requestedId
        };
        var profile = ResolveQuickStartProfile(effectiveProfileId);
        var card = Onboarding.ProviderChoiceCards.FirstOrDefault(c =>
            string.Equals(c.ProviderId, requestedId, StringComparison.OrdinalIgnoreCase));

        OnboardingFlowStep = InnvtOnboardingStep.ProductQuickStart;
        ClearAccountSetupRecovery();
        AccountSetupStatus = string.Empty;
        IsQuickStartPasswordRevealed = false;
        Onboarding.IsAdvancedServerSettingsOpen = false;

        _ = RunSynchronousOnboardingAction(original =>
        {
            if (profile is null)
            {
                return true;
            }

            var lockProvider = requestedId is "gmail" or "icloud" or "microsoft-graph";
            var display = card?.Title ?? profile.DisplayName;
            return SelectOnboardingProviderOwned(original, profile, card, display, preserveProvider: lockProvider);
        }, "Guided setup started");

        SelectedQuickStartProviderId = requestedId;
        IsQuickStartServerSettingsExpanded = IsQuickStartOtherEmailSelected &&
            Onboarding.HasUsableEmailAddress && Onboarding.IsManualServerEntry;
    }

    [RelayCommand]
    private void BackToQuickStartProviders()
    {
        ResetQuickStartUiState();
        OnboardingFlowStep = InnvtOnboardingStep.ProductQuickStart;
        StatusText = "Choose a mail service";
    }

    [RelayCommand]
    private void ToggleQuickStartPasswordVisibility() =>
        IsQuickStartPasswordRevealed = !IsQuickStartPasswordRevealed;

    [RelayCommand]
    private void SwitchGmailToAppPassword()
    {
        var profile = ResolveQuickStartProfile("gmail-imap");
        if (profile is null)
        {
            return;
        }

        ClearAccountSetupRecovery();
        AccountSetupStatus = string.Empty;
        var card = Onboarding.ProviderChoiceCards.FirstOrDefault(c =>
            string.Equals(c.ProviderId, "gmail", StringComparison.OrdinalIgnoreCase));
        _ = RunSynchronousOnboardingAction(
            original => SelectOnboardingProviderOwned(original, profile, card, "Gmail", preserveProvider: true),
            "Gmail App Password setup");
        NotifyQuickStartPresentationChanged();
    }

    [RelayCommand]
    private async Task OpenAppPasswordGuideAsync()
    {
        var url = Onboarding.ExternalAppPasswordUrl;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return;
        }

        await platformServices.OpenExternalUriAsync(uri, CancellationToken.None);
    }

    private ProviderProfile? ResolveQuickStartProfile(string profileId) =>
        Onboarding.ProviderOptions.FirstOrDefault(p =>
            string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));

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

        SyncBackupDestinationStateFromGate();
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
        SyncBackupDestinationStateFromGate();
    }

    [RelayCommand]
    private void QuitApplication() => QuitApplicationRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private async Task ExecuteStartupRestoreFromBackupAsync()
    {
        if (statusPresentationActor is { IsCurrentActor: false })
        {
            throw new StatusPresentationAffinityException();
        }

        if (disposed || Volatile.Read(ref startupShutdownRequested) || isLocalStoreRecoveryBusy)
        {
            return;
        }

        if (IsDowngradeStartupFailure ||
            !tapalOnboardingGate.TryDetectLatestRecoveryBackup(out var backup) ||
            backup is null)
        {
            startupRecoveryStatusMessage = "No verified backup snapshot was found to restore.";
            NotifyStartupRecoveryPresentationChanged();
            return;
        }

        if (!backup.IsPreMigrationSnapshot || string.IsNullOrWhiteSpace(backup.SnapshotFilePath))
        {
            startupRecoveryStatusMessage =
                $"Verified backup manifest found at {backup.BackupDirectoryPath}. Open this folder or retry after confirming backup files.";
            NotifyStartupRecoveryPresentationChanged();
            return;
        }

        isLocalStoreRecoveryBusy = true;
        startupRecoveryStatusMessage = null;
        MailLoading.SetLoading("Restoring verified pre-update snapshot...");
        NotifyStartupRecoveryPresentationChanged();
        NotifyMailStateChanged();
        try
        {
            var result = await localStoreRecoveryService.RestorePreMigrationSnapshotAsync(
                backup.SnapshotFilePath,
                backup.ExpectedSha384,
                CancellationToken.None);
            startupStorageFailure = null;
            isMissingEncryptionKeyStartupFailure = false;
            isLocalStoreRecoveryConfirmationOpen = false;
            isLocalStoreRecoveryBusy = false;
            startupRecoveryStatusMessage = "Pre-update snapshot restored. Reopening your mailbox...";
            StatusText = "Local mailbox restored from pre-update snapshot";
            NotifyLocalStoreRecoveryStateChanged();
            await InitializeAsync();
            if (initialized)
            {
                startupRecoveryStatusMessage = null;
                NotifyStartupRecoveryPresentationChanged();
            }

            AddAudit(
                "TAPAL",
                "Snapshot restored",
                $"Snapshot {result.RecoveryId}; {result.PreservedItemCount} previous file(s) archived");
        }
        catch (Exception exception) when (
            IsStartupStorageFailure(exception) || exception is InvalidDataException or IOException)
        {
            isLocalStoreRecoveryBusy = false;
            startupStorageFailure = exception as LocalStoreFailureException ?? startupStorageFailure;
            isMissingEncryptionKeyStartupFailure = SqliteLocalMailStore.IsMissingMailboxEncryptionKeyException(exception);
            var detail = DescribeStartupFailure(exception);
            startupRecoveryStatusMessage = $"Could not restore snapshot: {exception.Message}";
            MailLoading.SetError(detail);
            StatusText = "Local mailbox recovery needs attention";
            AccountSetupStatus = detail;
            NotifyMailStateChanged();
            NotifyLocalStoreRecoveryStateChanged();
        }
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
        OnPropertyChanged(nameof(StartupRecoveryStatusMessage));
        if (owns?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsDowngradeStartupFailure));
        if (owns?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsMigrationRestoredStartupFailure));
        if (owns?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanRestoreStartupFromBackup));
        if (owns?.Invoke() == false) return;
        OnPropertyChanged(nameof(StartupRecoveryBackupSummary));
        if (owns?.Invoke() == false) return;
        OnPropertyChanged(nameof(StartupRecoveryReason));
        if (owns?.Invoke() == false) return;
        OnPropertyChanged(nameof(StartupRecoveryTitle));
        if (owns?.Invoke() == false) return;
        OnPropertyChanged(nameof(StartupRecoverySummary));
        if (owns?.Invoke() == false) return;
        OnPropertyChanged(nameof(StartupRecoveryTechnicalDetails));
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
        SyncBackupDestinationStateFromGate();
    }
}

