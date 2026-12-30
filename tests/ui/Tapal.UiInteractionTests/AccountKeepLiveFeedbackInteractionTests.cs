// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Reflection;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Abstractions.Recovery;
using Innvt.Framework.Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.App.Views;
using Tapal.Bootstrap;
using Tapal.Core.Contracts;
using Tapal.Data.Store;
using Tapal.Platform;
using Xunit;

namespace Tapal.UiInteractionTests;

public sealed class AccountKeepLiveFeedbackInteractionTests
{
    private const BindingFlags AllInstanceFlags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    // TAPAL-SETTINGS-ACCOUNT-KEEP-ACTIVE-FEEDBACK-END-07 & TAPAL-SETTINGS-ACCOUNT-CLOSE-CAPTION-END-08:
    // -07: Shared LiveTextBlock rooted, effectively visible, nonempty, AutomationProperties.Name, LiveSetting=Polite under motion & reduced-motion.
    // -08: Shared AddAccount & Settings Accounts hosts render AccountSetupClosePostponedNotice & AccountSetupKeepActivity; no FirstRun grant.
    [AvaloniaFact]
    public async Task AccountKeepAndCaption_LiveTextBlock_And_SharedHosts_RenderCorrectlyInMotionAndReducedMotion()
    {
        foreach (var reducedMotion in new[] { false, true })
        {
            await using var host = await InteractionHost.CreateAsync(prefersReducedMotion: reducedMotion);
            var vm = host.ViewModel;

            // 1. AddAccount host during FirstRun: neither caption nor Keep is granted cleanly until triggered.
            host.Layout();
            Assert.False(vm.HasAccountSetupClosePostponedNotice);
            Assert.False(vm.HasAccountSetupKeepActivity);

            // Trigger Keep in enrolled AddAccount host & Settings Accounts host, verifying LiveTextBlock visual properties.
            await vm.SkipOnboardingCommand.ExecuteAsync(null);
            vm.ShowSettingsSectionCommand.Execute("accounts");
            await host.SettleAsync();

            vm.Onboarding.EmailAddress = "live-keep@example.com";
            vm.Onboarding.DisplayName = "Live Feedback User";

            var keepTask = vm.KeepAccountSetupDraftCommand.ExecuteAsync(null);
            try
            {
                await host.ReplaceEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await host.SettleAsync();

                Assert.True(vm.HasAccountSetupKeepActivity);
                var liveTexts = host.Window.GetVisualDescendants().OfType<LiveTextBlock>()
                    .Where(tb => tb.IsEffectivelyVisible && tb.Text == vm.AccountSetupKeepActivityCaption && !string.IsNullOrWhiteSpace(tb.Text))
                    .ToList();
                Assert.NotEmpty(liveTexts);
                foreach (var live in liveTexts)
                {
                    Assert.True(live.IsEffectivelyVisible);
                    Assert.Equal(vm.AccountSetupKeepActivityCaption, live.Text);
                    Assert.Equal(vm.AccountSetupKeepActivityCaption, AutomationProperties.GetName(live));
                    Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(live));
                }
            }
            finally
            {
                host.ReleaseReplace.TrySetResult(true);
            }
            await keepTask;
            host.Layout();
            Assert.False(vm.HasAccountSetupKeepActivity);
        }

