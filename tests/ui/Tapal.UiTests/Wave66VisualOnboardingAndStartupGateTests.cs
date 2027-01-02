// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 Tapal Foundation contributors.

using System.Collections.Concurrent;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Microsoft.Data.Sqlite;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Onboarding;
using Innvt.Framework.Avalonia.Controls;
using Innvt.Framework.Avalonia.Controls.Onboarding;
using Innvt.Framework.Contracts.Crypto;
using Innvt.Framework.Core.Onboarding;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.App.Views;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Release;
using Xunit;

namespace Tapal.UiTests;

[CollectionDefinition("TapalWave66VisualOnboardingSequential", DisableParallelization = true)]
public sealed class TapalWave66VisualOnboardingCollectionDefinition
{
}

[Collection("TapalWave66VisualOnboardingSequential")]
public sealed class Wave66VisualOnboardingAndStartupGateTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task ReturningSameVersionUser_StartsDirectlyInWorkspace_WithZeroWelcomeFlashBeforeAndDuringInitialize()
    {
        await using var fixture = await Wave66TestFixture.CreateAsync(platform =>
        {
            TapalOnboardingGateService.MarkCompletedInConfigDirectory(
                platform.Paths.ConfigDirectory,
                InnvtBackupProvider.LocalOnly,
                InnvtBackupCadence.Daily,
                "0.5.9");

            var legacyPath = Path.Combine(platform.Paths.ConfigDirectory, "onboarding-state.json");
            File.WriteAllText(
                legacyPath,
                JsonSerializer.Serialize(
                    new PersistedOnboardingState(
                        OnboardingStateStore.CurrentSchemaVersion,
                        "completed",
                        ["welcome", "account", "privacy", "finish"],
                        [],
                        DateTimeOffset.UtcNow,
                        new PersistedPrivacyChoices(true, true, false, false, false)),
                    WebJson));
        });

        await fixture.OnActorAsync(async () =>
        {
            var vm = fixture.ViewModel;
            Assert.False(vm.IsFirstRunOnboardingActive);
            Assert.False(vm.IsOnboardingWizardOpen);
            Assert.True(vm.IsMailWorkspaceVisible);
            Assert.False(vm.IsWhatsNewDialogOpen);

            var flashedWelcome = false;
            var flashedWhatsNew = false;
            var hidWorkspace = false;

            void OnChanged(object? _, PropertyChangedEventArgs args)
            {
                if (args.PropertyName is nameof(MainWindowViewModel.IsFirstRunOnboardingActive) or nameof(MainWindowViewModel.IsOnboardingWizardOpen))
                {
                    if (vm.IsFirstRunOnboardingActive || vm.IsOnboardingWizardOpen)
                    {
                        flashedWelcome = true;
                    }
                }
                else if (args.PropertyName == nameof(MainWindowViewModel.IsWhatsNewDialogOpen))
                {
                    if (vm.IsWhatsNewDialogOpen)
                    {
                        flashedWhatsNew = true;
                    }
                }
                else if (args.PropertyName == nameof(MainWindowViewModel.IsMailWorkspaceVisible))
                {
                    if (!vm.IsMailWorkspaceVisible)
                    {
                        hidWorkspace = true;
                    }
                }
            }

            vm.PropertyChanged += OnChanged;
            try
            {
                await vm.InitializeAsync();
                await Task.Delay(50);
            }
            finally
            {
                vm.PropertyChanged -= OnChanged;
            }

            Assert.False(flashedWelcome);
            Assert.False(flashedWhatsNew);
            Assert.False(hidWorkspace);
            Assert.False(vm.IsFirstRunOnboardingActive);
            Assert.False(vm.IsOnboardingWizardOpen);
            Assert.True(vm.IsMailWorkspaceVisible);
            Assert.False(vm.IsWhatsNewDialogOpen);
            Assert.Equal(InnvtStartupStage.Workspace, vm.ActiveStartupStage);
        });
    }

    [Fact]
    public async Task NewUser_StartsAndStaysStablyInFirstTimeOnboardingPostInitialize()
    {
        await using var fixture = await Wave66TestFixture.CreateAsync();

        await fixture.OnActorAsync(async () =>
        {
            var gate = fixture.GateService;
            var vm = fixture.ViewModel;

            Assert.Equal(InnvtStartupRouteDecision.FirstTimeOnboarding, gate.EvaluateStartupRoute());
            Assert.True(vm.IsFirstRunOnboardingActive);
            Assert.True(vm.IsOnboardingWizardOpen);
            Assert.False(vm.IsMailWorkspaceVisible);
            Assert.False(vm.IsWhatsNewDialogOpen);
            Assert.Equal(InnvtOnboardingStep.Welcome, vm.OnboardingFlowStep);
            Assert.Equal(InnvtStartupStage.FirstTimeOnboarding, vm.ActiveStartupStage);

            await vm.InitializeAsync();
            await Task.Delay(50);

            Assert.True(vm.IsFirstRunOnboardingActive);
            Assert.True(vm.IsOnboardingWizardOpen);
            Assert.False(vm.IsMailWorkspaceVisible);
            Assert.False(vm.IsWhatsNewDialogOpen);
            Assert.Equal(InnvtOnboardingStep.Welcome, vm.OnboardingFlowStep);
            Assert.Equal(InnvtStartupStage.FirstTimeOnboarding, vm.ActiveStartupStage);
        });
    }

    [Fact]
    public async Task LegacySchemaV2CompletedProfile_DoesNotBypassWave33Onboarding_AndPersistsOnceAccepted()
    {
        await using var fixture = await Wave66TestFixture.CreateAsync(platform =>
        {
            var legacyPath = Path.Combine(platform.Paths.ConfigDirectory, "onboarding-state.json");
            File.WriteAllText(
                legacyPath,
                JsonSerializer.Serialize(
                    new PersistedOnboardingState(
                        OnboardingStateStore.CurrentSchemaVersion,
                        "completed",
                        ["welcome", "account", "privacy", "finish"],
                        [],
                        DateTimeOffset.UtcNow,
                        new PersistedPrivacyChoices(true, true, false, false, false)),
                    WebJson));
        });

        await fixture.OnActorAsync(async () =>
        {
            var v1Path = Path.Combine(fixture.Platform.Paths.ConfigDirectory, InnvtOnboardingStateStore.DefaultFileName);
            Assert.True(File.Exists(v1Path));
            Assert.True(fixture.GateService.CurrentState.OnboardingCompleted);
            Assert.Equal("legacy-v2", fixture.GateService.CurrentState.TermsAcceptedVersion);
            Assert.True(InnvtOnboardingState.RequiresInitialTermsAcceptance(fixture.GateService.CurrentState.TermsAcceptedVersion));
            Assert.False(fixture.GateService.HasCompletedWave33Onboarding);
            Assert.Equal(InnvtStartupRouteDecision.FirstTimeOnboarding, fixture.GateService.EvaluateStartupRoute());

            var vm = fixture.ViewModel;
            Assert.True(vm.IsFirstRunOnboardingActive);
            Assert.True(vm.IsOnboardingWizardOpen);
            Assert.False(vm.IsMailWorkspaceVisible);
            Assert.False(vm.IsWhatsNewDialogOpen);
            Assert.Equal(InnvtStartupStage.FirstTimeOnboarding, vm.ActiveStartupStage);

            await vm.InitializeAsync();
            await Task.Delay(50);

            Assert.True(vm.IsFirstRunOnboardingActive);
            Assert.True(vm.IsOnboardingWizardOpen);
            Assert.False(vm.IsMailWorkspaceVisible);
            Assert.False(vm.IsWhatsNewDialogOpen);
            Assert.Equal(InnvtStartupStage.FirstTimeOnboarding, vm.ActiveStartupStage);

            await vm.CompleteVisualOnboardingCommand.ExecuteAsync(
                new InnvtOnboardingCompletionArgs(
                    InnvtBackupProvider.LocalOnly,
                    null,
                    InnvtBackupCadence.Daily,
                    TermsAccepted: true));

            Assert.False(vm.IsOnboardingWizardOpen);
            Assert.True(vm.IsMailWorkspaceVisible);
            Assert.Equal(InnvtStartupStage.Workspace, vm.ActiveStartupStage);
            Assert.True(fixture.GateService.HasCompletedWave33Onboarding);
            Assert.Equal(TapalOnboardingGateService.CurrentTermsVersion, fixture.GateService.CurrentState.TermsAcceptedVersion);
            Assert.Equal(InnvtStartupRouteDecision.WorkspaceReady, new TapalOnboardingGateService(fixture.Platform).EvaluateStartupRoute());
        });
    }

    [Fact]
    public async Task Wave33CompletedUpgradeFromPriorVersion_ShowsWhatsNewOnce_ThenDismissesToWorkspaceReady()
    {
        await using var fixture = await Wave66TestFixture.CreateAsync(platform =>
        {
            TapalOnboardingGateService.MarkCompletedInConfigDirectory(
                platform.Paths.ConfigDirectory,
                InnvtBackupProvider.LocalOnly,
                InnvtBackupCadence.Daily,
                "0.5.4");
        });

        await fixture.OnActorAsync(async () =>
        {
            var v1Path = Path.Combine(fixture.Platform.Paths.ConfigDirectory, InnvtOnboardingStateStore.DefaultFileName);
            Assert.True(File.Exists(v1Path));
            Assert.True(fixture.GateService.CurrentState.OnboardingCompleted);
            Assert.True(fixture.GateService.HasCompletedWave33Onboarding);
            Assert.Equal("0.5.4", fixture.GateService.CurrentState.LastSeenAppVersion);
            Assert.Equal(InnvtStartupRouteDecision.WhatsNewUpdate, fixture.GateService.EvaluateStartupRoute());

            var vm = fixture.ViewModel;
            Assert.False(vm.IsFirstRunOnboardingActive);
            Assert.False(vm.IsOnboardingWizardOpen);
            Assert.True(vm.IsMailWorkspaceVisible);
            Assert.True(vm.IsWhatsNewDialogOpen);
            Assert.Equal(InnvtStartupStage.WhatsNew, vm.ActiveStartupStage);
            Assert.Equal("0.5.9", vm.CurrentWhatsNewRelease.AppVersion);
            Assert.Equal(3, vm.CurrentWhatsNewRelease.Highlights.Count);

            await vm.InitializeAsync();

            Assert.False(vm.IsFirstRunOnboardingActive);
            Assert.True(vm.IsMailWorkspaceVisible);
            Assert.True(vm.IsWhatsNewDialogOpen);
            Assert.Equal(InnvtStartupStage.WhatsNew, vm.ActiveStartupStage);

            vm.DismissWhatsNewCommand.Execute(null);
            Assert.False(vm.IsWhatsNewDialogOpen);
            Assert.Equal(InnvtStartupStage.Workspace, vm.ActiveStartupStage);

            var nextGate = new TapalOnboardingGateService(fixture.Platform);
            Assert.Equal("0.5.9", nextGate.CurrentState.LastSeenAppVersion);
            Assert.Equal(InnvtStartupRouteDecision.WorkspaceReady, nextGate.EvaluateStartupRoute());

            vm.ShowWhatsNewCommand.Execute(null);
            Assert.True(vm.IsWhatsNewDialogOpen);
            Assert.Equal(InnvtStartupStage.WhatsNew, vm.ActiveStartupStage);
        });
    }

    [Fact]
    public async Task MissingEncryptionKeyLegacyProfile_ShowsSingleCalmRecoverySurface_WithZeroArchiveControlsAndRecoversOnRetry()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-wave67-recovery-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var seedPlatform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
            Directory.CreateDirectory(seedPlatform.Paths.DataDirectory);
            Directory.CreateDirectory(seedPlatform.Paths.ConfigDirectory);
            await using (var seedServices = AppCompositionRoot.Build(platformServices: seedPlatform))
            {
                await seedServices.GetRequiredService<ILocalMailStore>().InitializeAsync(CancellationToken.None);
            }
            var savedKey = await seedPlatform.SecretStore.ReadAsync("tapal.local-store.key", CancellationToken.None);
            Assert.False(string.IsNullOrWhiteSpace(savedKey));
            SqliteConnection.ClearAllPools();

            Directory.CreateDirectory(Path.Combine(seedPlatform.Paths.DataDirectory, "blobs"));
            await File.WriteAllTextAsync(Path.Combine(seedPlatform.Paths.DataDirectory, "blobs", "legacy.eml"), "legacy-mail");
            await File.WriteAllTextAsync(Path.Combine(seedPlatform.Paths.DataDirectory, "local-tasks.db"), "legacy-tasks");
            await File.WriteAllTextAsync(
                Path.Combine(seedPlatform.Paths.ConfigDirectory, "onboarding-state.json"),
                JsonSerializer.Serialize(
                    new PersistedOnboardingState(
                        OnboardingStateStore.CurrentSchemaVersion,
                        "completed",
                        ["welcome", "account", "privacy", "finish"],
                        [],
                        DateTimeOffset.UtcNow,
                        new PersistedPrivacyChoices(true, true, false, false, false)),
                    WebJson));

            var isolatedPlatform = new MissingKeyPlatformServices(seedPlatform);
            TestLiveUiDispatcher.EnsureInitialized();
            await using var services = await TestLiveUiDispatcher.InvokeAsync(
                () => AppCompositionRoot.Build(platformServices: isolatedPlatform, liveUiPresentationActor: true));
            MainWindowViewModel vm = null!;
            TapalOnboardingGateService gate = null!;
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                gate = services.GetRequiredService<TapalOnboardingGateService>();
                vm = services.GetRequiredService<MainWindowViewModel>();
                return Task.CompletedTask;
            });

            try
            {
                await TestLiveUiDispatcher.InvokeAsync(vm.InitializeAsync);

                await TestLiveUiDispatcher.InvokeAsync(async () =>
                {
                    Assert.False(vm.IsStartupComplete);
                    Assert.False(vm.IsInitialized);
                    Assert.True(vm.IsMissingEncryptionKeyStartupFailure);
                    Assert.False(vm.CanPreserveAndRebuildLocalMailbox);
                    Assert.True(vm.IsStartupRecoveryActive);
                    Assert.False(vm.IsInitializedMailErrorState);
                    Assert.Equal(InnvtStartupStage.StartupRecovery, vm.ActiveStartupStage);
                    Assert.Equal(InnvtStartupRecoveryReason.KeychainUnavailable, vm.StartupRecoveryReason);

                    // Calm plain-English summary contains zero technical Keychain/SQLCipher/Archive jargon.
                    Assert.DoesNotContain("Keychain", vm.StartupRecoveryTitle, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("Keychain", vm.StartupRecoverySummary, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("SQLCipher", vm.StartupRecoveryTitle, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("SQLCipher", vm.StartupRecoverySummary, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("encryption key", vm.StartupRecoveryTitle, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("encryption key", vm.StartupRecoverySummary, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("archive", vm.StartupRecoveryTitle, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("archive", vm.StartupRecoverySummary, StringComparison.OrdinalIgnoreCase);
                    Assert.False(string.IsNullOrWhiteSpace(vm.StartupRecoveryTechnicalDetails));

                    // Shared InnvtStartupRecoveryHost keeps Technical details collapsed and contains zero Archive UI.
                    var recoveryHost = new InnvtStartupRecoveryHost
                    {
                        AppDisplayName = "Tapal",
                        Reason = vm.StartupRecoveryReason,
                        ErrorTitle = vm.StartupRecoveryTitle,
                        ErrorSummary = vm.StartupRecoverySummary,
                        DetailDiagnostics = vm.StartupRecoveryTechnicalDetails,
                        CanRetry = vm.CanRetryLocalMailbox,
                        CanMigrateLegacyKey = false,
                        CanRestoreFromBackup = vm.CanRestoreStartupFromBackup,
                    };
                    Assert.False(recoveryHost.IsTechnicalDetailsExpanded);
                    Assert.DoesNotContain(
                        recoveryHost.GetLogicalDescendants().OfType<Control>(),
                        static c => c.Name is "PART_ArchiveButton" or "PART_ArchiveConfirmBanner" or "PART_ConfirmArchiveButton" or "PART_CancelArchiveButton");
                    Assert.DoesNotContain(
                        recoveryHost.GetLogicalDescendants().OfType<Button>(),
                        static b => string.Equals(b.Content?.ToString(), "Archive & Start Fresh", StringComparison.Ordinal));
                    var techBody = recoveryHost.GetLogicalDescendants()
                        .OfType<Border>()
                        .Single(b => b.Name == "PART_TechnicalDetailsBody");
                    Assert.False(techBody.IsVisible);

                    recoveryHost.IsTechnicalDetailsExpanded = true;
                    Assert.True(techBody.IsVisible);

                    // Single-surface overlay host exclusivity in XAML and zero Archive bindings.
                    var repoRoot = RepositoryRoot();
                    var xaml = await File.ReadAllTextAsync(Path.Combine(repoRoot, "src", "Tapal.UI", "Views", "MainWindow.axaml"));
                    Assert.Contains("<innvtOnb:InnvtStartupGateOverlayHost Name=\"TapalStartupGateOverlayHost\"", xaml, StringComparison.Ordinal);
                    Assert.Contains("<innvt:InnvtStartupRecoveryHost Name=\"TapalStartupRecoveryHost\"", xaml, StringComparison.Ordinal);
                    Assert.DoesNotContain("ArchiveDestinationPreview", xaml, StringComparison.Ordinal);
                    Assert.DoesNotContain("CanArchiveAndStartFresh", xaml, StringComparison.Ordinal);
                    Assert.DoesNotContain("ArchiveAndStartFreshCommand", xaml, StringComparison.Ordinal);
                    Assert.DoesNotContain("ExecuteStartupArchiveAndStartFreshCommand", xaml, StringComparison.Ordinal);
                    Assert.DoesNotContain("Mail cannot load", xaml, StringComparison.Ordinal);
                    Assert.DoesNotContain("HasOnboardingStartupStorageAttention", xaml, StringComparison.Ordinal);
                    Assert.False(Directory.Exists(Path.Combine(seedPlatform.Paths.DataDirectory, "recovery")));

                    // Restoring custody key + Retry opens Wave 33 visual onboarding with zero recovery archives.
                    await isolatedPlatform.SecretStore.SaveAsync("tapal.local-store.key", savedKey!, CancellationToken.None);
                    await vm.RetryLocalMailboxCommand.ExecuteAsync(null);

                    Assert.True(vm.IsStartupComplete);
                    Assert.False(vm.IsStartupRecoveryActive);
                    Assert.False(vm.IsStartupRecoveryBusy);
                    Assert.False(vm.IsMissingEncryptionKeyStartupFailure);
                    Assert.True(vm.IsFirstRunOnboardingActive);
                    Assert.True(vm.IsOnboardingWizardOpen);
                    Assert.False(vm.IsMailWorkspaceVisible);
                    Assert.False(vm.IsWhatsNewDialogOpen);
                    Assert.Equal(InnvtOnboardingStep.Welcome, vm.OnboardingFlowStep);
                    Assert.Equal(InnvtStartupStage.FirstTimeOnboarding, vm.ActiveStartupStage);
                    Assert.False(gate.HasCompletedWave33Onboarding);
                    Assert.Equal(InnvtStartupRouteDecision.FirstTimeOnboarding, gate.EvaluateStartupRoute());

                    // Complete Wave 33 visual onboarding -> enters calm Inbox cleanly.
                    await vm.CompleteVisualOnboardingCommand.ExecuteAsync(
                        new InnvtOnboardingCompletionArgs(
                            InnvtBackupProvider.LocalOnly,
                            null,
                            InnvtBackupCadence.Daily,
                            TermsAccepted: true));

                    Assert.False(vm.IsFirstRunOnboardingActive);
                    Assert.False(vm.IsOnboardingWizardOpen);
                    Assert.True(vm.IsMailWorkspaceVisible);
                    Assert.Equal(InnvtStartupStage.Workspace, vm.ActiveStartupStage);
                    Assert.True(gate.HasCompletedWave33Onboarding);
                });

                Assert.False(Directory.Exists(Path.Combine(seedPlatform.Paths.DataDirectory, "recovery")));
            }
            finally
            {
                await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("gmail", "gmail-imap")]
    [InlineData("icloud", "icloud")]
    [InlineData("microsoft-graph", "microsoft-graph")]
    [InlineData("custom-imap-smtp", "custom-imap-smtp")]
    public async Task StartQuickProviderSetupCommand_OpensInlineStep3BWithMatchingProviderAndCleanBackToPicker(
        string requestedProviderId,
        string expectedProviderId)
    {
        await using var fixture = await Wave66TestFixture.CreateAsync();

        await fixture.OnActorAsync(async () =>
        {
            var vm = fixture.ViewModel;
            await vm.InitializeAsync();

            vm.StartQuickProviderSetupCommand.Execute(requestedProviderId);

            Assert.True(vm.IsOnboardingWizardOpen);
            Assert.Equal(InnvtOnboardingStep.ProductQuickStart, vm.OnboardingFlowStep);
            Assert.True(vm.IsOnboardingQuickStartFormVisible);
            Assert.False(vm.IsOnboardingQuickStartPickerVisible);
            Assert.False(vm.IsOnboardingSetupStep);
            Assert.NotNull(vm.Onboarding.SelectedProvider);
            Assert.Equal(expectedProviderId, vm.Onboarding.SelectedProvider!.Id);

            vm.BackToQuickStartProvidersCommand.Execute(null);

            Assert.True(vm.IsOnboardingWizardOpen);
            Assert.Equal(InnvtOnboardingStep.ProductQuickStart, vm.OnboardingFlowStep);
            Assert.True(vm.IsOnboardingQuickStartPickerVisible);
            Assert.False(vm.IsOnboardingQuickStartFormVisible);
        });
    }

    [Fact]
    public async Task BackupPreferenceAndCompletion_Persist0600_AndAgreementCardAndXamlMatchVisualFirstDesign()
    {
        await using var fixture = await Wave66TestFixture.CreateAsync();

        await fixture.OnActorAsync(async () =>
        {
            var vm = fixture.ViewModel;
            var gate = fixture.GateService;
            await vm.InitializeAsync();

            vm.SelectedBackupProvider = InnvtBackupProvider.GoogleDrive;
            vm.SelectedBackupCadence = InnvtBackupCadence.Weekly;
            vm.SaveBackupPreferenceCommand.Execute(null);

            var v1Path = Path.Combine(fixture.Platform.Paths.ConfigDirectory, InnvtOnboardingStateStore.DefaultFileName);
            Assert.True(File.Exists(v1Path));
            var saved = new InnvtOnboardingStateStore(fixture.Platform.Paths.ConfigDirectory).Load();
            Assert.Equal(InnvtBackupProvider.GoogleDrive, saved.BackupProvider);
            Assert.Equal(InnvtBackupCadence.Weekly, saved.BackupCadence);
            AssertFileMode0600OnUnix(v1Path);

            var customFolder = Path.Combine(fixture.RootDirectory, "custom-backup");
            Directory.CreateDirectory(customFolder);
            await vm.CompleteVisualOnboardingCommand.ExecuteAsync(
                new InnvtOnboardingCompletionArgs(
                    InnvtBackupProvider.CustomFolder,
                    customFolder,
                    InnvtBackupCadence.Weekly,
                    TermsAccepted: true));

            Assert.False(vm.IsFirstRunOnboardingActive);
            Assert.False(vm.IsOnboardingWizardOpen);
            Assert.True(vm.IsMailWorkspaceVisible);
            Assert.False(vm.IsWhatsNewDialogOpen);

            var completed = gate.CurrentState;
            Assert.True(completed.OnboardingCompleted);
            Assert.Equal(InnvtBackupProvider.CustomFolder, completed.BackupProvider);
            Assert.Equal(customFolder, completed.BackupCustomPath);
            Assert.Equal(InnvtBackupCadence.Weekly, completed.BackupCadence);
            Assert.Equal("0.5.9", completed.LastSeenAppVersion);
            AssertFileMode0600OnUnix(v1Path);

            await gate.WriteBackupManifestAsync(customFolder, CancellationToken.None);
            var manifestPath = Path.Combine(customFolder, InnvtBackupLocationResolver.ManifestFileName);
            Assert.True(File.Exists(manifestPath));
            var manifestJson = await File.ReadAllTextAsync(manifestPath);
            Assert.True(InnvtBackupLocationResolver.TryParseManifestJson(manifestJson, out var parsedManifest));
            Assert.NotNull(parsedManifest);
            Assert.Equal("com.tapal.app", parsedManifest!.ApplicationId);
            Assert.Equal("0.5.9", parsedManifest.AppVersion);
            Assert.Equal(InnvtBackupProvider.CustomFolder, parsedManifest.Provider);
            Assert.Equal(InnvtBackupCadence.Weekly, parsedManifest.Cadence);

            var agreementCard = new InnvtExpandableAgreementCard();
            Assert.False(agreementCard.IsExpanded);

            var repoRoot = RepositoryRoot();
            var xaml = await File.ReadAllTextAsync(Path.Combine(repoRoot, "src", "Tapal.UI", "Views", "MainWindow.axaml"));
            Assert.Contains("<innvtOnb:InnvtStartupGateOverlayHost Name=\"TapalStartupGateOverlayHost\"", xaml, StringComparison.Ordinal);
            Assert.Contains("<innvt:InnvtStartupRecoveryHost Name=\"TapalStartupRecoveryHost\"", xaml, StringComparison.Ordinal);
            Assert.Contains("<innvt:InnvtOnboardingFlowHost Name=\"TapalOnboardingFlowHost\"", xaml, StringComparison.Ordinal);
            Assert.Contains("<innvt:InnvtWhatsNewDialog Name=\"TapalWhatsNewDialog\"", xaml, StringComparison.Ordinal);
            Assert.Contains("<innvt:InnvtBackupDestinationSettingsView Name=\"SettingsBackupDestinationView\"", xaml, StringComparison.Ordinal);
            Assert.DoesNotContain("WHAT TAPAL BELIEVES", xaml, StringComparison.Ordinal);
            Assert.DoesNotContain("OnboardingStoryBoard", xaml, StringComparison.Ordinal);
            Assert.DoesNotContain("OnboardingPromiseSpotlight", xaml, StringComparison.Ordinal);
            Assert.DoesNotContain("OnboardingArchitectureMap", xaml, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task SignedBackupManifest_And_AccountSettingsPqcEnvelope_VerifyAndRejectTamperAsync()
    {
        await using var fixture = await Wave66TestFixture.CreateAsync();
        await fixture.OnActorAsync(async () =>
        {
            var crypto = fixture.Services.GetRequiredService<IPqcCryptoProvider>();
            var backupService = fixture.Services.GetRequiredService<AccountSettingsBackupService>();
            var gate = fixture.GateService;

            var backupDir = Path.Combine(fixture.RootDirectory, "pqc-backup");
            Directory.CreateDirectory(backupDir);

            var (kemPub, kemPriv) = crypto.GenerateMlKem1024KeyPair();
            var (_, wrongKemPriv) = crypto.GenerateMlKem1024KeyPair();
            var (dsaPub, dsaPriv) = crypto.GenerateSigningKeyPair(InnvtPqcSignatureAlgorithm.MlDsa87);

            gate.CompleteOnboarding(InnvtBackupProvider.CustomFolder, backupDir, InnvtBackupCadence.Daily);
            await gate.WriteSignedBackupManifestAsync(backupDir, dsaPriv, dsaPub, CancellationToken.None);

            Assert.True(gate.TryVerifySignedBackupManifest(backupDir, dsaPub, out var verifiedManifest, out var manifestErr));
            Assert.Null(manifestErr);
            Assert.NotNull(verifiedManifest);
            Assert.Equal("com.tapal.app", verifiedManifest!.ApplicationId);

            var envelopePath = Path.Combine(backupDir, "tapal-account-settings.innvtke1.json");
            var exportResult = await backupService.ExportEncryptedEnvelopeAsync(
                envelopePath,
                kemPub,
                dsaPriv,
                dsaPub,
                CancellationToken.None);
            Assert.Equal(0, exportResult.AccountCount);
            Assert.True(File.Exists(envelopePath));
            AssertFileMode0600OnUnix(envelopePath);

            // Plaintext ImportAsync refuses an INNVTKE1 encrypted envelope cleanly.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                backupService.ImportAsync(envelopePath, CancellationToken.None));

            // Wrong recipient key and wrong context reject fail-closed.
            await Assert.ThrowsAsync<CryptographicException>(() =>
                backupService.ImportEncryptedEnvelopeAsync(envelopePath, wrongKemPriv, dsaPub, CancellationToken.None));
            await Assert.ThrowsAsync<CryptographicException>(() =>
                backupService.ImportEncryptedEnvelopeAsync(envelopePath, kemPriv, dsaPub, CancellationToken.None, "tapal-backup-wrong"));

            // Matching recipient key + signer public key + context restore cleanly.
            var importResult = await backupService.ImportEncryptedEnvelopeAsync(
                envelopePath,
                kemPriv,
                dsaPub,
                CancellationToken.None);
            Assert.Equal(0, importResult.AccountCount);
        });
    }

    private static void AssertFileMode0600OnUnix(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
    }

    [Fact]
    public async Task StartupRecoveryCard_EnforcesCalmButtonHierarchy_HidesArchiveOnDowngrade_AndRestoresPreMigrationSnapshotAsync()
    {
        TestLiveUiDispatcher.EnsureInitialized();

        // 1. Calm button hierarchy, zero Archive controls & XAML Wave 36 recovery bindings.
        await TestLiveUiDispatcher.InvokeAsync(async () =>
        {
            var host = new InnvtStartupRecoveryHost
            {
                AppDisplayName = "Tapal",
                Reason = InnvtStartupRecoveryReason.ProfileCorruptOrLocked,
                CanRetry = true,
                CanRestoreFromBackup = false,
            };

            var controls = host.GetLogicalDescendants().OfType<Control>().ToArray();
            Assert.DoesNotContain(controls, static c => c.Name is "PART_ArchiveButton" or "PART_ArchiveConfirmBanner" or "PART_ConfirmArchiveButton" or "PART_CancelArchiveButton");
            var buttons = controls.OfType<Button>().ToArray();
            Assert.DoesNotContain(buttons, static b => string.Equals(b.Content?.ToString(), "Archive & Start Fresh", StringComparison.Ordinal));
            var retryBtn = buttons.Single(b => b.Name == "PART_RetryButton");
            var quitBtn = buttons.Single(b => b.Name == "PART_QuitButton");

            Assert.True(retryBtn.IsVisible);
            Assert.True(quitBtn.IsVisible);
            Assert.True(quitBtn.IsEnabled);

            var repoRoot = RepositoryRoot();
            var xaml = await File.ReadAllTextAsync(Path.Combine(repoRoot, "src", "Tapal.UI", "Views", "MainWindow.axaml"));
            Assert.Contains("CanRestoreFromBackup=\"{Binding CanRestoreStartupFromBackup}\"", xaml, StringComparison.Ordinal);
            Assert.Contains("BackupSummaryPreview=\"{Binding StartupRecoveryBackupSummary}\"", xaml, StringComparison.Ordinal);
            Assert.Contains("RestoreFromBackupCommand=\"{Binding ExecuteStartupRestoreFromBackupCommand}\"", xaml, StringComparison.Ordinal);
            Assert.Contains("StatusMessage=\"{Binding StartupRecoveryStatusMessage}\"", xaml, StringComparison.Ordinal);
            Assert.DoesNotContain("ArchiveAndStartFresh", xaml, StringComparison.Ordinal);
        });

        // 2. DowngradeRequired hides Retry cleanly and exposes zero Archive UI without deleting data.
        var downgradeRoot = Path.Combine(Path.GetTempPath(), $"tapal-w68-ui-downgrade-{Guid.NewGuid():N}");
        Directory.CreateDirectory(downgradeRoot);
        try
        {
            var seedPlatform = new LocalDevelopmentPlatformServices(downgradeRoot);
            TapalOnboardingGateService.MarkCompletedInConfigDirectory(
                seedPlatform.Paths.ConfigDirectory,
                InnvtBackupProvider.LocalOnly,
                InnvtBackupCadence.Daily,
                "0.5.9");
            var seedStore = new Tapal.Data.Store.Sqlite.SqliteLocalMailStore(
                new TapalStoreOptions(
                    Path.Combine(seedPlatform.Paths.DataDirectory, "tapal.db"),
                    Path.Combine(seedPlatform.Paths.DataDirectory, "blobs"),
                    EncryptAtRest: true,
                    EnableFullTextSearch: true),
                seedPlatform.SecretStore);
            await seedStore.InitializeAsync(CancellationToken.None);
            var sqlKey = await seedPlatform.SecretStore.ReadAsync("tapal.local-store.key", CancellationToken.None);
            SqliteConnection.ClearAllPools();

            await using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder
                         {
                             DataSource = Path.Combine(seedPlatform.Paths.DataDirectory, "tapal.db"),
                             Pooling = false
                         }.ToString()))
            {
                await raw.OpenAsync();
                await using (var keyCmd = raw.CreateCommand())
                {
                    keyCmd.CommandText = $"PRAGMA key = '{sqlKey!.Replace("'", "''", StringComparison.Ordinal)}';";
                    await keyCmd.ExecuteNonQueryAsync();
                }

                await using var verCmd = raw.CreateCommand();
                verCmd.CommandText = "PRAGMA user_version = 999;";
                await verCmd.ExecuteNonQueryAsync();
            }

            SqliteConnection.ClearAllPools();

            var services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(downgradeRoot, liveUiPresentationActor: true));
            MainWindowViewModel vm = null!;
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm = services.GetRequiredService<MainWindowViewModel>();
                return Task.CompletedTask;
            });

            try
            {
                await TestLiveUiDispatcher.InvokeAsync(vm.InitializeAsync);
                await TestLiveUiDispatcher.InvokeAsync(() =>
                {
                    Assert.True(vm.IsStartupRecoveryActive);
                    Assert.True(vm.IsDowngradeStartupFailure);
                    Assert.False(vm.CanPreserveAndRebuildLocalMailbox);
                    Assert.False(vm.CanRestoreStartupFromBackup);
                    Assert.Equal(InnvtStartupRecoveryReason.DowngradeRequired, vm.StartupRecoveryReason);

                    var host = new InnvtStartupRecoveryHost
                    {
                        AppDisplayName = "Tapal",
                        Reason = vm.StartupRecoveryReason,
                        ErrorTitle = vm.StartupRecoveryTitle,
                        ErrorSummary = vm.StartupRecoverySummary,
                        DetailDiagnostics = vm.StartupRecoveryTechnicalDetails,
                        CanRetry = vm.CanRetryLocalMailbox,
                        CanRestoreFromBackup = vm.CanRestoreStartupFromBackup,
                        BackupSummaryPreview = vm.StartupRecoveryBackupSummary,
                    };

                    var controls = host.GetLogicalDescendants().OfType<Control>().ToArray();
                    Assert.DoesNotContain(controls, static c => c.Name is "PART_ArchiveButton" or "PART_ArchiveConfirmBanner" or "PART_ConfirmArchiveButton" or "PART_CancelArchiveButton");
                    var buttons = controls.OfType<Button>().ToArray();
                    var retryBtn = buttons.Single(b => b.Name == "PART_RetryButton");
                    var restoreBtn = buttons.Single(b => b.Name == "PART_RestoreBackupButton");
                    var quitBtn = buttons.Single(b => b.Name == "PART_QuitButton");
                    Assert.False(retryBtn.IsVisible);
                    Assert.False(restoreBtn.IsVisible);
                    Assert.True(quitBtn.IsVisible);
                    Assert.True(quitBtn.IsEnabled);
                    return Task.CompletedTask;
                });
            }
            finally
            {
                await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
                await services.DisposeAsync();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(downgradeRoot))
            {
                Directory.Delete(downgradeRoot, recursive: true);
            }
        }

        // 3. BackupAvailable with pre-migration snapshot promotes Restore CTA & restores cleanly end-to-end.
        var restoreRoot = Path.Combine(Path.GetTempPath(), $"tapal-w68-ui-restore-{Guid.NewGuid():N}");
        Directory.CreateDirectory(restoreRoot);
        try
        {
            var seedPlatform = new LocalDevelopmentPlatformServices(restoreRoot);
            TapalOnboardingGateService.MarkCompletedInConfigDirectory(
                seedPlatform.Paths.ConfigDirectory,
                InnvtBackupProvider.LocalOnly,
                InnvtBackupCadence.Daily,
                "0.5.9");
            var dbPath = Path.Combine(seedPlatform.Paths.DataDirectory, "tapal.db");
            var seedStore = new Tapal.Data.Store.Sqlite.SqliteLocalMailStore(
                new TapalStoreOptions(
                    dbPath,
                    Path.Combine(seedPlatform.Paths.DataDirectory, "blobs"),
                    EncryptAtRest: true,
                    EnableFullTextSearch: true),
                seedPlatform.SecretStore);
            await seedStore.InitializeAsync(CancellationToken.None);
            await seedStore.UpsertAccountAsync(
                new MailAccount("acc-ui-restore", "Restored Owner", "restored@example.invalid", MailProviderKind.ImapSmtp, true),
                CancellationToken.None);
            SqliteConnection.ClearAllPools();

            var snapshotDir = Path.Combine(seedPlatform.Paths.DataDirectory, "migration-snapshots");
            Directory.CreateDirectory(snapshotDir);
            const string snapshotFileName = "tapal.db.pre-v123.20270101-120000000Z.bak";
            var snapshotPath = Path.Combine(snapshotDir, snapshotFileName);
            var snapshotBytes = await File.ReadAllBytesAsync(dbPath);
            await File.WriteAllBytesAsync(snapshotPath, snapshotBytes);
            var sha384 = Convert.ToHexStringLower(SHA384.HashData(snapshotBytes));
            await File.WriteAllTextAsync(
                Path.Combine(snapshotDir, "tapal.db.pre-v123.20270101-120000000Z.sha384.json"),
                JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    applicationId = "com.tapal.app",
                    appVersion = "0.5.9",
                    targetSchemaVersion = 123,
                    plaintextSha384 = sha384,
                    snapshotFileName,
                    encrypted = false,
                    createdUtc = "2027-01-01T12:00:00.0000000Z"
                }));

            // Corrupt active DB (leaving verified snapshot in migration-snapshots/).
            await File.WriteAllBytesAsync(dbPath, Encoding.UTF8.GetBytes("corrupted-active-database"));

            var services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(restoreRoot, liveUiPresentationActor: true));
            MainWindowViewModel vm = null!;
            ILocalMailStore liveMailStore = null!;
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm = services.GetRequiredService<MainWindowViewModel>();
                liveMailStore = services.GetRequiredService<ILocalMailStore>();
                return Task.CompletedTask;
            });

            try
            {
                await TestLiveUiDispatcher.InvokeAsync(vm.InitializeAsync);
                await TestLiveUiDispatcher.InvokeAsync(async () =>
                {
                    Assert.True(vm.IsStartupRecoveryActive);
                    Assert.True(vm.CanRestoreStartupFromBackup);
                    Assert.False(string.IsNullOrWhiteSpace(vm.StartupRecoveryBackupSummary));
                    Assert.Contains("Pre-update snapshot", vm.StartupRecoveryBackupSummary, StringComparison.Ordinal);
                    Assert.Equal(InnvtStartupRecoveryReason.BackupAvailable, vm.StartupRecoveryReason);

                    var host = new InnvtStartupRecoveryHost
                    {
                        AppDisplayName = "Tapal",
                        Reason = vm.StartupRecoveryReason,
                        ErrorTitle = vm.StartupRecoveryTitle,
                        ErrorSummary = vm.StartupRecoverySummary,
                        DetailDiagnostics = vm.StartupRecoveryTechnicalDetails,
                        CanRetry = vm.CanRetryLocalMailbox,
                        CanRestoreFromBackup = vm.CanRestoreStartupFromBackup,
                        BackupSummaryPreview = vm.StartupRecoveryBackupSummary,
                        RestoreFromBackupCommand = vm.ExecuteStartupRestoreFromBackupCommand,
                    };

                    var buttons = host.GetLogicalDescendants().OfType<Button>().ToArray();
                    var restoreBtn = buttons.Single(b => b.Name == "PART_RestoreBackupButton");
                    var summaryBanner = host.GetLogicalDescendants().OfType<Border>().Single(b => b.Name == "PART_BackupSummaryBanner");
                    Assert.True(restoreBtn.IsVisible);
                    Assert.Contains("primary", restoreBtn.Classes);
                    Assert.True(summaryBanner.IsVisible);

                    await vm.ExecuteStartupRestoreFromBackupCommand.ExecuteAsync(null);

                    Assert.True(vm.IsStartupComplete);
                    Assert.True(vm.IsInitialized);
                    Assert.False(vm.IsStartupRecoveryActive);
                    var accounts = await liveMailStore.ListAccountsAsync(CancellationToken.None);
                    var restoredAccount = Assert.Single(accounts);
                    Assert.Equal("acc-ui-restore", restoredAccount.Id);
                });
            }
            finally
            {
                await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
                await services.DisposeAsync();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(restoreRoot))
            {
                Directory.Delete(restoreRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Wave70_UnifiedCommunicationAvaOnboarding_DraggableChrome_AndGoogleStyleTermsSheetAsync()
    {
        // 1. Unified communication + Ava + non-contradictory copy and Google-style Terms metadata.
        Assert.Equal(3, TapalOnboardingGateService.DefaultStoryItems.Count);
        var joinedStories = string.Join(" ", TapalOnboardingGateService.DefaultStoryItems.Select(s => $"{s.Title} {s.Subtitle}"));
        Assert.Contains("Mail", joinedStories, StringComparison.Ordinal);
        Assert.Contains("Calendar", joinedStories, StringComparison.Ordinal);
        Assert.Contains("Chat", joinedStories, StringComparison.Ordinal);
        Assert.Contains("Calls", joinedStories, StringComparison.Ordinal);
        Assert.Contains("Meetings", joinedStories, StringComparison.Ordinal);
        Assert.Contains("Ava", joinedStories, StringComparison.Ordinal);
        Assert.Contains("Innvt One", joinedStories, StringComparison.Ordinal);
        Assert.DoesNotContain("Private & Offline", joinedStories, StringComparison.Ordinal);
        Assert.DoesNotContain("Email, calmed.", joinedStories, StringComparison.Ordinal);

        Assert.Equal(4, TapalOnboardingGateService.DefaultTermsHighlights.Count);
        Assert.DoesNotContain("Pre-Release Template", TapalOnboardingGateService.FullAgreementText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Innvt One", TapalOnboardingGateService.FullAgreementText, StringComparison.Ordinal);
        Assert.Contains("Ava", TapalOnboardingGateService.FullAgreementText, StringComparison.Ordinal);

        // 2. XAML bindings + MainWindow ancestor drag hit-test / interactive guard.
        var repoRoot = RepositoryRoot();
        var xaml = await File.ReadAllTextAsync(Path.Combine(repoRoot, "src", "Tapal.UI", "Views", "MainWindow.axaml"));
        Assert.Contains("Headline=\"Calm communication, guided by Ava.\"", xaml, StringComparison.Ordinal);
        Assert.Contains("TermsHighlights=\"{Binding OnboardingTermsHighlights}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("FullTermsBody=\"{Binding OnboardingFullAgreementText}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("FullTermsUrl=\"{Binding OnboardingFullTermsUrl}\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Email, calmed.", xaml, StringComparison.Ordinal);

        TestLiveUiDispatcher.EnsureInitialized();
        await TestLiveUiDispatcher.InvokeAsync(() =>
        {
            var innerLabel = new TextBlock { Text = "Hero Subtitle" };
            var innerButton = new Button { Content = "Continue" };
            var innerToggle = new ToggleButton { Content = "Expand Terms" };
            var dragRoot = new Grid { Tag = "WindowDragBackground" };
            var innerHost = new StackPanel();
            innerHost.Children.Add(innerLabel);
            innerHost.Children.Add(innerButton);
            innerHost.Children.Add(innerToggle);
            dragRoot.Children.Add(innerHost);

            Assert.True(MainWindow.IsWindowDragBackground(innerLabel, dragRoot));
            Assert.False(MainWindow.IsFromInteractiveElement(innerLabel));
            Assert.True(MainWindow.IsFromInteractiveElement(innerButton));
            Assert.True(MainWindow.IsFromInteractiveElement(innerToggle));

            // 3. Shared Framework Wave 37 overlay drag strip, calm disclosure toggle, 4 highlights & full-terms modal sheet.
            var flowHost = new InnvtOnboardingFlowHost
            {
                AppDisplayName = "Tapal",
                Headline = "Calm communication, guided by Ava.",
                Subtitle = "Mail, Calendar, Chat, Calls, and Meetings unified in one local-first workspace — with Ava as your everyday personal intelligence.",
                StoryItems = TapalOnboardingGateService.DefaultStoryItems,
                TermsSummary = TapalOnboardingGateService.TermsSummaryText,
                TermsHighlights = TapalOnboardingGateService.DefaultTermsHighlights,
                FullAgreementText = TapalOnboardingGateService.FullAgreementText,
                FullTermsBody = TapalOnboardingGateService.FullAgreementText,
                FullTermsUrl = TapalOnboardingGateService.FullTermsUrl,
                IsReducedMotion = true,
            };

            var controls = flowHost.GetLogicalDescendants().OfType<Control>().ToArray();
            var dragStrip = controls.OfType<Border>().Single(c => c.Name == "PART_WindowDragStrip");
            Assert.True(dragStrip.IsHitTestVisible);
            Assert.True(dragStrip.Height >= 44d);
            Assert.Equal(Brushes.Transparent, dragStrip.Background);
            if (OperatingSystem.IsMacOS())
            {
                Assert.True(dragStrip.Margin.Left >= 78d);
            }

            var toggle = controls.OfType<ToggleButton>().Single(c => c.Name == "PART_AgreementToggle");
            var body = controls.OfType<Border>().Single(c => c.Name == "PART_AgreementBody");
            var overlay = controls.OfType<Grid>().Single(c => c.Name == "PART_FullTermsOverlay");
            var chevron = controls.OfType<IconView>().Single(c => c.Name == "PART_AgreementChevron");

            Assert.NotNull(toggle.Theme);
            Assert.False(body.IsVisible);
            Assert.False(overlay.IsVisible);

            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(toggle.IsChecked);
            Assert.True(body.IsVisible);
            var rot = Assert.IsType<RotateTransform>(chevron.RenderTransform);
            Assert.Equal(180d, rot.Angle);

            if (toggle.Background is ISolidColorBrush toggleSolid)
            {
                Assert.False(toggleSolid.Color.A > 180 && toggleSolid.Color.R < 50 && toggleSolid.Color.B > 170);
            }

            for (var i = 0; i < 4; i++)
            {
                Assert.Contains(controls, c => c.Name == $"PART_TermsHighlight_{i}");
            }

            var readFullBtn = controls.OfType<Button>().Single(c => c.Name == "PART_ReadFullTermsButton");
            readFullBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(flowHost.IsFullTermsOpen);
            Assert.True(overlay.IsVisible);

            var docText = controls.OfType<TextBlock>().Single(c => c.Name == "PART_FullTermsDocumentText");
            var openUrlBtn = controls.OfType<Button>().Single(c => c.Name == "PART_OpenFullTermsUrlButton");
            Assert.Contains("Your Everyday Interface for Ava", docText.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("Pre-Release Template", docText.Text, StringComparison.OrdinalIgnoreCase);
            Assert.True(openUrlBtn.IsVisible);

            controls.OfType<Button>().Single(c => c.Name == "PART_CloseFullTermsButton")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(flowHost.IsFullTermsOpen);
            Assert.False(overlay.IsVisible);
            return Task.CompletedTask;
        });
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Tapal.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Tapal.slnx above AppContext.BaseDirectory.");
    }

    private sealed class Wave66TestFixture : IAsyncDisposable
    {
        private int disposed;

        private Wave66TestFixture(
            string rootDirectory,
            ServiceProvider services,
            IPlatformServices platform,
            TapalOnboardingGateService gateService,
            MainWindowViewModel viewModel)
        {
            RootDirectory = rootDirectory;
            Services = services;
            Platform = platform;
            GateService = gateService;
            ViewModel = viewModel;
        }

        public string RootDirectory { get; }
        public ServiceProvider Services { get; }
        public IPlatformServices Platform { get; }
        public TapalOnboardingGateService GateService { get; }
        public MainWindowViewModel ViewModel { get; }

        public Task OnActorAsync(Func<Task> action) => TestLiveUiDispatcher.InvokeAsync(action);

        public static async Task<Wave66TestFixture> CreateAsync(Action<IPlatformServices>? seedConfig = null)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-wave66-onb-{Guid.NewGuid():N}");
            Directory.CreateDirectory(rootDirectory);

            var services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(rootDirectory, liveUiPresentationActor: true));
            var platform = services.GetRequiredService<IPlatformServices>();
            Directory.CreateDirectory(platform.Paths.ConfigDirectory);
            seedConfig?.Invoke(platform);

            var mailStore = services.GetRequiredService<ILocalMailStore>();
            await mailStore.InitializeAsync(CancellationToken.None);

            TapalOnboardingGateService gateService = null!;
            MainWindowViewModel viewModel = null!;
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                gateService = services.GetRequiredService<TapalOnboardingGateService>();
                viewModel = services.GetRequiredService<MainWindowViewModel>();
                return Task.CompletedTask;
            });

            return new Wave66TestFixture(rootDirectory, services, platform, gateService, viewModel);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            try
            {
                await TestLiveUiDispatcher.InvokeAsync(() => ViewModel.DisposeAsync().AsTask());
            }
            catch
            {
            }

            try
            {
                await Services.DisposeAsync();
            }
            catch
            {
            }

            try
            {
                Directory.Delete(RootDirectory, recursive: true);
            }
            catch
            {
            }
        }
    }

    private sealed class EmptySecretStore : ISecretStore
    {
        private readonly ConcurrentDictionary<string, string> values = new(StringComparer.Ordinal);

        public Task<string?> ReadAsync(string name, CancellationToken cancellationToken) =>
            Task.FromResult(values.TryGetValue(name, out var value) ? value : null);

        public Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
        {
            values[name] = secret;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string name, CancellationToken cancellationToken)
        {
            values.TryRemove(name, out _);
            return Task.CompletedTask;
        }
    }

    private sealed class MissingKeyPlatformServices(LocalDevelopmentPlatformServices inner) : IPlatformServices
    {
        public AppDataPaths Paths => inner.Paths;
        public ISecretStore SecretStore { get; } = new EmptySecretStore();
        public bool PrefersReducedMotion => inner.PrefersReducedMotion;
        public bool PrefersDarkTheme => inner.PrefersDarkTheme;
        public bool IsNetworkAvailable => inner.IsNetworkAvailable;

        public event EventHandler<ReducedMotionPreferenceChangedEventArgs>? ReducedMotionPreferenceChanged
        {
            add => inner.ReducedMotionPreferenceChanged += value;
            remove => inner.ReducedMotionPreferenceChanged -= value;
        }

        public event EventHandler<DarkThemePreferenceChangedEventArgs>? DarkThemePreferenceChanged
        {
            add => inner.DarkThemePreferenceChanged += value;
            remove => inner.DarkThemePreferenceChanged -= value;
        }

        public event EventHandler<NetworkAvailabilityChangedEventArgs>? NetworkAvailabilityChanged
        {
            add => inner.NetworkAvailabilityChanged += value;
            remove => inner.NetworkAvailabilityChanged -= value;
        }

        public event EventHandler? SystemSuspending
        {
            add => inner.SystemSuspending += value;
            remove => inner.SystemSuspending -= value;
        }

        public event EventHandler<SystemResumedEventArgs>? SystemResumed
        {
            add => inner.SystemResumed += value;
            remove => inner.SystemResumed -= value;
        }

        public event EventHandler<NotificationActivatedEventArgs>? NotificationActivated
        {
            add => inner.NotificationActivated += value;
            remove => inner.NotificationActivated -= value;
        }

        public NotificationActivationTarget? TakePendingNotificationActivation() => inner.TakePendingNotificationActivation();
        public Task<NotificationAuthorizationStatus> GetNotificationAuthorizationStatusAsync(CancellationToken ct) => inner.GetNotificationAuthorizationStatusAsync(ct);
        public Task<NotificationAuthorizationStatus> RequestNotificationAuthorizationAsync(CancellationToken ct) => inner.RequestNotificationAuthorizationAsync(ct);
        public Task<NotificationDeliveryResult> ShowNotificationAsync(NotificationRequest req, CancellationToken ct) => inner.ShowNotificationAsync(req, ct);
        public Task<NotificationDeliveryResult> ScheduleNotificationAsync(ScheduledNotificationRequest req, CancellationToken ct) => inner.ScheduleNotificationAsync(req, ct);
        public Task<NotificationDeliveryResult> CancelScheduledNotificationsAsync(string prefix, CancellationToken ct) => inner.CancelScheduledNotificationsAsync(prefix, ct);
        public Task<NotificationDeliveryResult> SetBadgeCountAsync(int count, CancellationToken ct) => inner.SetBadgeCountAsync(count, ct);
        public Task<ExternalUriLaunchResult> OpenExternalUriAsync(Uri uri, CancellationToken ct) => inner.OpenExternalUriAsync(uri, ct);
        public Task<LocalFileLaunchResult> OpenLocalFileAsync(string path, CancellationToken ct) => inner.OpenLocalFileAsync(path, ct);
    }
}
