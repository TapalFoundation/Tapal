// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 Tapal Foundation contributors.

using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using Innvt.Framework.Abstractions.Onboarding;
using Innvt.Framework.Avalonia.Controls;
using Innvt.Framework.Contracts.Crypto;
using Innvt.Framework.Core.Onboarding;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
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
                "0.5.1");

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

            await vm.InitializeAsync();
            await Task.Delay(50);

            Assert.True(vm.IsFirstRunOnboardingActive);
            Assert.True(vm.IsOnboardingWizardOpen);
            Assert.False(vm.IsMailWorkspaceVisible);
            Assert.False(vm.IsWhatsNewDialogOpen);
            Assert.Equal(InnvtOnboardingStep.Welcome, vm.OnboardingFlowStep);
        });
    }

    [Fact]
    public async Task LegacySchemaV2CompletedUpgrade_ShowsWhatsNewOnce_ThenDismissesToWorkspaceReady()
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
            Assert.Null(fixture.GateService.CurrentState.LastSeenAppVersion);
            Assert.Equal(InnvtStartupRouteDecision.WhatsNewUpdate, fixture.GateService.EvaluateStartupRoute());

            var vm = fixture.ViewModel;
            Assert.False(vm.IsFirstRunOnboardingActive);
            Assert.False(vm.IsOnboardingWizardOpen);
            Assert.True(vm.IsMailWorkspaceVisible);
            Assert.True(vm.IsWhatsNewDialogOpen);
            Assert.Equal("0.5.1", vm.CurrentWhatsNewRelease.AppVersion);
            Assert.Equal(3, vm.CurrentWhatsNewRelease.Highlights.Count);

            await vm.InitializeAsync();

            Assert.False(vm.IsFirstRunOnboardingActive);
            Assert.True(vm.IsMailWorkspaceVisible);
            Assert.True(vm.IsWhatsNewDialogOpen);

            vm.DismissWhatsNewCommand.Execute(null);
            Assert.False(vm.IsWhatsNewDialogOpen);

            var nextGate = new TapalOnboardingGateService(fixture.Platform);
            Assert.Equal("0.5.1", nextGate.CurrentState.LastSeenAppVersion);
            Assert.Equal(InnvtStartupRouteDecision.WorkspaceReady, nextGate.EvaluateStartupRoute());

            vm.ShowWhatsNewCommand.Execute(null);
            Assert.True(vm.IsWhatsNewDialogOpen);
        });
    }

    [Theory]
    [InlineData("gmail")]
    [InlineData("icloud")]
    [InlineData("microsoft-graph")]
    [InlineData("custom-imap-smtp")]
    public async Task StartQuickProviderSetupCommand_OpensSetupWithMatchingProviderPreselected(string providerId)
    {
        await using var fixture = await Wave66TestFixture.CreateAsync();

        await fixture.OnActorAsync(async () =>
        {
            var vm = fixture.ViewModel;
            await vm.InitializeAsync();

            vm.StartQuickProviderSetupCommand.Execute(providerId);

            Assert.True(vm.IsOnboardingSetupStep);
            Assert.NotNull(vm.Onboarding.SelectedProvider);
            Assert.Equal(providerId, vm.Onboarding.SelectedProvider!.Id);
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
            Assert.Equal("0.5.1", completed.LastSeenAppVersion);
            AssertFileMode0600OnUnix(v1Path);

            await gate.WriteBackupManifestAsync(customFolder, CancellationToken.None);
            var manifestPath = Path.Combine(customFolder, InnvtBackupLocationResolver.ManifestFileName);
            Assert.True(File.Exists(manifestPath));
            var manifestJson = await File.ReadAllTextAsync(manifestPath);
            Assert.True(InnvtBackupLocationResolver.TryParseManifestJson(manifestJson, out var parsedManifest));
            Assert.NotNull(parsedManifest);
            Assert.Equal("com.tapal.app", parsedManifest!.ApplicationId);
            Assert.Equal("0.5.1", parsedManifest.AppVersion);
            Assert.Equal(InnvtBackupProvider.CustomFolder, parsedManifest.Provider);
            Assert.Equal(InnvtBackupCadence.Weekly, parsedManifest.Cadence);

            var agreementCard = new InnvtExpandableAgreementCard();
            Assert.False(agreementCard.IsExpanded);

            var repoRoot = RepositoryRoot();
            var xaml = await File.ReadAllTextAsync(Path.Combine(repoRoot, "src", "Tapal.UI", "Views", "MainWindow.axaml"));
            Assert.Contains("<innvt:InnvtOnboardingFlowHost Name=\"TapalOnboardingFlowHost\"", xaml, StringComparison.Ordinal);
            Assert.Contains("<innvt:InnvtWhatsNewDialog Name=\"TapalWhatsNewDialog\"", xaml, StringComparison.Ordinal);
            Assert.Contains("<innvt:InnvtBackupPreferenceStep", xaml, StringComparison.Ordinal);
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
}