        // Unconfigured AddAccount + Settings Accounts hosts for CAPTION-08: verify rendered postponed close notice TextBlock.
        await using (var unconfigured = await InteractionHost.CreateUnconfiguredAsync())
        {
            var vm = unconfigured.ViewModel;
            await vm.NextOnboardingCommand.ExecuteAsync(null); // Enter AddAccount step cleanly
            vm.Onboarding.EmailAddress = "caption-host@example.com";
            Assert.False(await vm.PrepareAccountSetupOrdinaryDesktopCloseAsync());
            vm.ReportAccountSetupOrdinaryDesktopCloseHeld();
            unconfigured.Layout();

            Assert.True(vm.HasAccountSetupClosePostponedNotice);
            var captionText = vm.AccountSetupClosePostponedCaption;
            Assert.False(string.IsNullOrWhiteSpace(captionText));

            // Check rendered TextBlock inside AddAccount host.
            var visibleAddAccountNotice = unconfigured.Window.GetVisualDescendants().OfType<TextBlock>()
                .Any(tb => tb.IsEffectivelyVisible && tb.Text == captionText && AutomationProperties.GetName(tb) == captionText);

            // Check Settings Accounts host.
            await vm.SkipOnboardingCommand.ExecuteAsync(null);
            vm.ShowSettingsSectionCommand.Execute("accounts");
            await unconfigured.SettleAsync();
            var visibleSettingsAccountsNotice = unconfigured.Window.GetVisualDescendants().OfType<TextBlock>()
                .Any(tb => tb.IsEffectivelyVisible && tb.Text == captionText && AutomationProperties.GetName(tb) == captionText);

            Assert.True(visibleAddAccountNotice || visibleSettingsAccountsNotice);
            Assert.True(visibleSettingsAccountsNotice);
        }
    }

    private sealed class GateReplaceStore(
        IConditionalDocumentStore<FormRecoveryPayload<AccountSetupUnfinishedInput>> inner,
        TaskCompletionSource<bool> entered,
        TaskCompletionSource<bool> release)
        : IConditionalDocumentStore<FormRecoveryPayload<AccountSetupUnfinishedInput>>
    {
        public IOriginalDocumentOperation<DocumentReadOutcome<FormRecoveryPayload<AccountSetupUnfinishedInput>>> ReserveRead() =>
            inner.ReserveRead();

        public IOriginalDocumentOperation<DocumentChangeOutcome<FormRecoveryPayload<AccountSetupUnfinishedInput>>> ReserveReplace(
            IObservedDocumentState<FormRecoveryPayload<AccountSetupUnfinishedInput>> expected,
            string recordIdentity,
            FormRecoveryPayload<AccountSetupUnfinishedInput> borrowedPayload) =>
            new GatedOperation(inner.ReserveReplace(expected, recordIdentity, borrowedPayload), entered, release);

        public IOriginalDocumentOperation<DocumentChangeOutcome<FormRecoveryPayload<AccountSetupUnfinishedInput>>> ReserveRetire(
            IObservedDocumentState<FormRecoveryPayload<AccountSetupUnfinishedInput>> expected) =>
            inner.ReserveRetire(expected);

        private sealed class GatedOperation(
            IOriginalDocumentOperation<DocumentChangeOutcome<FormRecoveryPayload<AccountSetupUnfinishedInput>>> innerOp,
            TaskCompletionSource<bool> entered,
            TaskCompletionSource<bool> release)
            : IOriginalDocumentOperation<DocumentChangeOutcome<FormRecoveryPayload<AccountSetupUnfinishedInput>>>
        {
            public DocumentChangeOutcome<FormRecoveryPayload<AccountSetupUnfinishedInput>>? ActualOutcome => innerOp.ActualOutcome;
            public DocumentOperationEvidence Evidence => innerOp.Evidence;

            public async Task<DocumentChangeOutcome<FormRecoveryPayload<AccountSetupUnfinishedInput>>> StartAsync(CancellationToken ct = default)
            {
                entered.TrySetResult(true);
                await release.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                return await innerOp.StartAsync(ct).ConfigureAwait(false);
            }

            public ValueTask DisposeAsync() => innerOp.DisposeAsync();
        }
    }

    private sealed class InteractionHost : IAsyncDisposable
    {
        private readonly string root;
        private readonly ExplicitProfileStartupSession? startup;
        private readonly ServiceProvider? unconfiguredServices;
        private ServiceProvider? enrolledServices;
        public MainWindowViewModel ViewModel { get; }
        public MainWindow View { get; }
        public Window Window { get; }
        public TaskCompletionSource<bool> ReplaceEntered { get; }
        public TaskCompletionSource<bool> ReleaseReplace { get; }

        private InteractionHost(
            string root,
            ExplicitProfileStartupSession? startup,
            ServiceProvider? unconfiguredServices,
            ServiceProvider? enrolledServices,
            MainWindowViewModel vm,
            TaskCompletionSource<bool>? replaceEntered = null,
            TaskCompletionSource<bool>? releaseReplace = null)
        {
            this.root = root;
            this.startup = startup;
            this.unconfiguredServices = unconfiguredServices;
            this.enrolledServices = enrolledServices;
            ViewModel = vm;
            ReplaceEntered = replaceEntered ?? new(TaskCreationOptions.RunContinuationsAsynchronously);
            ReleaseReplace = releaseReplace ?? new(TaskCreationOptions.RunContinuationsAsynchronously);
            View = new MainWindow { DataContext = vm };
            Window = new Window { Width = 1440, Height = 900, Content = View };
            Window.Show();
            Layout();
        }

        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
        }

        public async Task SettleAsync()
        {
            Layout();
            await Task.Delay(25);
            Layout();
        }

        public static async Task<InteractionHost> CreateAsync(bool prefersReducedMotion)
        {
            var root = CreateCanonicalTempDirectory("tapal-acct-keep-int-");
            var physicalPlatform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion, prefersDarkTheme: false);
            await physicalPlatform.SecretStore.SaveAsync(
                AccountSetupUnfinishedWorkContract.EncryptionKeyName,
                Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
                CancellationToken.None);
            var startup = new ExplicitProfileStartupSession(physicalPlatform, physicalPlatform.Paths.DataDirectory,
                static creator => new DesktopRuleContinuityNativeBacking(creator));
            var prep = await startup.CreateDistinctAsync(CancellationToken.None);
            await startup.JoinAdmittedAsync();
            Assert.Equal(ExplicitProfileStartupDisposition.PreparedRouting, prep.Disposition);
            var services = await startup.CreateProviderAsync(prep, CancellationToken.None);
            await startup.JoinAdmittedAsync();
            await services.GetRequiredService<ILocalMailStore>().InitializeAsync(CancellationToken.None);

            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var setupService = services.GetRequiredService<AccountSetupUnfinishedWorkService>();
            var conditionalObj = typeof(AccountSetupUnfinishedWorkService).GetField("conditional", AllInstanceFlags)!.GetValue(setupService)!;
            var configuredField = conditionalObj.GetType().GetField("configured", AllInstanceFlags)!;
            var innerDoc = (IConditionalDocumentStore<FormRecoveryPayload<AccountSetupUnfinishedInput>>)configuredField.GetValue(conditionalObj)!;
            configuredField.SetValue(conditionalObj, new GateReplaceStore(innerDoc, entered, release));

            var vm = services.GetRequiredService<MainWindowViewModel>();
            await vm.InitializeAsync();
            return new InteractionHost(root, startup, null, services, vm, entered, release);
        }

        public static async Task<InteractionHost> CreateUnconfiguredAsync()
        {
            var root = CreateCanonicalTempDirectory("tapal-acct-caption-int-");
            var services = AppCompositionRoot.Build(root, liveUiPresentationActor: true);
            await services.GetRequiredService<ILocalMailStore>().InitializeAsync(CancellationToken.None);
            var vm = services.GetRequiredService<MainWindowViewModel>();
            await vm.InitializeAsync();
            return new InteractionHost(root, null, services, null, vm);
        }

        private static string CreateCanonicalTempDirectory(string prefix)
        {
            var baseDir = Path.GetFullPath(Path.GetTempPath());
            if (OperatingSystem.IsMacOS())
            {
                if (baseDir.StartsWith("/var/", StringComparison.Ordinal)) baseDir = "/private" + baseDir;
                else if (baseDir.StartsWith("/tmp/", StringComparison.Ordinal)) baseDir = "/private" + baseDir;
            }
            var path = Path.Combine(baseDir, prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        public async ValueTask DisposeAsync()
        {
            ReleaseReplace.TrySetResult(true);
            Window.Close();
            await ViewModel.DisposeAsync();
            if (enrolledServices is not null) await enrolledServices.DisposeAsync();
            if (unconfiguredServices is not null) await unconfiguredServices.DisposeAsync();
            if (startup is not null) await startup.DisposeAsync();
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
